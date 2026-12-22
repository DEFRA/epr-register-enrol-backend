namespace EprRegisterEnrolBackend.DomainModel;

/// <summary>
/// The 409 answer for a write that breaks a <see cref="DomainRule"/>, built in one place so every write path that
/// refuses by rule gives the caller the same title and <c>rule</c> extension.
/// </summary>
public static class DomainRuleProblem
{
    public const string Title = "The change breaks a rule of the domain model.";

    /// <param name="rule">The rule broken, returned as the <c>rule</c> extension.</param>
    /// <param name="detail">Optional wording for the caller; it must not name ids.</param>
    public static IResult Create(DomainRule rule, string? detail = null) =>
        Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: Title,
            detail: detail,
            extensions: new Dictionary<string, object?> { ["rule"] = rule.ToString() }
        );
}
