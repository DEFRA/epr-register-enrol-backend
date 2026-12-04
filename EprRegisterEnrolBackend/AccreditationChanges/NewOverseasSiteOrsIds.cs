using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;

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
    /// <summary>
    /// Numbers each of the draft's new ORSs that has no ORS id yet, in the draft's order. A 422 when the registration
    /// has too few ids left for them all, with nothing numbered. Reads nothing when there is nothing to number.
    /// The registration's ids are read when it has one (<paramref name="registrationId"/>); the accreditation the
    /// draft holds items for, if any, adds its own sites' ids.
    /// </summary>
    public static async Task<IResult?> AllocateAsync(
        AccreditationChangeRequest draft,
        string? registrationId,
        AccreditationApplicationModel? accreditation,
        RegistrationOrsIds registrationOrsIds,
        CancellationToken cancellationToken
    )
    {
        var unnumbered = draft.Sites.Where(s => s.IsNewSite && string.IsNullOrWhiteSpace(s.OrsId)).ToList();
        if (unnumbered.Count == 0)
            return null;

        var used = (
            await UsedAsync(draft, registrationId, accreditation, registrationOrsIds, cancellationToken)
        ).ToList();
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
        string? registrationId,
        AccreditationApplicationModel? accreditation,
        RegistrationOrsIds registrationOrsIds,
        CancellationToken cancellationToken
    )
    {
        IEnumerable<string?> used = draft.Sites.Select(s => s.OrsId).Concat(draft.RetiredOrsIds);
        if (accreditation is not null)
            used = used.Concat((accreditation.OverseasSites?.Sites ?? []).Select(s => s.OrsId));
        if (registrationId is null)
            return used;

        // The draft is read by its organisation, so its organisation is the one the caller asked for.
        return used.Concat(
            await registrationOrsIds.TakenAsync(
                draft.OrganisationId,
                registrationId,
                draft.MaterialType,
                null,
                cancellationToken
            )
        );
    }
}
