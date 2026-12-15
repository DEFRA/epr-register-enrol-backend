using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.Registrations;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.OrsIdAlignment;

public enum OrsIdRegistrationLookupOutcome
{
    Found,

    /// <summary>No application holds the registration number as its current number.</summary>
    NotFound,

    /// <summary>Applications holding the number belong to more than one registration. Fixed by hand.</summary>
    Ambiguous,
}

/// <summary>A registration as an ORS ID alignment reads it.</summary>
/// <param name="RegistrationId">ReEx's registration id, shared by the applications; null if none holds one.</param>
/// <param name="Applications">
/// Every year's legacy application, earliest year first, withdrawn and rejected ones included: see
/// <see cref="OrsIdLegacyWriter"/>.
/// </param>
/// <param name="ChangeRequests">
/// Every change request, closed ones included: they are history in Reg-Accred, but their Case Management work items
/// still hold the IDs. Empty with in-year changes off.
/// </param>
/// <param name="Holdings">Every ORS ID the registration holds, for <see cref="OrsIdAlignmentPlanner"/>.</param>
public sealed record OrsIdRegistration(
    string RegistrationNumber,
    string? RegistrationId,
    IReadOnlyList<AccreditationApplicationModel> Applications,
    IReadOnlyList<AccreditationChangeRequest> ChangeRequests,
    OrsIdHoldings Holdings
)
{
    /// <summary>The applications an alignment checks, reports and sends to Case Management.</summary>
    public IEnumerable<AccreditationApplicationModel> LiveApplications =>
        Applications.Where(a => a.ApplicationStatus.IsLive());

    /// <summary>
    /// The application an alignment migrates and syncs the domain model from: the latest live one holding the
    /// registration id, because the migration reaches the registration's other applications only by that id.
    /// </summary>
    public AccreditationApplicationModel ApplicationToSync =>
        Applications
            .OrderBy(a => !string.IsNullOrWhiteSpace(a.RegistrationId))
            .ThenBy(a => a.ApplicationStatus.IsLive())
            .Last();
}

public sealed record OrsIdRegistrationLookup(OrsIdRegistrationLookupOutcome Outcome, OrsIdRegistration? Registration);

/// <summary>
/// RA-867: reads everything an ORS ID alignment needs about one registration, by its current registration number.
/// </summary>
public sealed class OrsIdRegistrationReader(
    IAccreditationApplicationPersistence applications,
    IChangeRequestPersistence? requests,
    RegistrationVersionStore registrations,
    OverseasSiteVersionStore overseasSites
)
{
    public async Task<OrsIdRegistrationLookup> ReadAsync(
        string registrationNumber,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        var applicationsOfNumber = await applications.GetByRegistrationReferenceAsync(
            registrationNumber,
            session,
            cancellationToken
        );
        if (applicationsOfNumber.Count == 0)
        {
            return new(OrsIdRegistrationLookupOutcome.NotFound, null);
        }

        var registrationIds = applicationsOfNumber
            .Select(a => a.RegistrationId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (registrationIds.Count > 1)
        {
            return new(OrsIdRegistrationLookupOutcome.Ambiguous, null);
        }
        var registrationId = registrationIds.SingleOrDefault();

        var changeRequests = await ChangeRequestsAsync(applicationsOfNumber[0], registrationId, cancellationToken);
        var holdings = new OrsIdHoldings(
            SiteRecords(applicationsOfNumber.Where(a => a.ApplicationStatus.IsLive())),
            Pending(changeRequests),
            await DiscardedAsync(registrationId, session, cancellationToken)
        )
        {
            NotLiveIds = SiteRecords(applicationsOfNumber.Where(a => !a.ApplicationStatus.IsLive()))
                .Where(s => !string.IsNullOrWhiteSpace(s.OrsId))
                .Select(s => s.OrsId!)
                .Distinct(StringComparer.Ordinal)
                .ToList(),
        };
        return new(
            OrsIdRegistrationLookupOutcome.Found,
            new OrsIdRegistration(registrationNumber, registrationId, applicationsOfNumber, changeRequests, holdings)
        );
    }

    private static List<OrsSiteRecord> SiteRecords(IEnumerable<AccreditationApplicationModel> applicationsOfNumber) =>
        applicationsOfNumber
            .SelectMany(a =>
                (a.OverseasSites?.Sites ?? []).Select(s =>
                    new OrsSiteRecord(a.Id.ToString()!, a.Year, s.SiteId, s.OrsId, s.SiteName, s.Country)
                )
            )
            .ToList();

    // With in-year changes off there is no change request persistence, and so no change request.
    private async Task<List<AccreditationChangeRequest>> ChangeRequestsAsync(
        AccreditationApplicationModel anyApplication,
        string? registrationId,
        CancellationToken cancellationToken
    )
    {
        if (requests is null || registrationId is null)
        {
            return [];
        }
        return await requests.ListForRegistrationAsync(
            anyApplication.OrganisationId,
            registrationId,
            anyApplication.MaterialType,
            cancellationToken
        );
    }

    // A new ORS's ID sits on its change request until the grant: it holds the ID but is in no application yet. Only
    // an item still in flight holds it.
    private static List<PendingOrs> Pending(IEnumerable<AccreditationChangeRequest> changeRequests) =>
        changeRequests
            .SelectMany(r =>
                r.Sites.Where(s => s.IsNewSite && s.Status.IsActive() && !string.IsNullOrWhiteSpace(s.OrsId))
                    .Select(s =>
                        new PendingOrs(s.CaseManagementReference ?? r.SubmissionReference ?? s.ItemId.ToString(), s.OrsId!)
                    )
            )
            .ToList();

    private async Task<List<DiscardedOrs>> DiscardedAsync(
        string? registrationId,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        if (registrationId is null)
        {
            return [];
        }
        var registration = await registrations.FindCurrentByReExRegistrationIdAsync(registrationId, cancellationToken);
        if (registration is null)
        {
            return [];
        }
        var discarded = await overseasSites.FindDiscardedByRegistrationAsync(registration.EntityId, session, cancellationToken);
        return discarded
            .Where(ors => !string.IsNullOrWhiteSpace(ors.OrsId))
            .Select(ors => new DiscardedOrs(ors.EntityId.ToString(), ors.OrsId!))
            .ToList();
    }
}
