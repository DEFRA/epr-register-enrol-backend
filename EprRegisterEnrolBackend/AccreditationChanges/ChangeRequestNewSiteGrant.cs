using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Utils;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-659: grants a new registered ORS (an add-new-overseas-site item). The site joins the operator's registration as
/// an Active registered ORS, first approved on the grant date Case Management sent (the UK date the caseworker
/// confirmed contact after approving), and not selected on any accreditation. Registered only, it has no validity dates
/// (bnb.22: Valid from and Valid to apply only to an ORS approved on an accreditation):
/// <list type="bullet">
/// <item>in the domain model, as a new ORS of the registration under the ORS id the item was given at submission,
/// first approved on the grant date;</item>
/// <item>in legacy, when the registration has a current-year Approved accreditation application (the one the manage
/// page lists the registration's ORSs from), as an unselected site on it with no validFrom, which the unit of work's
/// sync then links to that ORS. A registration-only operator has no legacy document; its manage page lists the
/// model's Active ORSs.</item>
/// </list>
/// RA-667: a New approved ORS (a selected item) is also approved on the accreditation the operator chose it for (the
/// item's own), from the Valid from date the regulator entered: selected on the legacy site, with the item's
/// accreditation answers and BES evidence, and given an entry on the model's Accreditation, as an add-ORS grant
/// (<see cref="ChangeRequestGrant"/>) approves a registered one. Its Valid to stays empty: it is the last day a withdrawn ORS is accredited.
/// Its interim sites (task 012) are then numbered and created on it, as an add-ORS grant creates an add's.
/// It runs in the dual-write unit of work with the item's own write, so they commit or roll back together.
/// </summary>
/// <remarks>
/// Each write is skipped when it is already made, so a grant replayed after a partial write without a transaction
/// (dual-write off, in Development only) completes it rather than doing it twice. Every check runs before any write,
/// so a refusal writes nothing.
/// </remarks>
internal static class ChangeRequestNewSiteGrant
{
    /// <summary>
    /// The registration's current Approved accreditation application for the grant's year, which the site is also
    /// added to in legacy; null for a registration-only operator. It is the one the operator's /manage pages show, so
    /// its year is <see cref="CurrentYear.Of"/> the grant date, which a test environment's override can move on. The
    /// status push resolves it before the unit of work, so the unit of work migrates and syncs it, and the grant reads
    /// it again in the session.
    /// </summary>
    public static async Task<AccreditationApplicationModel?> AccreditationAsync(
        IAccreditationApplicationPersistence applications,
        IConfiguration configuration,
        TimeProvider clock,
        AccreditationChangeRequest changeRequest,
        DateTime validFrom,
        IClientSessionHandle? session
    )
    {
        if (changeRequest.RegistrationId is not { } registrationId)
            return null;
        async Task<AccreditationApplicationModel?> ApprovedForAsync(int year)
        {
            var live = await applications.GetLiveByRegistrationAsync(
                changeRequest.OrganisationId,
                registrationId,
                changeRequest.MaterialType,
                year,
                session
            );
            return live is { ApplicationStatus: ApplicationStatus.Approved } ? live : null;
        }
        return await ApprovedForAsync(CurrentYear.Of(validFrom, clock, configuration));
    }

    /// <summary>
    /// Applies the grant to everything but the item, which the caller writes last. A 409 before any write when there
    /// is nothing to grant: the request was never submitted, the item has no ORS id, or the ORS id is already taken on
    /// the registration or its accreditation by anything but this grant.
    /// </summary>
    /// <exception cref="ChangeRequestWriteConflictException">The legacy application changed since it was read.</exception>
    /// <exception cref="InvalidOperationException">The domain model lacks the registration.</exception>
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
        if (
            changeRequest.SubmittedAt is null
            || string.IsNullOrWhiteSpace(item.OrsId)
            || changeRequest.RegistrationId is not { } reExRegistrationId
        )
            return Results.Conflict("The change request has no submission date, ORS id or registration to grant it on.");

        var validFrom = decision.EffectiveDate;
        var site = LegacySite(item, validFrom);

