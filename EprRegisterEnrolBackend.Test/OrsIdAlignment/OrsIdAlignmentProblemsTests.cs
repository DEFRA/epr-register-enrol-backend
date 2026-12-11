using EprRegisterEnrolBackend.OrsIdAlignment;
using FluentAssertions;
using Microsoft.AspNetCore.Http;

namespace EprRegisterEnrolBackend.Test.OrsIdAlignment;

// RA-867: one response lists every problem, and its status is the most fundamental kind present.
public class OrsIdAlignmentProblemsTests
{
    private static OrsIdProblem Problem(OrsIdProblemKind kind) => new(kind, "code", "detail", []);

    [Theory]
    [InlineData(new[] { OrsIdProblemKind.Unprocessable, OrsIdProblemKind.Conflict, OrsIdProblemKind.Invalid }, StatusCodes.Status400BadRequest)]
    [InlineData(new[] { OrsIdProblemKind.Unprocessable, OrsIdProblemKind.Conflict }, StatusCodes.Status409Conflict)]
    [InlineData(new[] { OrsIdProblemKind.Unprocessable }, StatusCodes.Status422UnprocessableEntity)]
    public void StatusFor_IsTheMostFundamentalKindPresent(OrsIdProblemKind[] kinds, int expected) =>
        OrsIdAlignmentProblems.StatusFor(kinds.Select(Problem)).Should().Be(expected);

    [Fact]
    public void ARefusal_AnswersWithEveryProblem()
    {
        var refusal = new OrsIdAlignmentRefusedException(
            StatusCodes.Status409Conflict,
            [new(OrsIdProblemKind.Conflict, "stale_ors_id", "gone", ["007"]), new(OrsIdProblemKind.Conflict, "ors_id_taken", "held", ["004"])]
        );

        var problem = refusal.Result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        problem.ProblemDetails.Extensions["errors"].Should().BeEquivalentTo(
            new[]
            {
                new { code = "stale_ors_id", detail = "gone", orsIds = new[] { "007" } },
                new { code = "ors_id_taken", detail = "held", orsIds = new[] { "004" } },
            }
        );
    }
}
