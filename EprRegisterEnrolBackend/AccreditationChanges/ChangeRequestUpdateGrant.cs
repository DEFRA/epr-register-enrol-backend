using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.DualWrite;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Status;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-782: grants an update-ORS change request item: the details the operator changed, their interim site changes and
/// any new BES evidence are written onto the accredited ORS, on the legacy accreditation application and in the domain
/// model, inside the dual-write unit of work with the item's own write. The ORS stays accredited as it was: its
/// selection, date and status are not touched.
/// </summary>
/// <remarks>
/// Safe to run again: details are applied by what the update changed, BES files by id, a withdrawal only once, and an
/// interim site the update adds is found by the id the grant recorded on its change (or, after a lost item write
/// without a transaction, by having been added from this update's valid-from date with these details: see
/// <see cref="AddedBefore"/>). A new interim
/// site's number is minted as the operator's own add mints one (<see cref="SiteIdAllocation"/>), through the guarded
/// write. The interim sites it adds and withdraws are dated from the update's valid-from date, the approval date
/// (RA-782 AC6), not from when Case Management confirmed the contact.
/// </remarks>
internal static class ChangeRequestUpdateGrant
{
    // A legacy interim site the grant changed, added or withdrew, and the status it has in the model now.
    private sealed record GrantedInterim(InterimSiteModel Interim, InterimSiteStatus Status);

    // What the grant applied to the legacy site, for the model to mirror: the item, the interim sites it changed, added
    // or withdrew, and whether only the item's interim site changes were granted (an add's, RA-667).
    // RA-935: and the accreditation answers it added, which the ORS lacked.
    private sealed record GrantedUpdate(
        ChangeRequestSite Item,
        List<GrantedInterim> Interims,
        bool InterimOnly,
        ChangeRequestSiteAnswers Added
    );

    /// <exception cref="ChangeRequestWriteConflictException">The legacy application changed since it was read.</exception>
    /// <exception cref="InvalidOperationException">
    /// The domain model lacks the application or ORS, or, with new BES files, the Accreditation or its ORS entry.
    /// </exception>
    public static Task<IResult?> ApplyAsync(
        AccreditationChangeRequest changeRequest,
        ChangeRequestSite item,
        DateTime validFrom,
        IAccreditationApplicationPersistence applications,
        IServiceProvider services,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    ) =>
        ApplyAsync(
            new LegacyTarget(changeRequest, applications, services, session),
            item,
            validFrom,
            interimOnly: false,
            cancellationToken
        );

    /// <summary>
    /// RA-667: an add-ORS item's interim site changes, granted as an update's are, on the registered ORS the add
    /// is about to accredit: the new interim sites numbered and added, the changed ones changed and the removed ones
    /// withdrawn (<c>RemovedAt</c>), from the add's valid-from date. The add's own answers and BES evidence are
    /// <see cref="ChangeRequestGrant"/>'s. Every change is checked before anything is written.
    /// </summary>
    public static Task<IResult?> ApplyInterimChangesAsync(
        AccreditationChangeRequest changeRequest,
        ChangeRequestSite item,
        DateTime validFrom,
        IAccreditationApplicationPersistence applications,
        IServiceProvider services,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    ) =>
        ApplyAsync(
            new LegacyTarget(changeRequest, applications, services, session),
            item,
            validFrom,
            interimOnly: true,
            cancellationToken
        );

    /// <summary>
    /// RA-667: a 422 when the registration has fewer interim site numbers left than a new approved ORS has interim sites
    /// to add, so its grant can refuse before writing the ORS. Null when there is room, or nothing to add.
    /// </summary>
    public static async Task<IResult?> RefuseNewSiteInterimsAsync(
        ChangeRequestSite item,
        AccreditationApplicationModel application,
        IAccreditationApplicationPersistence applications,
        IServiceProvider services,
        IClientSessionHandle? session
    )
    {
        var needed = item.InterimSiteChanges.Count(c => c.Action == InterimSiteChangeAction.Add);
        if (needed == 0)
            return null;
        var scope = await SiteIdAllocation.InterimSiteNumberScopeAsync(
            applications,
            application,
            services.GetRequiredService<IModelInterimSiteNumbers>(),
            session
        );
        return OrsIdGenerator.HasRoomFor(scope, needed) ? null : SiteIdAllocation.CapacityReached(InterimSitesNoun);
    }

