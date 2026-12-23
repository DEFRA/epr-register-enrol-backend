using System.Globalization;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.DomainModel.Migration;

/// <summary>
/// RA-872: the Case Management work items holding an interim site the migration renumbered, and the id each holds it
/// under. Case Management was sent the site from a legacy application, so for each holding application: its legacy ORS
/// for the renumbering's model ORS (by entity id, never by ORS ID, which several ORSs can lack), the interim sites on it
/// still numbered as before (the list, or the older single site), and
/// then the work items that got them - the application's own, and each of its change request site items for that ORS
/// (an in-year item carries the interim sites of the accreditation's ORS). An interim site id is only unique within
/// its application, so each work item is paired with its own application's ids.
/// </summary>
public static class InterimSiteRenumberingWorkItems
{
    /// <param name="modelOrsSiteIds">
    /// For each holding application, the legacy site ids its model Application maps to the renumbering's ORS. An ORS
    /// without an ORS ID is not stamped with its model ORS, so this is how it is told from another without one.
    /// </param>
    public static List<CaseManagementInterimSiteWorkItem> For(
        InterimSiteRenumbering renumbering,
        IReadOnlyList<AccreditationApplicationModel> holders,
        IReadOnlyDictionary<ObjectId, IReadOnlySet<int>> modelOrsSiteIds,
        IReadOnlyList<AccreditationChangeRequest> changeRequests
    )
    {
        var byWorkItem = new Dictionary<Guid, Dictionary<string, CaseManagementInterimSite>>();
        foreach (var application in holders)
        {
            foreach (var ors in OrsOf(application, renumbering, modelOrsSiteIds))
            {
                var sites = InterimSitesStillNumberedAsBefore(ors, renumbering);
                if (sites.Count == 0)
                {
                    continue;
                }
                foreach (var workItemId in WorkItemsHolding(application, ors, changeRequests))
                {
                    Add(byWorkItem, workItemId, sites);
                }
            }
        }

        return [.. byWorkItem.Select(w => new CaseManagementInterimSiteWorkItem(w.Key, [.. w.Value.Values]))];
    }

    // The application's legacy sites for the renumbering's model ORS: stamped with it, or mapped to it by the model
    // Application. Never matched on ORS ID, which several ORSs can lack (null would match them all).
    private static IEnumerable<OverseasSiteModel> OrsOf(
        AccreditationApplicationModel application,
        InterimSiteRenumbering renumbering,
        IReadOnlyDictionary<ObjectId, IReadOnlySet<int>> modelOrsSiteIds
    )
    {
        var mapped =
            application.Id is { } id && modelOrsSiteIds.TryGetValue(id, out var siteIds) ? siteIds : new HashSet<int>();
        return (application.OverseasSites?.Sites ?? []).Where(s =>
            s.OverseasSiteEntityId == renumbering.OverseasSiteId || mapped.Contains(s.SiteId)
        );
    }

    private static List<CaseManagementInterimSite> InterimSitesStillNumberedAsBefore(
        OverseasSiteModel ors,
        InterimSiteRenumbering renumbering
    ) =>
        InterimSiteSync
            .All(ors)
            .Where(i => string.Equals(i.SiteNumber, renumbering.OldSiteNumber, StringComparison.OrdinalIgnoreCase))
            .Select(i => new CaseManagementInterimSite(
                i.SiteId.ToString(CultureInfo.InvariantCulture),
                renumbering.OldSiteNumber,
                renumbering.NewSiteNumber
            ))
            .ToList();

    // The application's own work item, and each of its change request site items for the ORS that has one. Not filtered
    // on Selected, which is no safe guide to what an item holds (a withdrawn ORS stays on an approved item): Case
    // Management leaves alone, and reports, a site an item does not hold.
    private static IEnumerable<Guid> WorkItemsHolding(
        AccreditationApplicationModel application,
        OverseasSiteModel ors,
        IReadOnlyList<AccreditationChangeRequest> changeRequests
    )
    {
        if (application.CaseManagementWorkItemId is { } own)
        {
            yield return own;
        }

        var applicationId = application.Id?.ToString();
        var items = changeRequests.SelectMany(request =>
            request.Sites.Where(item =>
                item.SiteId == ors.SiteId && request.AccreditationApplicationIdOf(item) == applicationId
            )
        );
        foreach (var item in items)
        {
            if (item.CaseManagementWorkItemId is { } workItemId)
            {
                yield return workItemId;
            }
        }
    }

    private static void Add(
        Dictionary<Guid, Dictionary<string, CaseManagementInterimSite>> byWorkItem,
        Guid workItemId,
        List<CaseManagementInterimSite> sites
    )
    {
        if (!byWorkItem.TryGetValue(workItemId, out var held))
        {
            held = [];
            byWorkItem[workItemId] = held;
        }
        foreach (var site in sites)
        {
            held.TryAdd(site.SiteId, site);
        }
    }
}
