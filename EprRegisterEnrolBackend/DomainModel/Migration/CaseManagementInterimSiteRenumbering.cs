namespace EprRegisterEnrolBackend.DomainModel.Migration;

/// <summary>
/// RA-872: what Case Management is asked to renumber (<c>PUT /work-items/interim-site-numbers</c>): for each of its
/// work items holding an interim site the migration renumbered, the site's id as that work item holds it and its
/// number before and after.
/// </summary>
/// <param name="Reason">Why, shown in Case Management's audit entry.</param>
/// <param name="Source">Where it came from, shown in Case Management's audit entry.</param>
/// <param name="RequestId">The renumbering's own id, recorded in the audit entry so it can be traced back.</param>
public sealed record CaseManagementInterimSiteRenumbering(
    string Reason,
    string Source,
    string RequestId,
    IReadOnlyList<CaseManagementInterimSiteWorkItem> WorkItems
);

public sealed record CaseManagementInterimSiteWorkItem(Guid WorkItemId, IReadOnlyList<CaseManagementInterimSite> Sites);

/// <param name="SiteId">The interim site's id as the work item holds it, as a string.</param>
public sealed record CaseManagementInterimSite(string SiteId, string FromSiteNumber, string ToSiteNumber);

/// <summary>Case Management's answer to a renumbering.</summary>
/// <param name="Reached">False when Case Management could not be asked or failed (not configured, unreachable, or any
/// answer but 200 or 409): nothing is known, so it is asked again later.</param>
/// <param name="Outcomes">Each work item's outcome when Case Management answered 200 or 409.</param>
/// <param name="Detail">Why it was not reached, for the log. Never personal data.</param>
public sealed record CaseManagementInterimSiteRenumberingResult(
    bool Reached,
    IReadOnlyList<CaseManagementInterimSiteOutcome> Outcomes,
    string? Detail
)
{
    public static CaseManagementInterimSiteRenumberingResult NotReached(string detail) => new(false, [], detail);

    /// <summary>Every work item renumbered, already right, or (by Case Management's setting) closed and left alone.</summary>
    public bool Settled => Reached && Outcomes.All(o => o.Outcome is "updated" or "unchanged" or "skipped-closed");
}

public sealed record CaseManagementInterimSiteOutcome(Guid WorkItemId, string Outcome)
{
    /// <summary>
    /// The requested interim sites the work item does not hold, which Case Management left alone. Work items are
    /// snapshots, so this is expected (a site added or removed since, or on an ORS the item never selected): logged,
    /// not a reason to stop the renumbering settling.
    /// </summary>
    public IReadOnlyList<string> NotHeldSiteIds { get; init; } = [];
}
