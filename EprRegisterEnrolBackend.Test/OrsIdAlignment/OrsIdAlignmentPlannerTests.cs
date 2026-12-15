using EprRegisterEnrolBackend.OrsIdAlignment;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.OrsIdAlignment;

// RA-867: the rules of an ORS ID alignment request, with no I/O. A pair names an ORS by the ID it
// holds now ("from") and applies to every year's record of it.
public class OrsIdAlignmentPlannerTests
{
    private static OrsSiteRecord Site(int year, string? orsId, int siteId = 1, string application = "") =>
        new(application == "" ? $"app-{year}" : application, year, siteId, orsId, $"Site {orsId}", "France");

    private static OrsIdHoldings Holdings(params OrsSiteRecord[] sites) => new(sites, [], []);

    private static OrsIdPair Pair(string? from, string? to) => new(from, to);

    private static OrsIdAlignmentResult Plan(OrsIdHoldings holdings, params OrsIdPair[] pairs) =>
        OrsIdAlignmentPlanner.Plan(holdings, pairs);

    private static Dictionary<(int Year, string? Old), string> NewIdsByYear(OrsIdAlignmentResult result) =>
        result.Plan!.SiteChanges.ToDictionary(c => (c.Site.Year, c.Site.OrsId), c => c.NewOrsId);

    // ---------------- what changes ----------------

