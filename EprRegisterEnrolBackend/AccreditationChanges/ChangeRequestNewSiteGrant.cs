using EprRegisterEnrolBackend.DomainModel.DualWrite;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Utils;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-659: grants a new registered ORS (an add-new-overseas-site item). The site joins the operator's registration as
/// an Active registered ORS, valid from the grant date Case Management sent (the UK date the caseworker confirmed
/// contact after approving) with no valid-to date, and not selected on any accreditation:
/// <list type="bullet">
/// <item>in the domain model, as a new ORS of the registration under the ORS id the item was given at submission,
/// first approved on the grant date;</item>
/// <item>in legacy, when the registration has a current-year Approved accreditation application (the one the manage
/// page lists the registration's ORSs from), as an unselected site on it, which the unit of work's sync then links to
/// that ORS. A registration-only operator has no legacy document; its manage page lists the model's Active ORSs.</item>
/// </list>
/// RA-659 (user, 2026-12-03): with every detail re-accreditation's add-ORS takes, its Basel/OECD codes, rejected or
/// returned loads, conditions of export and interim sites included. Each interim site is Active from the grant date
/// under a new number from the registration's interim site series (both stores' numbers), recorded on its change.
/// It runs in the dual-write unit of work with the item's own write, so they commit or roll back together.
/// </summary>
/// <remarks>
/// Each write is skipped when it is already made, so a grant replayed after a partial write without a transaction
/// (dual-write off, in Development only) completes it rather than doing it twice. Every check runs before any write,
/// so a refusal writes nothing.
/// </remarks>
internal static class ChangeRequestNewSiteGrant
{
    // TEMPORARY, with FeatureFlags.InYearChanges2027FallbackEnabledKey: delete with the flag in January 2027.
    private const int FallbackFromYear = 2026;
    private const int FallbackToYear = 2027;

    /// <summary>
    /// The registration's current Approved accreditation application for the grant's year, which the site is also
    /// added to in legacy; null for a registration-only operator. It is the one the operator's /manage pages show, so
    /// with the temporary 2027 fallback on, a 2026 grant with no Approved 2026 accreditation uses the 2027 one. The
    /// status push resolves it before the unit of work, so the unit of work migrates and syncs it, and the grant reads
    /// it again in the session.
    /// </summary>
    public static async Task<AccreditationApplicationModel?> AccreditationAsync(
        IAccreditationApplicationPersistence applications,
        IConfiguration configuration,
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
        var approved = await ApprovedForAsync(validFrom.Year);
        if (
            approved is null
            && validFrom.Year == FallbackFromYear
            && configuration.GetValue<bool>(FeatureFlags.InYearChanges2027FallbackEnabledKey)
        )
            return await ApprovedForAsync(FallbackToYear);
        return approved;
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

        var validFrom = decision.ValidFrom;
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

        var accreditation = await AccreditationAsync(
            applications,
            services.GetRequiredService<IConfiguration>(),
            changeRequest,
            validFrom,
            session
        );
        var held = accreditation?.OverseasSites?.Sites.Find(s => s.OrsId == item.OrsId);
        if (held is not null && (held.Selected || held.ValidFrom != site.ValidFrom))
            return Results.Conflict(
                $"The accreditation already has an ORS {item.OrsId}, so the new ORS cannot be granted."
            );

        if (
            await NumberInterimSitesAsync(item, reExRegistrationId, model?.Registration, applications, services, session)
            is { } full
        )
            return full;

        if (model is { Ors: null })
        {
            var ors = NewOrs(model.Registration, item, validFrom);
            await services
                .GetRequiredService<OverseasSiteVersionStore>()
                .Versions.InsertAsync(
                    ors,
                    ChangeInfo.Of(ChangeReason.ChangeRequestGranted, orsId: ors.OrsId),
                    session,
                    cancellationToken
                );
        }

        if (accreditation is not null && held is null)
        {
            accreditation.OverseasSites ??= new AccreditationApplicationOverseasSites();
            site.SiteId = SiteIdAllocation.NextSiteId(accreditation.OverseasSites);
            accreditation.OverseasSites.Sites.Add(site);
            foreach (var details in AddedInterimSites(item))
                site.InterimSites.Add(
                    SiteIdAllocation.BuildInterimSite(
                        SiteIdAllocation.NextSiteId(accreditation.OverseasSites),
                        details.SiteNumber,
                        details.Proposed,
                        validFrom
                    )
                );
            InterimSiteSync.SyncMirror(site);
            if (await applications.UpdateAsync(accreditation, session) is null)
                throw new ChangeRequestWriteConflictException();
        }

        return null;
    }

