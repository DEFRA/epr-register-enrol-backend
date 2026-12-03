using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Registrations;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-659: a new ORS gets its ORS id when it is submitted, from the registration-wide series the operator's own add
/// uses (<see cref="OrsIdGenerator"/>: 3 digits, max + 1, the 999 cap), over the same scope
/// (<see cref="RegistrationOrsIds"/>): every ORS id the registration has ever had, a refused new ORS's included (it is
/// never added anywhere else, and its id stays used up).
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

        var taken = new RegistrationOrsIds(
            scope.Applications,
            scope.Requests,
            scope.Registrations,
            scope.OverseasSites
        );
        return used.Concat(
            await taken.TakenAsync(scope.OrganisationId, registrationId, draft.MaterialType, null, cancellationToken)
        );
    }
}
