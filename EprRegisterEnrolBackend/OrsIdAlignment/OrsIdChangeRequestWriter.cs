using EprRegisterEnrolBackend.AccreditationChanges;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.OrsIdAlignment;

/// <summary>
/// RA-867: writes an ORS ID alignment's new IDs to the open in-year change requests, so their grants still find the
/// site they change.
///
/// <list type="bullet">
///   <item>Only items still in flight (<see cref="ChangeItemStatusExtensions.IsActive"/>) change. A granted, refused
///   or withdrawn item, and the request's <c>retiredOrsIds</c>, are history.</item>
///   <item>An accredited site's item keeps its <c>SiteId</c>, because its grant finds the legacy site by
///   <c>SiteId</c> and <c>OrsId</c>, and the legacy <c>SiteId</c> does not change.</item>
///   <item>A registration-only item (<see cref="ChangeRequestSite.IsRegisteredUpdate"/>) holds the ORS ID's integer as
///   its <c>SiteId</c> (<see cref="RegisteredSiteMapper.SiteIdOf"/>), as the registration's sites are keyed, so it gets
///   the new ID's integer too.</item>
///   <item>A new ORS's item is pending, never changed here: the checker refuses a clash with it.</item>
/// </list>
///
/// Each changed request is written once, at the version read; a concurrent change refuses the alignment.
/// </summary>
public static class OrsIdChangeRequestWriter
{
    public static async Task WriteAsync(
        IChangeRequestPersistence persistence,
        IReadOnlyList<AccreditationChangeRequest> openRequests,
        IReadOnlyDictionary<string, string> newIdsByOldId,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        foreach (var request in openRequests)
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
        foreach (var item in request.Sites.Where(s => s.Status.IsActive() && !s.IsNewSite))
        {
            if (item.OrsId is not { } oldId || !newIdsByOldId.TryGetValue(oldId, out var newId) || newId == oldId)
            {
                continue;
            }
            if (
                item.IsRegisteredUpdate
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
