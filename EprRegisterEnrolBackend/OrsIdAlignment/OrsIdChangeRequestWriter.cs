using EprRegisterEnrolBackend.AccreditationChanges;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.OrsIdAlignment;

/// <summary>
/// RA-867: writes an ORS ID alignment's new IDs to the in-year change requests, so an open item's grant still finds
/// the site it changes, and every item, closed ones included, follows its ORS as Case Management's copy does.
///
/// <list type="bullet">
///   <item>Every item holding an old ID gets the new one, closed (granted, refused, withdrawn) items included: Case
///   Management corrects their work items too, and a later correction must find them. Decided in the RA-867 design
///   review (James Atherton, 2026-12-11), reversing the ticket's "closed requests are left as history": a closed item
///   that kept the old ID would stop matching its ORS. The request's <c>retiredOrsIds</c> are history and are not
///   changed.</item>
///   <item>An accredited site's item keeps its <c>SiteId</c>, because its grant finds the legacy site by
///   <c>SiteId</c> and <c>OrsId</c>, and the legacy <c>SiteId</c> does not change. A closed item keeps its
///   <c>SiteId</c> whatever it is: its grant has run.</item>
///   <item>An open registration-only item (<see cref="ChangeRequestSite.IsRegisteredUpdate"/>) holds the ORS ID's
///   integer as its <c>SiteId</c> (<see cref="RegisteredSiteMapper.SiteIdOf"/>), as the registration's sites are keyed,
///   so it gets the new ID's integer too.</item>
///   <item>A new ORS's item still in flight is pending, never changed here: the checker refuses a clash with it.</item>
/// </list>
///
/// Each changed request is written once, at the version read; a concurrent change refuses the alignment.
/// </summary>
public static class OrsIdChangeRequestWriter
{
    /// <summary>
    /// Whether an item's ORS ID follows its ORS when the ORS is renumbered: every item but a new ORS still in flight,
    /// which is pending and refused as a clash instead. The Case Management correction sends exactly these items.
    /// </summary>
    public static bool FollowsItsOrs(ChangeRequestSite item) => !(item.IsNewSite && item.Status.IsActive());

    public static async Task WriteAsync(
        IChangeRequestPersistence persistence,
        IReadOnlyList<AccreditationChangeRequest> requests,
        IReadOnlyDictionary<string, string> newIdsByOldId,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        foreach (var request in requests)
        {
            if (!Correct(request, newIdsByOldId))
            {
                continue;
            }
            if (!await persistence.UpdateAsync(request, cancellationToken, session))
            {
                throw OrsIdAlignmentRefusedException.ConcurrentChange(
                    $"Change request {request.SubmissionReference ?? request.RequestId} changed while its ORS IDs were being corrected."
                );
            }
        }
    }

    private static bool Correct(AccreditationChangeRequest request, IReadOnlyDictionary<string, string> newIdsByOldId)
    {
        var changed = false;
        foreach (var item in request.Sites.Where(FollowsItsOrs))
        {
            if (item.OrsId is not { } oldId || !newIdsByOldId.TryGetValue(oldId, out var newId) || newId == oldId)
            {
                continue;
            }
            if (
                item.Status.IsActive()
                && item.IsRegisteredUpdate
                && item.SiteId == RegisteredSiteMapper.SiteIdOf(oldId)
                && RegisteredSiteMapper.SiteIdOf(newId) is { } newSiteId
            )
            {
                item.SiteId = newSiteId;
            }
            item.OrsId = newId;
            changed = true;
        }
        return changed;
    }
}
