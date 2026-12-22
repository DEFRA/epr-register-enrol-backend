using System.Globalization;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;

namespace EprRegisterEnrolBackend.DomainModel.Migration;

/// <summary>
/// RA-872: the Case Management work items holding an interim site the migration renumbered, and the id each holds it
/// under. Case Management was sent the site from a legacy application, so for each holding application: its ORS with
/// the renumbering's ORS ID, the interim sites on it still numbered as before (the list, or the older single site), and
/// then the work items that got them - the application's own, and each of its change request site items for that ORS
/// (an in-year item carries the interim sites of the accreditation's ORS). An interim site id is only unique within
/// its application, so each work item is paired with its own application's ids.
/// </summary>
public static class InterimSiteRenumberingWorkItems
{
    public static List<CaseManagementInterimSiteWorkItem> For(
        InterimSiteRenumbering renumbering,
        IReadOnlyList<AccreditationApplicationModel> holders,
        IReadOnlyList<AccreditationChangeRequest> changeRequests
    )
    {
        var byWorkItem = new Dictionary<Guid, Dictionary<string, CaseManagementInterimSite>>();
        foreach (var application in holders)
        {
            var applicationId = application.Id?.ToString();
            foreach (var ors in (application.OverseasSites?.Sites ?? []).Where(s => s.OrsId == renumbering.OrsId))
            {
                var sites = InterimSiteSync
                    .All(ors)
                    .Where(i => string.Equals(i.SiteNumber, renumbering.OldSiteNumber, StringComparison.OrdinalIgnoreCase))
                    .Select(i => new CaseManagementInterimSite(
                        i.SiteId.ToString(CultureInfo.InvariantCulture),
                        renumbering.OldSiteNumber,
                        renumbering.NewSiteNumber
                    ))
                    .ToList();
                if (sites.Count == 0)
                {
                    continue;
                }

                if (application.CaseManagementWorkItemId is { } workItemId)
                {
                    Add(byWorkItem, workItemId, sites);
                }
                foreach (var request in changeRequests)
                {
                    foreach (var item in request.Sites)
                    {
                        if (
                            item.CaseManagementWorkItemId is { } itemWorkItemId
                            && item.SiteId == ors.SiteId
                            && request.AccreditationApplicationIdOf(item) == applicationId
                        )
                        {
                            Add(byWorkItem, itemWorkItemId, sites);
                        }
                    }
                }
            }
        }

        return [.. byWorkItem.Select(w => new CaseManagementInterimSiteWorkItem(w.Key, [.. w.Value.Values]))];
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