    private const string InterimSitesNoun = "interim sites";

    private sealed record AddedInterimSite(string SiteNumber, InterimSiteDetails Proposed);

    // The new ORS's interim sites, each with the number NumberInterimSitesAsync gave it.
    private static IEnumerable<AddedInterimSite> AddedInterimSites(ChangeRequestSite item) =>
        item.InterimSiteChanges.Where(c => c.Action == InterimSiteChangeAction.Add && c.Proposed is not null)
            .Select(c => new AddedInterimSite(c.SiteNumber!, c.Proposed!));

    // Gives each interim site the new ORS adds that has no number yet the registration's next interim site number:
    // the series every interim site of the registration's accreditation applications and domain-model ORSs is
    // numbered from. A 422 before any write when too few are left. A number once given stays the change's, so a
    // grant run again after a rollback gives the same ones.
    private static async Task<IResult?> NumberInterimSitesAsync(
        ChangeRequestSite item,
        string reExRegistrationId,
        RegistrationEntity? registration,
        IAccreditationApplicationPersistence applications,
        IServiceProvider services,
        IClientSessionHandle? session
    )
    {
        var unnumbered = item
            .InterimSiteChanges.Where(c =>
                c.Action == InterimSiteChangeAction.Add && c.Proposed is not null && string.IsNullOrWhiteSpace(c.SiteNumber)
            )
            .ToList();
        if (unnumbered.Count == 0)
            return null;

        var used = (await applications.GetInterimSiteNumbersByRegistrationAsync(reExRegistrationId, session))
            .Concat(item.InterimSiteChanges.Select(c => c.SiteNumber).OfType<string>())
            .Select(n => (string?)n)
            .ToList();
        if (registration is not null)
            used.AddRange(
                await services.GetRequiredService<IModelInterimSiteNumbers>().GetAsync(registration.EntityId, session)
            );
        if (!OrsIdGenerator.HasRoomFor(used, unnumbered.Count))
            return SiteIdAllocation.CapacityReached(InterimSitesNoun);
        foreach (var change in unnumbered)
        {
            change.SiteNumber = OrsIdGenerator.GenerateNext(used).OrsId;
            used.Add(change.SiteNumber);
        }
        return null;
    }

    private sealed record ModelGrant(RegistrationEntity Registration, OverseasSiteEntity? Ors);

    private static async Task<ModelGrant> ReadModelAsync(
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
            BaselOecdCodes = [.. answers.BaselOecdCodes ?? []],
            RepatriatedLoads = answers.RejectedLoadsArrangements,
            ConditionsOfExport = answers.ConditionsOfExport,
            InterimSites = [.. AddedInterimSites(item).Select(i => NewInterimSite(i, validFrom))],
            Status = OverseasSiteStatus.Active,
            Origin = SiteOrigin.Operator,
        };
        ors.RecordFirstApproval(validFrom, FirstApprovalSource.RegisteredByChangeRequest);
        return ors;
    }

    // An interim site of the new ORS, Active from the grant date.
    private static InterimSiteEntry NewInterimSite(AddedInterimSite added, DateTime validFrom)
    {
        var details = added.Proposed;
        return new InterimSiteEntry
        {
            SiteNumber = added.SiteNumber,
            SiteName = details.SiteName,
            Address = new PostalAddress
            {
                Line1 = details.AddressLine1,
                Line2 = details.AddressLine2,
                TownOrCity = details.TownOrCity,
                Region = details.StateOrRegion,
                Postcode = details.Postcode,
                Country = details.Country,
            },
            Contact = new ContactPerson
            {
                FullName = details.ContactName,
                Email = details.ContactEmail,
                Phone = details.ContactPhone,
            },
            OperationCodes = [.. details.OperationCodes],
            Status = InterimSiteStatus.Active,
            CreatedAt = validFrom,
        };
    }

    // The site as a legacy accreditation application holds a registered ORS: not selected, valid from the grant date,
    // and not new (a new site is one the application itself proposes). Its site id is the application's next.
    private static OverseasSiteModel LegacySite(ChangeRequestSite item, DateTime validFrom)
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
            Code1 = answers.BaselOecdCodes?.ElementAtOrDefault(0),
            Code2 = answers.BaselOecdCodes?.ElementAtOrDefault(1),
            Code3 = answers.BaselOecdCodes?.ElementAtOrDefault(2),
            RepatriatedLoads = answers.RejectedLoadsArrangements,
            ConditionsOfExport = answers.ConditionsOfExport,
            ValidFrom = SiteApprovalDate.Format(validFrom),
            Selected = false,
            IsNewSite = false,
        };
    }
}
