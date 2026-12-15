namespace EprRegisterEnrolBackend.OrsIdAlignment;

/// <summary>
/// RA-867: one year's record of an overseas reprocessing site (ORS) on a registration: a site on
/// that year's live legacy application. The same ORS appears once per year, under the same ORS ID.
/// </summary>
/// <param name="ApplicationId">The legacy application's id.</param>
/// <param name="Year">The application's year.</param>
/// <param name="SiteId">The site's number on that application.</param>
/// <param name="OrsId">The ORS ID it holds, exactly as stored, or null when it has none.</param>
public sealed record OrsSiteRecord(
    string ApplicationId,
    int Year,
    int SiteId,
    string? OrsId,
    string? SiteName,
    string? Country
);

/// <summary>A new ORS on an open in-year change request: it holds an ID but cannot be changed here.</summary>
public sealed record PendingOrs(string ChangeRequestReference, string OrsId);

/// <summary>A discarded ORS in the domain model that still holds an ID, which can be released for reuse.</summary>
public sealed record DiscardedOrs(string EntityId, string OrsId);

/// <summary>Every ORS ID a registration holds, as the checker needs them.</summary>
/// <param name="Sites">The sites of the live applications: not withdrawn or rejected.</param>
public sealed record OrsIdHoldings(
    IReadOnlyList<OrsSiteRecord> Sites,
    IReadOnlyList<PendingOrs> Pending,
    IReadOnlyList<DiscardedOrs> Discarded
)
{
    /// <summary>
    /// The IDs on withdrawn and rejected applications. They are not checked or reported, but each still belongs to an
    /// ORS in the domain model, so no other ORS can take one.
    /// </summary>
    public IReadOnlyList<string> NotLiveIds { get; init; } = [];
}

/// <summary>One requested change: the ORS holding <paramref name="From"/> gets <paramref name="To"/>, or a new ID when it is blank.</summary>
public sealed record OrsIdPair(string? From, string? To);

/// <summary>What kind of problem a <see cref="OrsIdProblem"/> is, which decides the response status.</summary>
public enum OrsIdProblemKind
{
    /// <summary>The request is malformed (400).</summary>
    Invalid,

    /// <summary>The result would clash, or the data has moved on (409).</summary>
    Conflict,

    /// <summary>The request cannot be applied as it stands (422).</summary>
    Unprocessable,
}

/// <summary>An error that stops the request, or a warning about an ORS the request does not touch.</summary>
/// <param name="OrsIds">The ORS IDs, or IYC-ORS change request references, the problem is about.</param>
public sealed record OrsIdProblem(OrsIdProblemKind Kind, string Code, string Detail, IReadOnlyList<string> OrsIds);

public enum OrsIdChangeOutcome
{
    Unchanged,
    Corrected,
    Generated,
}

/// <summary>What happens to the ORS named by one pair.</summary>
/// <param name="Years">The years whose records of this ORS hold the ID, earliest first.</param>
public sealed record OrsIdPairResult(
    string From,
    string To,
    OrsIdChangeOutcome Outcome,
    string? SiteName,
    string? Country,
    IReadOnlyList<int> Years
);

/// <summary>One year's record of an ORS whose ID changes.</summary>
public sealed record OrsSiteRecordChange(OrsSiteRecord Site, string NewOrsId);

/// <summary>The change to make, when the request is acceptable.</summary>
/// <param name="Pairs">One result per pair, in request order.</param>
/// <param name="SiteChanges">Every record whose ID changes.</param>
/// <param name="Released">Discarded ORSs whose ID is taken by this change and must be cleared.</param>
/// <param name="Warnings">Problems on ORSs the request does not touch. They do not stop it.</param>
public sealed record OrsIdAlignmentPlan(
    IReadOnlyList<OrsIdPairResult> Pairs,
    IReadOnlyList<OrsSiteRecordChange> SiteChanges,
    IReadOnlyList<DiscardedOrs> Released,
    IReadOnlyList<OrsIdProblem> Warnings
)
{
    /// <summary>False when every pair leaves its ORS as it is.</summary>
    public bool Changed => SiteChanges.Count > 0;
}

/// <summary>The checker's answer: a plan, or every error found.</summary>
public sealed record OrsIdAlignmentResult(OrsIdAlignmentPlan? Plan, IReadOnlyList<OrsIdProblem> Errors)
{
    public bool IsValid => Errors.Count == 0;
}