    [Fact]
    public void Plan_RenumbersEveryYearsRecordOfTheOrs_WhenToIsGiven()
    {
        var result = Plan(Holdings(Site(2026, "007"), Site(2027, "007"), Site(2027, "002", siteId: 2)), Pair("007", "003"));

        result.IsValid.Should().BeTrue();
        NewIdsByYear(result).Should().BeEquivalentTo(new Dictionary<(int, string?), string>
        {
            [(2026, "007")] = "003",
            [(2027, "007")] = "003",
        });
        result.Plan!.Pairs.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new OrsIdPairResult("007", "003", OrsIdChangeOutcome.Corrected, "Site 007", "France", [2026, 2027]));
        result.Plan.Changed.Should().BeTrue();
    }

    [Fact]
    public void Plan_SwapsTwoOrsIds_InOneRequest()
    {
        var result = Plan(Holdings(Site(2027, "001"), Site(2027, "002", siteId: 2)), Pair("001", "002"), Pair("002", "001"));

        result.IsValid.Should().BeTrue();
        result.Plan!.SiteChanges.Select(c => (c.Site.OrsId, c.NewOrsId)).Should().BeEquivalentTo(
            [("001", "002"), ("002", "001")]);
    }

    [Fact]
    public void Plan_LeavesTheOrsAsItIs_WhenToEqualsFrom()
    {
        var result = Plan(Holdings(Site(2027, "004")), Pair("004", "004"));

        result.IsValid.Should().BeTrue();
        result.Plan!.Pairs.Single().Outcome.Should().Be(OrsIdChangeOutcome.Unchanged);
        result.Plan.SiteChanges.Should().BeEmpty();
        result.Plan.Changed.Should().BeFalse();
    }

    [Fact]
    public void Plan_CanCorrectAMalformedId()
    {
        var result = Plan(Holdings(Site(2027, "12")), Pair("12", "012"));

        result.IsValid.Should().BeTrue();
        result.Plan!.SiteChanges.Single().NewOrsId.Should().Be("012");
    }

    // ---------------- blank "to": a new ID ----------------

    [Fact]
    public void Plan_GeneratesOneAboveTheHighestHeldAfterTheChange_WhenToIsBlank()
    {
        // 009 moves away to a generated ID, so it no longer counts; the explicit 006 does.
        var result = Plan(Holdings(Site(2027, "001"), Site(2027, "009", siteId: 2), Site(2027, "004", siteId: 3)), Pair("009", null), Pair("004", "006"));

        result.IsValid.Should().BeTrue();
        result.Plan!.Pairs[0].Should().BeEquivalentTo(new { From = "009", To = "007", Outcome = OrsIdChangeOutcome.Generated });
    }

    [Fact]
    public void Plan_RegeneratesTheId_EvenWhenTheCurrentOneIsValid()
    {
        var result = Plan(Holdings(Site(2027, "002"), Site(2027, "005", siteId: 2)), Pair("002", ""));

        result.Plan!.Pairs.Single().To.Should().Be("006");
    }

    [Fact]
    public void Plan_GivesOutNewIdsInPairOrder()
    {
        var result = Plan(Holdings(Site(2027, "001"), Site(2027, "002", siteId: 2), Site(2027, "003", siteId: 3)), Pair("002", null), Pair("001", null));

        result.Plan!.Pairs.Select(p => (p.From, p.To)).Should().Equal(("002", "004"), ("001", "005"));
    }

    [Fact]
    public void Plan_CountsPendingChangeRequestIds_ButNotDiscardedOnes_WhenGenerating()
    {
        var holdings = new OrsIdHoldings(
            [Site(2027, "001")],
            [new PendingOrs("IYC-ORS-2027-0001", "008")],
            [new DiscardedOrs("discarded-1", "020")]);

        var result = Plan(holdings, Pair("001", null));

        result.Plan!.Pairs.Single().To.Should().Be("009");
    }

    [Fact]
    public void Plan_RejectsAGeneratedIdAbove999()
    {
        var result = Plan(Holdings(Site(2027, "001"), Site(2027, "999", siteId: 2)), Pair("001", null));

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Kind = OrsIdProblemKind.Unprocessable, Code = "ors_id_capacity_exceeded" });
    }

    // ---------------- withdrawn and rejected applications ----------------

    [Fact]
    public void Plan_RejectsAFromHeldOnlyByWithdrawnOrRejectedApplications()
    {
        var result = Plan(Holdings(Site(2027, "001")) with { NotLiveIds = ["007"] }, Pair("007", "012"));

        result.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Kind = OrsIdProblemKind.Conflict, Code = "stale_ors_id", OrsIds = new[] { "007" } });
    }

    [Fact]
    public void Plan_RejectsAToHeldOnlyByWithdrawnOrRejectedApplications()
    {
        var result = Plan(Holdings(Site(2027, "007")) with { NotLiveIds = ["007", "012"] }, Pair("007", "012"));

        result.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Kind = OrsIdProblemKind.Conflict, Code = "ors_id_taken", OrsIds = new[] { "012" } });
    }

    [Fact]
    public void Plan_GeneratesAboveTheIdsOfWithdrawnAndRejectedApplications()
    {
        var result = Plan(Holdings(Site(2027, "001")) with { NotLiveIds = ["001", "008"] }, Pair("001", null));

        result.Plan!.Pairs.Single().To.Should().Be("009");
    }

    [Fact]
    public void Plan_DoesNotWarnAboutWithdrawnAndRejectedApplications()
    {
        var result = Plan(Holdings(Site(2027, "001")) with { NotLiveIds = ["ORS-9"] }, Pair("001", "002"));

        result.Plan!.Warnings.Should().BeEmpty();
    }

    // ---------------- discarded ORSs ----------------

    [Fact]
    public void Plan_ReleasesADiscardedOrsId_WhenAToNeedsIt()
    {
        var discarded = new DiscardedOrs("discarded-1", "009");
        var result = Plan(new OrsIdHoldings([Site(2027, "002")], [], [discarded]), Pair("002", "009"));

        result.IsValid.Should().BeTrue();
        result.Plan!.Released.Should().Equal(discarded);
    }

    [Fact]
    public void Plan_ReleasesADiscardedOrsId_WhenAGeneratedIdLandsOnIt()
    {
        var discarded = new DiscardedOrs("discarded-1", "003");
        var result = Plan(new OrsIdHoldings([Site(2027, "001"), Site(2027, "002", siteId: 2)], [], [discarded]), Pair("001", null));

        result.Plan!.Pairs.Single().To.Should().Be("003");
        result.Plan.Released.Should().Equal(discarded);
    }

    // RA-867 review: the migration marks Discarded an ORS held only by applications that neither accredit nor are in
    // flight, while legacy still holds it. Moving it is a renumber, not a release.
    [Fact]
    public void Plan_DoesNotReleaseADiscardedOrsThatIsItselfBeingMoved()
    {
        var holdings = new OrsIdHoldings(
            [Site(2025, "009"), Site(2027, "010", siteId: 2)],
            [],
            [new DiscardedOrs("discarded-1", "009")]
        );

        var result = Plan(holdings, Pair("009", "010"), Pair("010", "009"));

        result.IsValid.Should().BeTrue();
        result.Plan!.Released.Should().BeEmpty();
    }

    // ---------------- refusals ----------------

    [Theory]
    [InlineData("000")]
    [InlineData("12")]
    [InlineData("abc")]
    [InlineData("1000")]
    public void Plan_RejectsAToThatIsNotAValidId(string to)
    {
        var result = Plan(Holdings(Site(2027, "001")), Pair("001", to));

        result.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Kind = OrsIdProblemKind.Invalid, Code = "invalid_ors_id", OrsIds = new[] { to } });
    }

    [Fact]
    public void Plan_RejectsAPairWithNoFrom()
    {
        var result = Plan(Holdings(Site(2027, "001")), Pair(" ", "002"));

        result.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Kind = OrsIdProblemKind.Invalid, Code = "from_required" });
    }

    [Fact]
    public void Plan_RejectsTheSameFromListedTwice()
    {
        var result = Plan(Holdings(Site(2027, "001")), Pair("001", "002"), Pair("001", "003"));

        result.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Kind = OrsIdProblemKind.Unprocessable, Code = "duplicate_from", OrsIds = new[] { "001" } });
    }

    [Fact]
    public void Plan_RejectsAFromNoOrsHoldsAnyMore()
    {
        var result = Plan(Holdings(Site(2027, "003")), Pair("007", "004"));

        result.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Kind = OrsIdProblemKind.Conflict, Code = "stale_ors_id", OrsIds = new[] { "007" } });
    }

    [Fact]
    public void Plan_RejectsAFromHeldByTwoSitesInOneYear()
    {
        var result = Plan(Holdings(Site(2027, "007"), Site(2027, "007", siteId: 2)), Pair("007", "004"));

        result.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Kind = OrsIdProblemKind.Conflict, Code = "ambiguous_ors_id", OrsIds = new[] { "007" } });
    }

    [Fact]
    public void Plan_RejectsAToHeldByAnOrsNotInTheRequest()
    {
        // 004 is held in 2026 only: IDs are registration-wide, so it is still taken.
        var result = Plan(Holdings(Site(2027, "002"), Site(2026, "004", siteId: 2)), Pair("002", "004"));

        result.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Kind = OrsIdProblemKind.Conflict, Code = "ors_id_taken", OrsIds = new[] { "004" } });
    }

    [Fact]
    public void Plan_RejectsAToHeldByANewOrsOnAnOpenChangeRequest()
    {
        var holdings = new OrsIdHoldings([Site(2027, "002")], [new PendingOrs("IYC-ORS-2027-0042", "012")], []);

        var result = Plan(holdings, Pair("002", "012"));

        result.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Kind = OrsIdProblemKind.Conflict, Code = "ors_id_taken", OrsIds = new[] { "012", "IYC-ORS-2027-0042" } });
    }

    [Fact]
    public void Plan_RejectsTwoPairsEndingOnTheSameId()
    {
        var result = Plan(Holdings(Site(2027, "001"), Site(2027, "002", siteId: 2)), Pair("001", "005"), Pair("002", "005"));

        result.Errors.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Kind = OrsIdProblemKind.Conflict, Code = "duplicate_ors_id", OrsIds = new[] { "005", "001", "002" } });
    }

    [Fact]
    public void Plan_RejectsAToClashingWithAnOrsThatKeepsItsId()
    {
        var result = Plan(Holdings(Site(2027, "001"), Site(2027, "002", siteId: 2)), Pair("001", "002"), Pair("002", "002"));

        result.Errors.Should().ContainSingle().Which.Code.Should().Be("duplicate_ors_id");
    }

    [Fact]
    public void Plan_ReportsEveryProblem_NotJustTheFirst()
    {
        var result = Plan(Holdings(Site(2027, "001"), Site(2027, "002", siteId: 2)), Pair("001", "000"), Pair("009", "003"), Pair("002", "002"), Pair("002", "004"));

        result.Errors.Select(e => e.Code).Should().BeEquivalentTo(["invalid_ors_id", "stale_ors_id", "duplicate_from"]);
        result.Plan.Should().BeNull();
    }

    // ---------------- warnings: problems the request does not touch ----------------

    [Fact]
    public void Plan_WarnsAboutOrsNotInTheRequest_WithoutStoppingIt()
    {
        var result = Plan(
            Holdings(Site(2027, "001"), Site(2027, null, siteId: 2), Site(2027, "ORS-9", siteId: 3), Site(2027, "005", siteId: 4), Site(2027, "005", siteId: 5)),
            Pair("001", "002"));

        result.IsValid.Should().BeTrue();
        result.Plan!.Warnings.Select(w => (w.Code, w.OrsIds.FirstOrDefault())).Should().BeEquivalentTo(
            [("ors_id_missing", (string?)null), ("ors_id_malformed", "ORS-9"), ("ambiguous_ors_id", "005")]);
        result.Plan.SiteChanges.Should().ContainSingle();
    }

    [Fact]
    public void Plan_DoesNotWarnAboutAnOrsTheRequestCorrects()
    {
        var result = Plan(Holdings(Site(2027, "12")), Pair("12", "012"));

        result.Plan!.Warnings.Should().BeEmpty();
    }
}