        // Without dual-write there is no session and no model to write, as for every other write path.
        ModelGrant? model = null;
        if (session is not null)
        {
            model = await ReadModelAsync(services, reExRegistrationId, item.OrsId, session, cancellationToken);
            if (model.Ors is { } existing && !IsThisGrant(existing, validFrom))
                return Results.Conflict(
                    $"The registration already has an ORS {item.OrsId}, so the new ORS cannot be granted."
                );
        }

        var approved = item.Selected == true;
        var (accreditation, unresolved) = await ResolveAccreditationAsync(
            changeRequest,
            item,
            validFrom,
            applications,
            services,
            session
        );
        if (unresolved is not null)
            return unresolved;

        var held = accreditation?.OverseasSites?.Sites.Find(s => s.OrsId == item.OrsId);
        if (HeldOtherwise(held, site))
            return Results.Conflict(
                $"The accreditation already has an ORS {item.OrsId}, so the new ORS cannot be granted."
            );
        // RA-667 task 012: its interim sites are numbered below, after the ORS is written, so the registration must
        // have the numbers first.
        if (
            approved
            && held is null
            && await ChangeRequestUpdateGrant.RefuseNewSiteInterimsAsync(item, accreditation!, applications, services, session)
                is { } full
        )
            return full;

        var ors = model is { Ors: null }
            ? await InsertOrsAsync(model.Registration, item, site, validFrom, services, session, cancellationToken)
            : model?.Ors;

        await AddToAccreditationAsync(accreditation, held, site, applications, session);

        if (approved && ors is not null)
            await ApproveInModelAsync(
                services.GetRequiredService<ApplicationGroupStores>(),
                accreditation!,
                held ?? site,
                ors,
                validFrom,
                session!,
                cancellationToken
            );

        await ApplyInterimChangesAsync(changeRequest, item, validFrom, applications, services, session, cancellationToken);

