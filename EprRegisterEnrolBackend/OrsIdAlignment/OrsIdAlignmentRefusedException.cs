namespace EprRegisterEnrolBackend.OrsIdAlignment;

/// <summary>
/// RA-867: thrown inside the alignment's transaction to roll everything back and answer with
/// <see cref="Problem"/>, for a refusal only found while writing: a concurrent change to a record the
/// alignment read, or Case Management refusing its part.
/// </summary>
public sealed class OrsIdAlignmentRefusedException(int statusCode, OrsIdProblem problem)
    : Exception(problem.Detail)
{
    public int StatusCode { get; } = statusCode;

    public OrsIdProblem Problem { get; } = problem;

    /// <summary>A record changed between the alignment's read and its write. A resend reads it afresh.</summary>
    public static OrsIdAlignmentRefusedException ConcurrentChange(string detail) =>
        new(
            StatusCodes.Status409Conflict,
            new OrsIdProblem(OrsIdProblemKind.Conflict, "concurrent_change", detail, [])
        );
}