    private static async Task<IResult?> ApplyAsync(
        LegacyTarget target,
        ChangeRequestSite item,
        DateTime validFrom,
        bool interimOnly,
        CancellationToken cancellationToken
    )
    {
        var (changeRequest, applications, services, session) = target;
        if (changeRequest.AccreditationApplicationIdOf(item) is not { } applicationId)
            return Results.Conflict("The change request has no accreditation to grant it on.");

        // RA-667: an interim site the item adds is created as the operator corrected it in answer to a query.
        QueriedItemRules.FoldAddedInterimAnswers(item);

        // Mongo keeps dates to the millisecond: an interim site added at a finer time would never match it again once
        // read back (AddedBefore). The valid-from date is a UK date at midnight, so this only normalises its kind.
        validFrom = ToMilliseconds(validFrom);

        var application = await applications.GetByIdAsync(
            changeRequest.OrganisationId,
            applicationId,
            session
        );
        if (application is null)
            return Results.Conflict(NotAccreditedMessage);
        // RA-856: an answer to a query on the update is granted over what the update proposed, an existing interim
        // site's included.
        QueriedItemRules.FoldUpdateAnswers(item, AccreditedSite(application, item));
        if (RefuseGrant(application, item) is { } refused)
            return refused;

        // New interim sites are minted first, each through the guarded write, so no concurrent writer can take the
        // same regulator-visible number (RA-603). The rest of the update is then applied to what that wrote.
        var minted = await MintInterimSitesAsync(target, application, item, validFrom);
        if (minted.Error is not null)
            return minted.Error;
        application = minted.Application;
        var site = AccreditedSite(application, item)!;

        var before = site.ToBsonDocument();
        // RA-935: the accreditation answers the ORS lacked, added on the update, only where it still lacks them.
        var added = interimOnly ? new ChangeRequestSiteAnswers() : UpdateOverseasSiteRules.AnswersToGrant(site, item.Answers);
        if (!interimOnly)
        {
            ApplyDetails(site, UpdateOverseasSiteRules.GrantedDetails(OverseasSiteDetails.From(site), item));
            if (AddsAny(added))
                ChangeRequestGrant.ApplySuppliedAnswers(site, added);
        }
        var interims = ApplyInterimChanges(site, item, validFrom, inTransaction: session is not null);
        if (!interimOnly)
            ChangeRequestGrant.AddBesEvidence(site, item.BesEvidence);
        InterimSiteSync.SyncMirror(site);

        if (!site.ToBsonDocument().Equals(before) && await applications.UpdateAsync(application, session) is null)
            throw new ChangeRequestWriteConflictException();

        // As for an add: without dual-write there is no session and no model to write. The model is written here, in
        // the work, so the unit of work's sync finds the interim sites already Active rather than recording a new one
        // as Proposed.
        if (session is not null)
        {
            await GrantInModelAsync(
                services.GetRequiredService<ApplicationGroupStores>(),
                application.Id!.Value,
                site,
                new GrantedUpdate(item, interims, interimOnly, added),
                session,
                cancellationToken
            );
        }

        return null;
    }

    // RA-935: whether the update adds an accreditation answer; a grant that adds none applies only what it did before.
    private static bool AddsAny(ChangeRequestSiteAnswers added) =>
        added.BaselCodes is not null || added.OperationCodes is not null || added.ConditionsOfExport is not null;

    // RA-935: the added answers the model's ORS holds none of itself, so one it holds is never overwritten, though the
    // legacy site lacked it.
    private static ChangeRequestSiteAnswers NotHeldBy(OverseasSiteEntity ors, ChangeRequestSiteAnswers added) =>
        new()
        {
            BaselCodes = ors.BaselOecdCodes.Count == 0 ? added.BaselCodes : null,
            OperationCodes = ors.OperationCodes.Count == 0 ? added.OperationCodes : null,
            ConditionsOfExport = ors.ConditionsOfExport is null ? added.ConditionsOfExport : null,
        };

    private static DateTime ToMilliseconds(DateTime instant)
    {
        var utc =
            instant.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(instant, DateTimeKind.Utc)
                : instant.ToUniversalTime();
        return new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    }

    private const string NotAccreditedMessage =
        "The overseas site is no longer accredited on the accreditation, so its update cannot be granted.";

