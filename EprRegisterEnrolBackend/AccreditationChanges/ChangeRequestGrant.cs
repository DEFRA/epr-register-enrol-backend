using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.ReadModel;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Utils;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-495: grants an add-ORS change request item, accredited from the effective date Case Management sent (AC6: the
/// date the caseworker entered on approval): the legacy
/// accreditation application's existing (unselected) site is selected, and in the domain model the operator's
/// Accreditation gains an entry for the ORS in a new version and the ORS gets its first approved date if it has none.
/// 3bb.29: the answers and BES evidence the operator supplied on the item are written as the operator's own
/// add-to-accreditation journey writes them: onto the legacy site, and so (through the unit of work's sync and the
/// Accreditation entry) into the model, with the answers on the ORS too.
/// It runs inside the dual-write unit of work with the item's own write, so they all commit or roll back together.
/// Not the approve path of a whole application (ApplicationModelSync's), which runs only when an application itself
/// becomes Approved.
/// </summary>
/// <remarks>
/// Each write is skipped when it is already made, so a grant replayed after a partial write without a transaction
/// (dual-write off, in Development only) completes it rather than doing it twice.
/// </remarks>
internal static class ChangeRequestGrant
{
    /// <summary>
    /// Applies the grant to everything but the item, which the caller writes last. Returns a 409 before any write
    /// when there is nothing to grant (not an add-ORS or update-ORS item, no site, or a site already accredited another
    /// way): a retry would fail the same way. RA-782: an update-ORS item is granted by
    /// <see cref="ChangeRequestUpdateGrant"/>.
    /// </summary>
    /// <exception cref="ChangeRequestWriteConflictException">The legacy application changed since it was read.</exception>
    /// <exception cref="InvalidOperationException">
    /// The domain model lacks the application, Accreditation or ORS, or an interim site a queried answer changes.
    /// </exception>
    public static async Task<IResult?> ApplyAsync(
        AccreditationChangeRequest changeRequest,
        ChangeRequestSite item,
        ChangeRequestDecision decision,
        IAccreditationApplicationPersistence applications,
        IServiceProvider services,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        // An add-ORS item is granted below, by accrediting its site.
        if (item.Kind != SiteChangeKind.AddToAccreditation)
            return await ApplyOtherKindAsync(
                changeRequest,
                item,
                decision,
                applications,
                services,
                session,
                cancellationToken
            );

        if (changeRequest.SubmittedAt is null || changeRequest.AccreditationApplicationIdOf(item) is not { } applicationId)
            return Results.Conflict("The change request has no submission date or accreditation to grant it on.");

        var application = await applications.GetByIdAsync(
            changeRequest.OrganisationId,
            applicationId,
            session
        );
        var site = application?.OverseasSites?.Sites.Find(s => IsItemSite(s, item));
        if (application is null || site is null)
            return Results.Conflict("The overseas site is no longer on the accreditation, so it cannot be granted.");

        var accreditedFrom = decision.EffectiveDate;
        // A selected site is this grant's own earlier write only when it carries this grant's date; selected any other
        // way, it is already accredited and granting it would leave its date, answers and BES evidence half-applied.
        var validFrom = SiteApprovalDate.Format(accreditedFrom);
        if (site.Selected && site.ValidFrom != validFrom)
            return Results.Conflict("The overseas site is already accredited on the accreditation, so it cannot be granted.");

        // RA-667: the add's interim site changes go onto the ORS first, as an update's are granted (each refused
        // before anything is written), then the add is applied to the application as that left it.
        if (item.InterimSiteChanges.Count > 0)
        {
            var refused = await ChangeRequestUpdateGrant.ApplyInterimChangesAsync(
                changeRequest,
                item,
                accreditedFrom,
                applications,
                services,
                session,
                cancellationToken
            );
            if (refused is not null)
                return refused;
            application = await applications.GetByIdAsync(changeRequest.OrganisationId, applicationId, session);
            site = application!.OverseasSites!.Sites.Find(s => IsItemSite(s, item))!;
        }

        List<InterimSiteModel> restored = [];
        if (!site.Selected)
        {
            restored = RestoreLegacyWithdrawnInterimSites(site, item, accreditedFrom);
            site.Selected = true;
            site.ValidFrom = validFrom;
            // RA-676 Q9: an ORS added again after a withdrawal is accredited again, so it holds no end date.
            site.ValidTo = null;
            ApplySuppliedAnswers(site, item.Answers);
            AddBesEvidence(site, item.BesEvidence);
            if (await applications.UpdateAsync(application, session) is null)
                throw new ChangeRequestWriteConflictException();
        }

        // Without dual-write there is no session and no model to write, as for every other write path. The model's
        // stores are resolved only here, not injected: they exist only with dual-write on, and building them reaches
        // Mongo, which a push without a session must not wait on.
        if (session is not null)
        {
            await GrantInModelAsync(
                services.GetRequiredService<ApplicationGroupStores>(),
                application,
                new GrantedAdd(site, item.Answers, restored),
                accreditedFrom,
                session,
                cancellationToken
            );
        }

        return null;
    }

    /// <summary>
    /// Legacy-data compatibility (RA-676 AC05): an ORS withdrawn under the withdrawal grant from before RA-667 had its
    /// active interim sites withdrawn with it, recorded in <see cref="OverseasSiteModel.WithdrawnInterimSiteIds"/>.
    /// RA-667's withdrawal leaves interim sites alone, so only such an ORS has any to restore: added again, it gets
    /// back those interim sites, under their own numbers, from the date it is accredited from, and the list is cleared
    /// so a replay restores nothing. One the add itself removes stays removed; one withdrawn any other way (not in
    /// the list) stays withdrawn. Returns the interim sites it restored, for the model.
    /// </summary>
    internal static List<InterimSiteModel> RestoreLegacyWithdrawnInterimSites(
        OverseasSiteModel site,
        ChangeRequestSite item,
        DateTime at
    )
    {
        if (site.WithdrawnInterimSiteIds.Count == 0)
            return [];

        var removedByTheAdd = item
            .InterimSiteChanges.Where(c => c.Action == InterimSiteChangeAction.Remove)
            .Select(c => c.InterimSiteId)
            .ToHashSet();
        InterimSiteSync.Normalise(site);
        var restored = InterimSiteSync
            .All(site)
            .Where(i =>
                site.WithdrawnInterimSiteIds.Contains(i.SiteId)
                && i.RemovedAt is not null
                && !removedByTheAdd.Contains(i.SiteId)
            )
            .ToList();
        foreach (var interim in restored)
            InterimSiteStatusHistory.Restore(interim, at);
        site.WithdrawnInterimSiteIds = [];
        InterimSiteSync.SyncMirror(site);
        return restored;
    }

    // The add-ORS item's site on the accreditation.
    private static bool IsItemSite(OverseasSiteModel site, ChangeRequestSite item) =>
        site.SiteId == item.SiteId && site.OrsId == item.OrsId;

    // Every other kind of item is granted by its own grant, or refused.
    private static async Task<IResult?> ApplyOtherKindAsync(
        AccreditationChangeRequest changeRequest,
        ChangeRequestSite item,
        ChangeRequestDecision decision,
        IAccreditationApplicationPersistence applications,
        IServiceProvider services,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        switch (item.Kind)
        {
            // RA-683: an update of a registered ORS is granted on the registration, with no accreditation to find.
            case SiteChangeKind.Update when item.IsRegisteredUpdate:
                return await ChangeRequestRegisteredUpdateGrant.ApplyAsync(
                    changeRequest,
                    item,
                    decision,
                    applications,
                    services,
                    session,
                    cancellationToken
                );
            case SiteChangeKind.Update:
                return await ChangeRequestUpdateGrant.ApplyAsync(
                    changeRequest,
                    item,
                    decision.EffectiveDate,
                    applications,
                    services,
                    session,
                    cancellationToken
                );
            // RA-659: a new registered ORS joins the registration.
            case SiteChangeKind.NewSite:
                return await ChangeRequestNewSiteGrant.ApplyAsync(
                    changeRequest,
                    item,
                    decision,
                    applications,
                    services,
                    session,
                    cancellationToken
                );
            // RA-676: a withdrawal is granted by ChangeRequestWithdrawGrant, from the date the caseworker entered.
            case SiteChangeKind.Withdrawal:
                return await ChangeRequestWithdrawGrant.ApplyAsync(
                    changeRequest,
                    item,
                    decision.EffectiveDate,
                    applications,
                    services,
                    session,
                    cancellationToken
                );
            // Any other change type has no grant here.
            default:
                return Results.Conflict($"A '{item.ChangeType}' change request item cannot be granted.");
        }
    }

    /// <summary>
    /// 3bb.29: the answers the operator supplied on the request, written onto the legacy site as the operator's own
    /// add-to-accreditation journey (<c>PromoteOverseasSite</c>) writes them: the country with its EU and OECD
    /// classification, the coordinates, the R codes and the conditions of export answer. Only what was supplied; the
    /// site's other details are its registered ones and are left alone.
    /// </summary>
    internal static void ApplySuppliedAnswers(OverseasSiteModel site, ChangeRequestSiteAnswers answers)
    {
        if (answers.Country is { } country)
        {
            site.Country = country;
            site.IsEu = CountryClassifications.IsEu(country);
            site.IsOecd = CountryClassifications.IsOecd(country);
        }

        if (answers.Coordinates is { } coordinates)
            site.Coordinates = coordinates;
        if (answers.OperationCodes is { } operationCodes)
            site.OperationCodes = [.. operationCodes];
        if (answers.ConditionsOfExport is { } conditionsOfExport)
            site.ConditionsOfExport = conditionsOfExport;
        // RA-667: the Basel/OECD codes, as the application journey holds them.
        if (answers.BaselCodes is { Count: > 0 } baselCodes)
            (site.Code1, site.Code2, site.Code3) = BaselOecdCodes.ToSlots(baselCodes);

        // RA-698: what the operator changed in answer to a query: the ORS's own details and its interim sites'.
        // A pre-RA-603 site holds its interim site only in the singular field: promote it to the list first, so the
        // query's edits to it apply and the mirror sync below does not erase it.
        InterimSiteSync.Normalise(site);
        site.SiteName = answers.SiteName ?? site.SiteName;
        site.AddressLine1 = answers.AddressLine1 ?? site.AddressLine1;
        site.AddressLine2 = answers.AddressLine2 ?? site.AddressLine2;
        site.TownOrCity = answers.TownOrCity ?? site.TownOrCity;
        site.ContactName = answers.ContactName ?? site.ContactName;
        site.ContactEmail = answers.ContactEmail ?? site.ContactEmail;
        site.ContactPhone = answers.ContactPhone ?? site.ContactPhone;
        site.RepatriatedLoads = answers.RejectedLoadsArrangements ?? site.RepatriatedLoads;
        foreach (var change in answers.InterimSites)
        {
            if (site.InterimSites.Find(i => i.SiteId == change.SiteId) is not { } interim)
                continue;
            interim.SiteName = change.SiteName ?? interim.SiteName;
            interim.Country = change.Country ?? interim.Country;
            if (change.OperationCodes is { } interimCodes)
                interim.OperationCodes = [.. interimCodes];
            interim.AddressLine1 = change.AddressLine1 ?? interim.AddressLine1;
            interim.AddressLine2 = change.AddressLine2 ?? interim.AddressLine2;
            interim.TownOrCity = change.TownOrCity ?? interim.TownOrCity;
            interim.StateOrRegion = change.StateOrRegion ?? interim.StateOrRegion;
            interim.Postcode = change.Postcode ?? interim.Postcode;
            interim.ContactName = change.ContactName ?? interim.ContactName;
            interim.ContactEmail = change.ContactEmail ?? interim.ContactEmail;
            interim.ContactPhone = change.ContactPhone ?? interim.ContactPhone;
        }
        InterimSiteSync.SyncMirror(site);
    }

    /// <summary>
    /// 3bb.29: the request's BES evidence files join the site's, as the operator's own BES upload adds each file to
    /// the site (<c>AddBesEvidenceFile</c>). A file the site already holds is not added again.
    /// 3bb.38: a grant cannot refuse, so the request's own upload held the files to the application's duplicate
    /// filename rule and per-site cap across these and the site's (<c>ChangeRequestRules.GrantedBesEvidence</c>).
    /// </summary>
    internal static void AddBesEvidence(OverseasSiteModel site, BesEvidenceModel? evidence)
    {
        if (evidence is not { BesEvidenceUploads.Count: > 0 })
            return;

        site.BesEvidence ??= new BesEvidenceModel
        {
            DoYouWantToUploadMoreEvidence = evidence.DoYouWantToUploadMoreEvidence,
        };
        var held = site.BesEvidence.BesEvidenceUploads.Select(f => f.FileId).ToHashSet();
        site.BesEvidence.BesEvidenceUploads.AddRange(
            evidence.BesEvidenceUploads.Where(f => !held.Contains(f.FileId))
        );
    }

    /// <summary>
    /// 3bb.29: the same supplied answers onto the ORS, taken from the legacy site that now holds them, as a whole
    /// application's approval carries its sites' details to their ORSs (<c>LegacySiteMapper.WithDetailsOf</c>): the
    /// country is also the address's. Only the supplied fields, so the ORS's other details are not overwritten with
    /// the accreditation application's copy of them.
    /// </summary>
    internal static void ApplySuppliedAnswers(
        OverseasSiteEntity ors,
        ChangeRequestSiteAnswers answers,
        OverseasSiteModel site
    )
    {
        if (answers.Country is not null)
        {
            ors.Country = site.Country;
            ors.Address ??= new PostalAddress();
            ors.Address.Country = site.Country;
            ors.IsEu = site.IsEu;
            ors.IsOecd = site.IsOecd;
        }

        if (answers.Coordinates is not null)
            ors.Coordinates = site.Coordinates;
        if (answers.OperationCodes is not null)
            ors.OperationCodes = [.. site.OperationCodes];
        if (answers.ConditionsOfExport is not null)
            ors.ConditionsOfExport = site.ConditionsOfExport;
        if (answers.BaselCodes is { Count: > 0 })
            ors.BaselOecdCodes = ChangeRequestRules.HeldBaselCodes(site);

        // RA-698: the ORS's details and interim sites' as changed in answer to a query, from the legacy site that now
        // holds them. Only what was changed, so nothing else of the ORS is overwritten.
        if (answers.SiteName is not null)
            ors.SiteName = site.SiteName;
        ApplyQueriedAddress(ors, answers);
        ApplyQueriedContact(ors, answers);
        if (answers.RejectedLoadsArrangements is not null)
            ors.RepatriatedLoads = site.RepatriatedLoads;
        ApplyQueriedInterimSites(ors, answers, site);
    }

    // RA-698: the ORS's address as changed in answer to a query.
    private static void ApplyQueriedAddress(OverseasSiteEntity ors, ChangeRequestSiteAnswers answers)
    {
        if (new[] { answers.AddressLine1, answers.AddressLine2, answers.TownOrCity, answers.StateOrRegion, answers.Postcode }.Any(v => v is not null))
            ors.Address ??= new PostalAddress();
        if (ors.Address is not null)
        {
            ors.Address.Line1 = answers.AddressLine1 ?? ors.Address.Line1;
            ors.Address.Line2 = answers.AddressLine2 ?? ors.Address.Line2;
            ors.Address.TownOrCity = answers.TownOrCity ?? ors.Address.TownOrCity;
            ors.Address.Region = answers.StateOrRegion ?? ors.Address.Region;
            ors.Address.Postcode = answers.Postcode ?? ors.Address.Postcode;
        }
    }

    // RA-698: the ORS's contact as changed in answer to a query.
    private static void ApplyQueriedContact(OverseasSiteEntity ors, ChangeRequestSiteAnswers answers)
    {
        if (new[] { answers.ContactName, answers.ContactEmail, answers.ContactPhone }.Any(v => v is not null))
            ors.Contact ??= new ContactPerson();
        if (ors.Contact is not null)
        {
            ors.Contact.FullName = answers.ContactName ?? ors.Contact.FullName;
            ors.Contact.Email = answers.ContactEmail ?? ors.Contact.Email;
            ors.Contact.Phone = answers.ContactPhone ?? ors.Contact.Phone;
        }
    }

    // RA-698: the ORS's interim sites as changed in answer to a query, each found by the number of the legacy interim
    // site that now holds the change. RA-933: the legacy site keeps an interim site's old number until the cut, so the
    // model's is found by its current number or the one the migration renumbered it from.
    private static void ApplyQueriedInterimSites(
        OverseasSiteEntity ors,
        ChangeRequestSiteAnswers answers,
        OverseasSiteModel site
    )
    {
        foreach (var change in answers.InterimSites)
        {
            // An answer for an interim site the legacy site no longer holds changed nothing there either.
            if (site.InterimSites.Find(i => i.SiteId == change.SiteId) is not { } legacy)
                continue;
            var entry =
                LegacySiteMapper.FindInterim(ors, legacy.SiteNumber)
                ?? throw new InvalidOperationException(
                    $"ORS {ors.OrsId} has no interim site {legacy.SiteNumber} in the domain model."
                );
            entry.SiteName = change.SiteName ?? entry.SiteName;
            if (change.OperationCodes is { } operationCodes)
                entry.OperationCodes = [.. operationCodes];
            entry.Address ??= new PostalAddress();
            entry.Address.Country = change.Country ?? entry.Address.Country;
            entry.Address.Line1 = change.AddressLine1 ?? entry.Address.Line1;
            entry.Address.Line2 = change.AddressLine2 ?? entry.Address.Line2;
            entry.Address.TownOrCity = change.TownOrCity ?? entry.Address.TownOrCity;
            entry.Address.Region = change.StateOrRegion ?? entry.Address.Region;
            entry.Address.Postcode = change.Postcode ?? entry.Address.Postcode;
            entry.Contact ??= new ContactPerson();
            entry.Contact.FullName = change.ContactName ?? entry.Contact.FullName;
            entry.Contact.Email = change.ContactEmail ?? entry.Contact.Email;
            entry.Contact.Phone = change.ContactPhone ?? entry.Contact.Phone;
        }
    }

    // The accreditation's site an add-ORS grant accredits, the answers the operator supplied, and the interim sites the
    // legacy grant restored for an ORS withdrawn before RA-667: what the model's grant writes.
    private sealed record GrantedAdd(
        OverseasSiteModel Site,
        ChangeRequestSiteAnswers Answers,
        IReadOnlyCollection<InterimSiteModel> Restored
    );

    private static async Task GrantInModelAsync(
        ApplicationGroupStores stores,
        AccreditationApplicationModel application,
        GrantedAdd granted,
        DateTime accreditedFrom,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        var (site, answers, restored) = granted;
        var applicationId = application.Id!.Value;
        var (entity, ors) = await FindInModelAsync(stores, applicationId, site.OrsId, session, cancellationToken);
        var accreditation =
            await FindAccreditationAsync(stores, entity, session, cancellationToken)
            ?? throw new InvalidOperationException($"Application {applicationId} has no Accreditation.");

        var change = ChangeInfo.Of(ChangeReason.ChangeRequestGranted, applicationId, ors.OrsId);
        // One ORS version for the grant; a versioned update that changes nothing writes nothing, so a replay is a
        // no-op.
        // The ORS's first approved date is when it was first approved ever, so one it already has stays. It is not what
        // the site is served as validFrom: that is the Accreditation entry's, below (3bb.43).
        ApplySuppliedAnswers(ors, answers, site);
        // RA-667: a withdrawal leaves the ORS's interim sites alone, so an ORS added again has nothing to restore.
        // Legacy-data compatibility: the interim sites the legacy grant just restored for an ORS withdrawn under the
        // pre-RA-667 withdrawal grant are active again in the model too, under their own numbers; only those the model
        // still holds as withdrawn.
        foreach (
            var interim in restored.Where(i =>
                LegacySiteMapper.FindInterim(ors, i.SiteNumber) is { Status: InterimSiteStatus.Withdrawn }
            )
        )
            ChangeRequestUpdateGrant.ApplyInterim(ors, interim, InterimSiteStatus.Active);
        if (ors.FirstApprovedAt is null)
            ors.RecordFirstApproval(accreditedFrom, FirstApprovalSource.ChangeRequest);
        await stores.OverseasSites.Versions.UpdateAsync(ors, ors.Version, change, session, cancellationToken);

        // The entry records the date legacy writes as this accreditation's site validFrom, so it is served to this
        // accreditation's application only, not to every application holding the ORS (3bb.44). It is added once, with
        // the legacy write it mirrors, so a replay writes neither.
        if (!accreditation.AccreditationOverseasSites.Exists(e => e.OverseasSiteId == ors.EntityId))
        {
            var entry = AccreditationFromApplication.SiteEntry(site, ors.EntityId);
            entry.AccreditedFrom = accreditedFrom;
            accreditation.AccreditationOverseasSites.Add(entry);
            await stores.Accreditations.Versions.UpdateAsync(
                accreditation,
                accreditation.Version,
                change,
                session,
                cancellationToken
            );
        }
    }

    /// <summary>
    /// The application and the ORS in the domain model. The unit of work migrated the application's group before the
    /// grant ran, so each exists unless the migration recorded the group as a conflict; then nothing is granted, and
    /// the push fails until it is fixed.
    /// </summary>
    internal static async Task<(ApplicationEntity Application, OverseasSiteEntity Ors)> FindInModelAsync(
        ApplicationGroupStores stores,
        ObjectId applicationId,
        string? orsId,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        var entity =
            await stores.Applications.Versions.FindCurrentAsync(
                Builders<ApplicationEntity>.Filter.Eq(a => a.EntityId, applicationId),
                session,
                cancellationToken
            ) ?? throw new InvalidOperationException($"Application {applicationId} is not in the domain model.");
        var registrationId =
            entity.RegistrationId
            ?? throw new InvalidOperationException($"Application {applicationId} has no Registration.");
        var ors =
            await stores.OverseasSites.Versions.FindCurrentAsync(
                Builders<OverseasSiteEntity>.Filter.Eq(s => s.RegistrationId, registrationId)
                    & Builders<OverseasSiteEntity>.Filter.Eq(s => s.OrsId, orsId),
                session,
                cancellationToken
            ) ?? throw new InvalidOperationException($"Registration {registrationId} has no ORS {orsId}.");
        return (entity, ors);
    }

    // The Accreditation the application points at, else the one it approved (unique on applicationId).
    internal static Task<AccreditationEntity?> FindAccreditationAsync(
        ApplicationGroupStores stores,
        ApplicationEntity entity,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    ) => ModelAccreditations.FindAsync(stores, entity, session, cancellationToken);
}

/// <summary>
/// RA-782: what Case Management decided for an item: the date the granted change takes effect, and the push's
/// <c>occurredAt</c>, which stamps what the grant writes. RA-812: an add or an update is valid from the effective
/// date; a withdrawal is valid to it, that day included (review BE F8).
/// </summary>
internal sealed record ChangeRequestDecision(DateTime EffectiveDate, DateTime DecidedAt);

/// <summary>
/// RA-495: a change request or its accreditation application changed between read and write. In a transaction it
/// rolls the whole push back; without one, the push is read again.
/// </summary>
public sealed class ChangeRequestWriteConflictException()
    : Exception("The change request or its accreditation was changed at the same time.");
