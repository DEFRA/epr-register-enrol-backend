namespace EprRegisterEnrolBackend.OrsIdAlignment;

/// <summary>
/// RA-867: what Case Management is asked to correct (<c>PUT /work-items/ors-ids</c>): for each of its work items
/// holding a corrected ORS, each site's ID before and after, as Case Management holds the site.
/// </summary>
/// <param name="Source">Where the correction came from, for Case Management's audit entry.</param>
/// <param name="RequestId">The alignment's request id. Case Management records it in its audit entry.</param>
/// <param name="ReversalOf">
/// Set on a put-back to the <paramref name="RequestId"/> it undoes. Case Management then refuses to apply that
/// request to any work item the put-back has seen, so a slow original cannot land after its own put-back.
/// </param>
public sealed record CaseManagementOrsIdCorrection(
    string Reason,
    string Source,
    IReadOnlyList<CaseManagementOrsIdWorkItem> WorkItems,
    string? RequestId = null,
    string? ReversalOf = null
)
{
    /// <summary>The same correction undone, to put Case Management back when Reg-Accred could not save its own.</summary>
    public CaseManagementOrsIdCorrection Reversed(IReadOnlyCollection<Guid> workItemIds) =>
        this with
        {
            RequestId = Guid.NewGuid().ToString(),
            ReversalOf = RequestId,
            WorkItems =
            [
                .. WorkItems
                    .Where(w => workItemIds.Contains(w.WorkItemId))
                    .Select(w => w with { Sites = [.. w.Sites.Select(s => s with { FromOrsId = s.ToOrsId, ToOrsId = s.FromOrsId })] }),
            ],
        };
}

public sealed record CaseManagementOrsIdWorkItem(Guid WorkItemId, IReadOnlyList<CaseManagementOrsIdSite> Sites);

/// <param name="SiteId">The site's id as Case Management holds it, as a string.</param>
public sealed record CaseManagementOrsIdSite(string SiteId, string FromOrsId, string ToOrsId);

/// <summary>Case Management's answer.</summary>
/// <param name="Applied">True when every work item was corrected or already correct.</param>
/// <param name="UpdatedWorkItemIds">The work items Case Management changed, even when it refused others.</param>
/// <param name="Detail">Why it was not applied, for the log.</param>
public sealed record CaseManagementOrsIdResult(bool Applied, IReadOnlyList<Guid> UpdatedWorkItemIds, string? Detail)
{
    public static CaseManagementOrsIdResult NotApplied(string detail) => new(false, [], detail);
}