    private static OverseasSiteModel? AccreditedSite(
        AccreditationApplicationModel application,
        ChangeRequestSite item
    ) =>
        application.OverseasSites?.Sites.Find(s =>
            // RA-667: a new approved ORS's site id is draft-local; its grant has just put it on the accreditation under
            // its ORS id, selected.
            (s.SiteId == item.SiteId || item.IsNewSite)
            && s.OrsId == item.OrsId
            // RA-667: an add's interim site changes are granted on its ORS just before the add accredits it.
            && (s.Selected || item.Kind == SiteChangeKind.AddToAccreditation)
        );

    // Why the update can't be granted on this read of the application, or null. Checked again on every re-read after
    // a lost race to mint an interim site number, so nothing is written onto an ORS the update no longer fits.
    private static IResult? RefuseGrant(AccreditationApplicationModel application, ChangeRequestSite item)
    {
        if (AccreditedSite(application, item) is not { } site)
            return Results.Conflict(NotAccreditedMessage);
        InterimSiteSync.Normalise(site);
        return RefuseInterimChanges(site, item);
    }

    // Every interim site change is checked before anything is applied, so a refusal writes nothing.
    private static IResult? RefuseInterimChanges(OverseasSiteModel site, ChangeRequestSite item)
    {
        foreach (var change in item.InterimSiteChanges)
        {
            var refused = change.Action switch
            {
                InterimSiteChangeAction.Change => change.InterimSiteId is not { } id
                    || change.Proposed is null
                    || UpdateOverseasSiteRules.ActiveInterimSite(site, id) is null,
                InterimSiteChangeAction.Remove => change.InterimSiteId is not { } id
                    || !InterimSiteSync.All(site).Any(i => i.SiteId == id),
                InterimSiteChangeAction.Add => change.Proposed is null,
                _ => true,
            };
            if (refused)
                return Results.Conflict(
                    change.Action == InterimSiteChangeAction.Add
                        ? "An interim site the update adds has no details, so the update cannot be granted."
                        : $"Interim site '{change.InterimSiteId}' is no longer on the overseas site as the update expects, so the update cannot be granted."
                );
        }
        return null;
    }

    /// <summary>
    /// The update's details written onto the legacy site. The free-text address the site keeps is rebuilt from its
    /// parts as the operator's own ORS journey builds it, so it doesn't go on showing the old address.
    /// </summary>
    private static void ApplyDetails(OverseasSiteModel site, OverseasSiteDetails details)
    {
        var addressChanged = site.AddressLine1 != details.AddressLine1 || site.TownOrCity != details.TownOrCity;
        site.SiteName = details.SiteName ?? site.SiteName;
        site.AddressLine1 = details.AddressLine1;
        site.AddressLine2 = details.AddressLine2;
        site.TownOrCity = details.TownOrCity;
        site.ContactName = details.ContactName;
        site.ContactEmail = details.ContactEmail;
        site.ContactPhone = details.ContactPhone;
        site.RepatriatedLoads = details.RepatriatedLoads;
        if (addressChanged && !string.IsNullOrWhiteSpace(site.SiteAddress))
            site.SiteAddress = OverseasSiteAddress.Format(site.AddressLine1, site.TownOrCity, site.Country);
    }

    private sealed record LegacyTarget(
        AccreditationChangeRequest ChangeRequest,
        IAccreditationApplicationPersistence Applications,
        IServiceProvider Services,
        IClientSessionHandle? Session
    )
    {
        public bool InTransaction => Session is not null;
    }

