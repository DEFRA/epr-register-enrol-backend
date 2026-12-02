using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Registrations;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-659: a new ORS gets its ORS id when it is submitted, from the registration-wide series the operator's own add
/// uses (<see cref="OrsIdGenerator"/>: 3 digits, max + 1, the 999 cap). The scope is every ORS id the registration has
/// ever had: its domain-model ORSs whatever their status, its accreditation applications' sites, and the ids its
/// change requests have already given out (a refused new ORS is never added anywhere else, and its id stays used up).
/// An id once given to an item stays the item's, so a resubmit after Case Management failed sends the same one.
/// </summary>
internal static class NewOverseasSiteOrsIds
{
    /// <summary>Where a registration's ORS ids are read from.</summary>
    internal sealed record Scope(
        string OrganisationId,
        string? RegistrationId,
        AccreditationApplicationModel? Accreditation,
        IAccreditationApplicationPersistence Applications,
        IChangeRequestPersistence Requests,
        RegistrationVersionStore Registrations,
        OverseasSiteVersionStore OverseasSites
    );

    /// <summary>
    /// Numbers each of the draft's new ORSs that has no ORS id yet, in the draft's order. A 422 when the registration
    /// has too few ids left for them all, with nothing numbered. Reads nothing when there is nothing to number.
    /// </summary>
    public static async Task<IResult?> AllocateAsync(
        AccreditationChangeRequest draft,
        Scope scope,
        CancellationToken cancellationToken
    )
    {
        var unnumbered = draft.Sites.Where(s => s.IsNewSite && string.IsNullOrWhiteSpace(s.OrsId)).ToList();
        if (unnumbered.Count == 0)
            return null;

        var used = (await UsedAsync(draft, scope, cancellationToken)).ToList();
        if (!OrsIdGenerator.HasRoomFor(used, unnumbered.Count))
            return SiteIdAllocation.CapacityReached("overseas sites");
        foreach (var item in unnumbered)
        {
            item.OrsId = OrsIdGenerator.GenerateNext(used).OrsId;
            used.Add(item.OrsId);
        }
        return null;
    }

    private static async Task<IEnumerable<string?>> UsedAsync(
        AccreditationChangeRequest draft,
        Scope scope,
        CancellationToken cancellationToken
    )
    {
        IEnumerable<string?> used = draft.Sites.Select(s => s.OrsId);
        if (scope.Accreditation is { } accreditation)
            used = used.Concat((accreditation.OverseasSites?.Sites ?? []).Select(s => s.OrsId));
        if (scope.RegistrationId is not { } registrationId)
            return used;

        var requests = await scope.Requests.ListForRegistrationAsync(
            scope.OrganisationId,
            registrationId,
            draft.MaterialType,
            cancellationToken
        );
        used = used
            .Concat(requests.SelectMany(r => r.Sites).Select(s => s.OrsId))
            .Concat(await scope.Applications.GetOrsIdsByRegistrationAsync(registrationId));

        var registration = await scope.Registrations.FindCurrentByReExRegistrationIdAsync(
            registrationId,
            cancellationToken
        );
        if (registration is not null)
            used = used.Concat(
                await scope.OverseasSites.FindOrsIdsByRegistrationAsync(registration.EntityId, cancellationToken)
            );
        return used;
    }
}
