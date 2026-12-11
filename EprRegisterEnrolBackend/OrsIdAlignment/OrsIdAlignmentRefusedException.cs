using EprRegisterEnrolBackend.DomainModel.DualWrite;

namespace EprRegisterEnrolBackend.OrsIdAlignment;

/// <summary>
/// RA-867: thrown inside the alignment's transaction to roll everything back and answer with every problem found,
/// for a refusal found only while writing: a concurrent change to a record the alignment read, or Case Management
/// refusing its part. The unit of work answers with <see cref="DualWriteAbortedException.Result"/>.
/// </summary>
public sealed class OrsIdAlignmentRefusedException(int statusCode, IReadOnlyList<OrsIdProblem> problems)
    : DualWriteAbortedException(OrsIdAlignmentProblems.Response(statusCode, problems), problems[0].Detail)
{
    public OrsIdAlignmentRefusedException(int statusCode, OrsIdProblem problem)
        : this(statusCode, [problem]) { }

    public int StatusCode { get; } = statusCode;

    public IReadOnlyList<OrsIdProblem> Problems { get; } = problems;

    /// <summary>The first problem: the one a single-problem refusal is about.</summary>
    public OrsIdProblem Problem => Problems[0];

    /// <summary>A record changed between the alignment's read and its write. A resend reads it afresh.</summary>
    public static OrsIdAlignmentRefusedException ConcurrentChange(string detail) =>
        new(
            StatusCodes.Status409Conflict,
            new OrsIdProblem(OrsIdProblemKind.Conflict, "concurrent_change", detail, [])
        );
}

/// <summary>RA-867: the alignment's error responses: every problem in one <c>errors</c> array.</summary>
public static class OrsIdAlignmentProblems
{
    public const string Title = "The ORS IDs could not be corrected";

    /// <summary>
    /// The status for a set of checker errors: the most fundamental kind present, so 400 if any is malformed, then
    /// 409 if any clashes, then 422.
    /// </summary>
    public static int StatusFor(IEnumerable<OrsIdProblem> errors)
    {
        var kinds = errors.Select(e => e.Kind).ToHashSet();
        if (kinds.Contains(OrsIdProblemKind.Invalid))
        {
            return StatusCodes.Status400BadRequest;
        }
        return kinds.Contains(OrsIdProblemKind.Conflict)
            ? StatusCodes.Status409Conflict
            : StatusCodes.Status422UnprocessableEntity;
    }

    public static IResult Response(int statusCode, IReadOnlyList<OrsIdProblem> problems) =>
        Results.Problem(
            title: Title,
            statusCode: statusCode,
            extensions: new Dictionary<string, object?> { ["errors"] = problems.Select(Item).ToList() }
        );

    /// <summary>One problem as the response shows it.</summary>
    public static object Item(OrsIdProblem problem) =>
        new
        {
            code = problem.Code,
            detail = problem.Detail,
            orsIds = problem.OrsIds,
        };
}