    // Each interim site the update adds that isn't on the ORS yet, given the next number through SiteIdAllocation as
    // the operator's own add is (AccreditationApplicationEndpoints.AddInterimSite): its 999 capacity check, and the
    // guarded write that persists the site only if no other writer has claimed the number, re-reading on a lost race.
    // Each change records the id of the interim site it added.
    //
    // Each guarded write commits on its own terms: the unit of work rolls back on an exception, not on a returned
    // error. So the registration must have a number for every new site before the first is written, and a mint that
    // still fails after an earlier one was written (a concurrent writer took the last numbers in between) throws, so
    // the update's partial adds roll back with it; the retry then meets the capacity check.
    private static async Task<(IResult? Error, AccreditationApplicationModel Application)> MintInterimSitesAsync(
        LegacyTarget target,
        AccreditationApplicationModel application,
        ChangeRequestSite item,
        DateTime validFrom
    )
    {
        var adds = item.InterimSiteChanges.Where(c => c.Action == InterimSiteChangeAction.Add).ToList();
        if (await RefuseMintingAsync(target, application, item, adds, validFrom) is { } full)
            return (full, application);

        var claimed = new List<GrantedInterim>();
        var mintedAny = false;
        foreach (var change in adds)
        {
            var added = AddedBefore(AccreditedSite(application, item)!, item, change, validFrom, claimed, target.InTransaction);
            if (added is null)
            {
                var (error, created, persisted) = await SiteIdAllocation.AllocateGeneratedIdAsync(
                    target.Applications,
                    target.ChangeRequest.OrganisationId,
                    target.ChangeRequest.AccreditationApplicationIdOf(item)!,
                    application,
                    InterimSiteNumberAllocation(target, item, change.Proposed!, validFrom),
                    reread => RefuseGrant(reread, item),
                    target.Session
                );
                if (error is not null || created is null || persisted is null)
                {
                    if (mintedAny)
                        throw new ChangeRequestWriteConflictException();
                    return (error ?? Results.Problem("Failed to add an interim site."), application);
                }
                (added, application, mintedAny) = (created, persisted, true);
            }
            change.InterimSiteId = added.SiteId;
            change.InterimSiteNumber = added.SiteNumber;
            claimed.Add(new GrantedInterim(added, InterimSiteStatus.Active));
        }
        return (null, application);
    }

    // A 422 when the registration has fewer interim site numbers left than the update has new sites to number, before
    // anything is written. Sites an earlier run of this grant already added need none.
    private static async Task<IResult?> RefuseMintingAsync(
        LegacyTarget target,
        AccreditationApplicationModel application,
        ChangeRequestSite item,
        List<InterimSiteChange> adds,
        DateTime validFrom
    )
    {
        var site = AccreditedSite(application, item)!;
        var found = new List<GrantedInterim>();
        var needed = 0;
        foreach (var change in adds)
        {
            if (AddedBefore(site, item, change, validFrom, found, target.InTransaction) is { } added)
                found.Add(new GrantedInterim(added, InterimSiteStatus.Active));
            else
                needed++;
        }
        if (needed == 0)
            return null;

        var scope = await SiteIdAllocation.InterimSiteNumberScopeAsync(
            target.Applications,
            application,
            target.Services.GetRequiredService<IModelInterimSiteNumbers>(),
            target.Session
        );
        return OrsIdGenerator.HasRoomFor(scope, needed) ? null : SiteIdAllocation.CapacityReached(InterimSitesNoun);
    }

    private const string InterimSitesNoun = "interim sites";

    private static GeneratedIdAllocation<InterimSiteModel> InterimSiteNumberAllocation(
        LegacyTarget target,
        ChangeRequestSite item,
        InterimSiteDetails details,
        DateTime validFrom
    ) =>
        new(
            CapacityNoun: InterimSitesNoun,
            IdName: "interim site number",
            Scope: application =>
                SiteIdAllocation.InterimSiteNumberScopeAsync(
                    target.Applications,
                    application,
                    target.Services.GetRequiredService<IModelInterimSiteNumbers>(),
                    target.Session
                ),
            Attach: (application, siteNumber) =>
            {
                // RefuseGrant has found the ORS on this read and normalised its interim sites.
                var site = AccreditedSite(application, item)!;
                var interim = SiteIdAllocation.BuildInterimSite(
                    SiteIdAllocation.NextSiteId(application.OverseasSites!),
                    siteNumber,
                    details,
                    validFrom
                );
                site.InterimSites.Add(interim);
                InterimSiteSync.SyncMirror(site);
                return (null, interim);
            },
            WriteIfAbsent: (application, siteNumber) =>
                target.Applications.UpdateIfInterimSiteNumberAbsentAsync(application, siteNumber, target.Session)
        );

