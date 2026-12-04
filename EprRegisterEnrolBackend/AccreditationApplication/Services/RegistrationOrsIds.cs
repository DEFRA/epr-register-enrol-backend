using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.Registrations;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationApplication.Services;

/// <summary>
/// RA-659: every ORS id a registration has given out, the one scope both ORS id allocators read: the operator's own
/// add on an accreditation application (<see cref="SiteIdAllocation.OrsIdScopeAsync"/>) and a new registered ORS's
/// submission (<c>NewOverseasSiteOrsIds</c>). That is its accreditation applications' sites, every year's, and, with
/// in-year changes on, the ids its change requests have given out (those of new ORSs since removed from a draft
/// included) and its domain-model ORSs whatever their status.
/// A new ORS's id sits only on its change request until the grant, and only in the model after it, so an allocator
/// reading the applications alone would hand it out again.
/// </summary>
/// <remarks>
/// <paramref name="requests"/> is null when in-year changes are off. No change request then exists, and so no ORS id
/// outside the applications, which is why the model is read only when it is not null.
/// </remarks>
public sealed class RegistrationOrsIds(
    IAccreditationApplicationPersistence applications,
    IChangeRequestPersistence? requests,
    RegistrationVersionStore registrations,
    OverseasSiteVersionStore overseasSites
)
{
    public async Task<List<string?>> TakenAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        List<string?> taken = [.. await applications.GetOrsIdsByRegistrationAsync(registrationId, session)];
        if (requests is null)
            return taken;

        var changeRequests = await requests.ListForRegistrationAsync(
            organisationId,
            registrationId,
            materialType,
            cancellationToken
        );
        taken.AddRange(changeRequests.SelectMany(r => r.Sites).Select(s => s.OrsId));
        taken.AddRange(changeRequests.SelectMany(r => r.RetiredOrsIds));

        var registration = await registrations.FindCurrentByReExRegistrationIdAsync(
            registrationId,
            cancellationToken
        );
        if (registration is not null)
            taken.AddRange(
                await overseasSites.FindOrsIdsByRegistrationAsync(registration.EntityId, cancellationToken)
            );
        return taken;
    }
}