        return null;
    }

    // The accreditation the site is also added to in legacy, or null for a registration-only operator; or a 409 when a
    // New approved ORS has none to be approved on.
    private static async Task<(AccreditationApplicationModel? Accreditation, IResult? Conflict)> ResolveAccreditationAsync(
        AccreditationChangeRequest changeRequest,
        ChangeRequestSite item,
        DateTime validFrom,
        IAccreditationApplicationPersistence applications,
        IServiceProvider services,
        IClientSessionHandle? session
    )
    {
        if (item.Selected != true)
        {
            var current = await AccreditationAsync(
                applications,
                services.GetRequiredService<IConfiguration>(),
                services.GetRequiredService<TimeProvider>(),
                changeRequest,
                validFrom,
                session
            );
            return (current, null);
        }

        // RA-667: the accreditation the operator added it to, recorded on the item when they chose to.
        var accreditation = changeRequest.AccreditationApplicationIdOf(item) is { } applicationId
            ? await applications.GetByIdAsync(changeRequest.OrganisationId, applicationId, session)
            : null;
        return accreditation is null
            ? (null, Results.Conflict("The new approved ORS has no accreditation to be approved on."))
            : (accreditation, null);
    }

    // The accreditation already holds the ORS, other than as this grant's own earlier write.
    private static bool HeldOtherwise(OverseasSiteModel? held, OverseasSiteModel site) =>
        held is not null && (held.Selected != site.Selected || held.ValidFrom != site.ValidFrom);

    // The new ORS written to the model, with a New approved ORS's accreditation answers.
    private static async Task<OverseasSiteEntity> InsertOrsAsync(
        RegistrationEntity registration,
        ChangeRequestSite item,
        OverseasSiteModel site,
        DateTime validFrom,
        IServiceProvider services,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        var created = NewOrs(registration, item, validFrom);
        if (item.Selected == true)
            ChangeRequestGrant.ApplySuppliedAnswers(created, item.Answers, site);
        return await services
            .GetRequiredService<OverseasSiteVersionStore>()
            .Versions.InsertAsync(
                created,
                ChangeInfo.Of(ChangeReason.ChangeRequestGranted, orsId: created.OrsId),
                session,
                cancellationToken
            );
    }

    // The site joins the legacy accreditation under its next site id, unless it holds it already.
    private static async Task AddToAccreditationAsync(
        AccreditationApplicationModel? accreditation,
        OverseasSiteModel? held,
        OverseasSiteModel site,
        IAccreditationApplicationPersistence applications,
        IClientSessionHandle? session
    )
    {
        if (accreditation is null || held is not null)
            return;
        accreditation.OverseasSites ??= new AccreditationApplicationOverseasSites();
        site.SiteId = SiteIdAllocation.NextSiteId(accreditation.OverseasSites);
        accreditation.OverseasSites.Sites.Add(site);
        if (await applications.UpdateAsync(accreditation, session) is null)
            throw new ChangeRequestWriteConflictException();
    }

    // RA-667 task 012: a New approved ORS's interim sites, last, numbered from the registration-wide allocation and
    // created Active on the ORS from the Valid from date, in legacy and the model, as an add-ORS grant creates an
    // add's. The capacity was checked before any write (RefuseNewSiteInterimsAsync); a refusal now (a concurrent writer
    // took the last numbers) throws, so the grant's writes roll back with it.
    private static async Task ApplyInterimChangesAsync(
        AccreditationChangeRequest changeRequest,
        ChangeRequestSite item,
        DateTime validFrom,
        IAccreditationApplicationPersistence applications,
        IServiceProvider services,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        if (item.Selected != true || item.InterimSiteChanges.Count == 0)
            return;
        var refused = await ChangeRequestUpdateGrant.ApplyInterimChangesAsync(
            changeRequest,
            item,
            validFrom,
            applications,
            services,
            session,
            cancellationToken
        );
        if (refused is not null)
            throw new ChangeRequestWriteConflictException();
    }

    // RA-667: the model's Accreditation gains an entry for the new ORS, accredited from the regulator's date, as an
    // add-ORS grant adds one. It is added once, with the legacy write it mirrors, so a replay writes nothing.
    private static async Task ApproveInModelAsync(
        ApplicationGroupStores stores,
        AccreditationApplicationModel application,
        OverseasSiteModel site,
        OverseasSiteEntity ors,
        DateTime validFrom,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        var applicationId = application.Id!.Value;
        var (entity, _) = await ChangeRequestGrant.FindInModelAsync(
            stores,
            applicationId,
            ors.OrsId,
            session,
            cancellationToken
        );
        var accreditation =
            await ChangeRequestGrant.FindAccreditationAsync(stores, entity, session, cancellationToken)
            ?? throw new InvalidOperationException($"Application {applicationId} has no Accreditation.");
        if (accreditation.AccreditationOverseasSites.Exists(e => e.OverseasSiteId == ors.EntityId))
            return;

        var entry = AccreditationFromApplication.SiteEntry(site, ors.EntityId);
        entry.AccreditedFrom = validFrom;
        accreditation.AccreditationOverseasSites.Add(entry);
        await stores.Accreditations.Versions.UpdateAsync(
            accreditation,
            accreditation.Version,
            ChangeInfo.Of(ChangeReason.ChangeRequestGranted, applicationId, ors.OrsId),
            session,
            cancellationToken
        );
    }

    internal sealed record ModelGrant(RegistrationEntity Registration, OverseasSiteEntity? Ors);

    internal static async Task<ModelGrant> ReadModelAsync(
        IServiceProvider services,
        string reExRegistrationId,
        string orsId,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        var registration =
            await services
                .GetRequiredService<RegistrationVersionStore>()
                .Versions.FindCurrentAsync(
                    Builders<RegistrationEntity>.Filter.Eq(r => r.ReExRegistrationId, reExRegistrationId),
                    session,
                    cancellationToken
                )
            ?? throw new InvalidOperationException($"Registration {reExRegistrationId} is not in the domain model.");
        var ors = await services
            .GetRequiredService<OverseasSiteVersionStore>()
            .Versions.FindCurrentAsync(
                Builders<OverseasSiteEntity>.Filter.Eq(s => s.RegistrationId, registration.EntityId)
                    & Builders<OverseasSiteEntity>.Filter.Eq(s => s.OrsId, orsId),
                session,
                cancellationToken
            );
        return new ModelGrant(registration, ors);
    }

    // This grant's own earlier write: an Active ORS first approved by a change request on this grant's date.
    private static bool IsThisGrant(OverseasSiteEntity ors, DateTime validFrom) =>
        ors.Status == OverseasSiteStatus.Active
        && ors.FirstApprovalSource == FirstApprovalSource.RegisteredByChangeRequest
        && ors.FirstApprovedAt == validFrom;

    // The new ORS with the details the operator gave, Active on the registration from the grant date.
    private static OverseasSiteEntity NewOrs(RegistrationEntity registration, ChangeRequestSite item, DateTime validFrom)
    {
        var answers = item.Answers;
        var ors = new OverseasSiteEntity
        {
            RegistrationId = registration.EntityId,
            OrsId = item.OrsId,
            SiteName = item.SiteName,
            Address = new PostalAddress
            {
                Line1 = answers.AddressLine1,
                Line2 = answers.AddressLine2,
                TownOrCity = answers.TownOrCity,
                Region = answers.StateOrRegion,
                Postcode = answers.Postcode,
                Country = answers.Country,
            },
            FormattedAddress = OverseasSiteAddress.Format(answers.AddressLine1, answers.TownOrCity, answers.Country),
            Country = answers.Country,
            IsEu = answers.Country is { } eu && CountryClassifications.IsEu(eu),
            IsOecd = answers.Country is { } oecd && CountryClassifications.IsOecd(oecd),
            Coordinates = answers.Coordinates,
            Contact = new ContactPerson
            {
                FullName = answers.ContactName,
                Email = answers.ContactEmail,
                Phone = answers.ContactPhone,
            },
            OperationCodes = [.. answers.OperationCodes ?? []],
            Status = OverseasSiteStatus.Active,
            Origin = SiteOrigin.Operator,
        };
        ors.RecordFirstApproval(validFrom, FirstApprovalSource.RegisteredByChangeRequest);
        return ors;
    }

    // The site as a legacy accreditation application holds a registered ORS: not selected, with no validity dates
    // (bnb.22: they apply only to an approved ORS), and not new (a new site is one the application itself proposes).
    // Its site id is the application's next.
    // RA-667: a New approved ORS's is selected, valid from the regulator's date with no valid-to date, and holds the
    // accreditation answers and BES evidence the operator gave.
    private static OverseasSiteModel LegacySite(ChangeRequestSite item, DateTime validFrom)
    {
        var site = RegisteredLegacySite(item);
        if (item.Selected != true)
            return site;
        site.Selected = true;
        site.ValidFrom = SiteApprovalDate.Format(validFrom);
        ChangeRequestGrant.ApplySuppliedAnswers(site, item.Answers);
        ChangeRequestGrant.AddBesEvidence(site, item.BesEvidence);
        return site;
    }

    private static OverseasSiteModel RegisteredLegacySite(ChangeRequestSite item)
    {
        var answers = item.Answers;
        return new OverseasSiteModel
        {
            SiteId = 0,
            OrsId = item.OrsId,
            SiteName = item.SiteName,
            SiteAddress = OverseasSiteAddress.Format(answers.AddressLine1, answers.TownOrCity, answers.Country),
            AddressLine1 = answers.AddressLine1,
            AddressLine2 = answers.AddressLine2,
            TownOrCity = answers.TownOrCity,
            Country = answers.Country,
            IsEu = answers.Country is { } eu && CountryClassifications.IsEu(eu),
            IsOecd = answers.Country is { } oecd && CountryClassifications.IsOecd(oecd),
            Coordinates = answers.Coordinates,
            ContactName = answers.ContactName,
            ContactEmail = answers.ContactEmail,
            ContactPhone = answers.ContactPhone,
            OperationCodes = [.. answers.OperationCodes ?? []],
            Selected = false,
            IsNewSite = false,
        };
    }
}