    // The update's interim site changes applied to the ORS. The sites it adds are already on it (MintInterimSitesAsync).
    private static List<GrantedInterim> ApplyInterimChanges(
        OverseasSiteModel site,
        ChangeRequestSite item,
        DateTime validFrom,
        bool inTransaction
    )
    {
        var granted = new List<GrantedInterim>();
        foreach (var change in item.InterimSiteChanges)
        {
            switch (change.Action)
            {
                case InterimSiteChangeAction.Change:
                    var changed = UpdateOverseasSiteRules.ActiveInterimSite(site, change.InterimSiteId!.Value)!;
                    CopyDetails(changed, change.Proposed!);
                    granted.Add(new GrantedInterim(changed, InterimSiteStatus.Active));
                    break;

                case InterimSiteChangeAction.Remove:
                    var removed = InterimSiteSync.All(site).First(i => i.SiteId == change.InterimSiteId);
                    InterimSiteStatusHistory.Withdraw(removed, validFrom);
                    granted.Add(new GrantedInterim(removed, InterimSiteStatus.Withdrawn));
                    break;

                case InterimSiteChangeAction.Add:
                    var added =
                        AddedBefore(site, item, change, validFrom, granted, inTransaction)
                        ?? throw new InvalidOperationException(
                            $"Interim site '{change.InterimSiteId}' the update added is not on the overseas site."
                        );
                    granted.Add(new GrantedInterim(added, InterimSiteStatus.Active));
                    break;
            }
        }
        return granted;
    }

    // The interim site this add already put on the ORS: by the id the grant recorded on the change. In a transaction
    // that is the only way: a run that didn't commit its item write rolled back its interim sites too, so there is
    // nothing else to find. Without one (dual-write off, Development only) a lost item write takes that id with it,
    // so the site is found by having been added from this update's valid-from date with these details. That is not
    // unique to this grant (another update approved the same day could add an identical site), so it skips sites
    // already withdrawn and sites this update removes, which a lost run cannot have added.
    private static InterimSiteModel? AddedBefore(
        OverseasSiteModel site,
        ChangeRequestSite item,
        InterimSiteChange change,
        DateTime validFrom,
        List<GrantedInterim> granted,
        bool inTransaction
    )
    {
        var claimed = granted.Select(g => g.Interim.SiteId).ToHashSet();
        var candidates = InterimSiteSync.All(site).Where(i => !claimed.Contains(i.SiteId));
        if (change.InterimSiteId is { } id)
            return candidates.FirstOrDefault(i => i.SiteId == id);
        if (inTransaction)
            return null;

        var removing = item
            .InterimSiteChanges.Where(c => c.Action == InterimSiteChangeAction.Remove && c.InterimSiteId is not null)
            .Select(c => c.InterimSiteId!.Value)
            .ToHashSet();
        return candidates.FirstOrDefault(i =>
            i.IsNewSite
            && i.RemovedAt is null
            && !removing.Contains(i.SiteId)
            && i.CreatedAt == validFrom
            && InterimSiteDetails.From(i) == change.Proposed
        );
    }

    // RA-682: the update's own change to an interim site keeps its country and recycling operations (SetInterimChange),
    // so copying them is a no-op there; RA-856 AC02B: the operator's response may change them, and then they are copied.
    private static void CopyDetails(InterimSiteModel interim, InterimSiteDetails proposed)
    {
        interim.Country = proposed.Country;
        interim.OperationCodes = [.. proposed.OperationCodes];
        interim.SiteName = proposed.SiteName;
        interim.AddressLine1 = proposed.AddressLine1;
        interim.AddressLine2 = proposed.AddressLine2;
        interim.TownOrCity = proposed.TownOrCity;
        interim.StateOrRegion = proposed.StateOrRegion;
        interim.Postcode = proposed.Postcode;
        interim.ContactName = proposed.ContactName;
        interim.ContactEmail = proposed.ContactEmail;
        interim.ContactPhone = proposed.ContactPhone;
    }

    private static async Task GrantInModelAsync(
        ApplicationGroupStores stores,
        ObjectId applicationId,
        OverseasSiteModel site,
        GrantedUpdate granted,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        var (item, interims, interimOnly, addedAnswers) = granted;
        var (entity, ors) = await ChangeRequestGrant.FindInModelAsync(
            stores,
            applicationId,
            site.OrsId,
            session,
            cancellationToken
        );
        var change = ChangeInfo.Of(ChangeReason.ChangeRequestGranted, applicationId, ors.OrsId);

        // One ORS version for the details and every interim site; an update that changes nothing writes nothing, so
        // a replay is a no-op.
        if (!interimOnly)
        {
            ApplyDetails(ors, UpdateOverseasSiteRules.GrantedDetails(Details(ors), item));
            ChangeRequestGrant.ApplySuppliedAnswers(ors, NotHeldBy(ors, addedAnswers), site);
        }
        foreach (var (interim, status) in interims)
            ApplyInterim(ors, interim, status);
        await stores.OverseasSites.Versions.UpdateAsync(ors, ors.Version, change, session, cancellationToken);

        // RA-667: an add's BES evidence joins the Accreditation with its new entry (ChangeRequestGrant).
        if (interimOnly)
            return;

        // The new BES files join the ORS's entry on the Accreditation, as the legacy site's: the entry is what the
        // accreditation serves as the site's evidence. Not a new entry: the ORS is already accredited.
        var files = LegacyApplicationMapper.ToBesEvidence(item.BesEvidence)?.BesEvidenceUploads ?? [];
        if (files.Count == 0)
            return;
        var accreditation =
            await ChangeRequestGrant.FindAccreditationAsync(stores, entity, session, cancellationToken)
            ?? throw new InvalidOperationException($"Application {applicationId} has no Accreditation.");
        var entry =
            accreditation.AccreditationOverseasSites.Find(e => e.OverseasSiteId == ors.EntityId)
            ?? throw new InvalidOperationException(
                $"Application {applicationId}'s Accreditation has no entry for ORS {ors.OrsId}."
            );
        var held = entry.BesEvidence.Select(f => f.FileId).ToHashSet();
        var added = files.Where(f => !held.Contains(f.FileId)).ToList();
        if (added.Count == 0)
            return;
        entry.BesEvidence.AddRange(added);
        await stores.Accreditations.Versions.UpdateAsync(
            accreditation,
            accreditation.Version,
            change,
            session,
            cancellationToken
        );
    }

    private static OverseasSiteDetails Details(OverseasSiteEntity ors) =>
        new()
        {
            SiteName = ors.SiteName,
            AddressLine1 = ors.Address?.Line1,
            AddressLine2 = ors.Address?.Line2,
            TownOrCity = ors.Address?.TownOrCity,
            ContactName = ors.Contact?.FullName,
            ContactEmail = ors.Contact?.Email,
            ContactPhone = ors.Contact?.Phone,
            RepatriatedLoads = ors.RepatriatedLoads,
        };

    private static void ApplyDetails(OverseasSiteEntity ors, OverseasSiteDetails details)
    {
        if (details == Details(ors))
            return;

        var addressChanged =
            ors.Address?.Line1 != details.AddressLine1 || ors.Address?.TownOrCity != details.TownOrCity;
        ors.SiteName = details.SiteName;
        ors.Address ??= new PostalAddress { Country = ors.Country };
        ors.Address.Line1 = details.AddressLine1;
        ors.Address.Line2 = details.AddressLine2;
        ors.Address.TownOrCity = details.TownOrCity;
        ors.Contact ??= new ContactPerson();
        ors.Contact.FullName = details.ContactName;
        ors.Contact.Email = details.ContactEmail;
        ors.Contact.Phone = details.ContactPhone;
        ors.RepatriatedLoads = details.RepatriatedLoads;
        if (addressChanged && !string.IsNullOrWhiteSpace(ors.FormattedAddress))
            ors.FormattedAddress = OverseasSiteAddress.Format(ors.Address.Line1, ors.Address.TownOrCity, ors.Country);
    }

    // The interim site as the legacy grant left it, under the number the model knows it by (the migration may have
    // renumbered it), with the status the grant gives it.
    internal static void ApplyInterim(OverseasSiteEntity ors, InterimSiteModel interim, InterimSiteStatus status)
    {
        var stored = LegacySiteMapper.FindInterim(ors, interim.SiteNumber);
        var details = LegacySiteMapper.ToInterimSite(interim, stored?.SiteNumber ?? interim.SiteNumber);
        if (stored is null)
        {
            details.Status = status;
            ors.InterimSites.Add(details);
            return;
        }

        stored.SiteName = details.SiteName;
        stored.Address = details.Address;
        stored.Contact = details.Contact;
        stored.OperationCodes = details.OperationCodes;
        stored.RemovedAt = details.RemovedAt;
        stored.CreatedAt ??= details.CreatedAt;
        if (stored.Status != status)
        {
            OverseasSiteTransitions.Interim.EnsureCanTransition(stored.Status, status);
            stored.Status = status;
        }
    }
}
