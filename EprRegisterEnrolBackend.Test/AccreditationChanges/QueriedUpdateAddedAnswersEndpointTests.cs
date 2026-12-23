using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DevSeed;
using FluentAssertions;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-935: the regulator's query on an update of an approved ORS that holds no Basel/OECD codes, recycling operations or
// conditions of export (as one imported from Re/Ex can). In the response, as in the update itself, each is editable
// while the ORS holds none, required until it is added, and kept in the item's answers for the grant. Org 50019's ORS
// 901901 (Hamburg, approved), with those answers taken off it; the request is for steel unless a test says otherwise, so
// conditions of export apply.
public sealed class QueriedUpdateAddedAnswersEndpointTests : IDisposable
{
    private const int Year = 2026;
    private const int SiteId = 901901;
    private static readonly string Org = DevExporterOrg.InYearChange.OrganisationId;
    private static readonly string AppId = DevExporterAccreditationSeedService
        .ApplicationIdFor(DevExporterOrg.InYearChange, Year)
        .ToString();
    private static readonly string Base = $"/api/v1/accreditation-changes/{Org}/{AppId}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Constant request and expected values, shared rather than allocated per call (CA1861).
    private static readonly string[] BaselCodes = ["B3011", "A1181"];
    private static readonly string[] OperationCodes = ["R3", "R13"];
    private static readonly string[] AddableFields = ["operationCodes", "baselCodes", "conditionsOfExport"];

    private readonly AccreditationChangeTestFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _workItemId = Guid.NewGuid();
    private readonly AccreditationApplicationModel _accreditation;

    public QueriedUpdateAddedAnswersEndpointTests()
    {
        _factory = new AccreditationChangeTestFactory();
        _accreditation = DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.InYearChange, Year);
        var site = Site;
        site.Code1 = null;
        site.Code2 = null;
        site.Code3 = null;
        site.OperationCodes = [];
        site.ConditionsOfExport = null;
        _factory.FakePersistence.Seed(_accreditation);
        _factory.MockCaseWorkingAdapter
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Any<ChangeRequestSite>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<ChangeRequestQueryResponse>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ResumeFromQueryResult.Resumed);
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private OverseasSiteModel Site => _accreditation.OverseasSites!.Sites.Single(s => s.SiteId == SiteId);

    private ChangeRequestSite Item() =>
        _factory.FakeChangeRequests.All.SelectMany(r => r.Sites).Single(s => s.CaseManagementWorkItemId == _workItemId);

    private string ItemUrl(string suffix) => $"{Base}/items/{Item().ItemId}/{suffix}";

    private static object Declaration => new { fullName = "Jane Smith", jobTitle = "Director" };

    private void SeedRequest(MaterialType material, ChangeRequestSiteAnswers? answers = null)
    {
        var current = OverseasSiteDetails.From(Site);
        _factory.FakeChangeRequests.Seed(
            new AccreditationChangeRequest
            {
                OrganisationId = Org,
                ApplicationId = AppId,
                RegistrationId = DevExporterOrg.InYearChange.RegistrationId.ToString(),
                MaterialType = material,
                Year = Year,
                Status = ChangeRequestStatus.Submitted,
                SubmittedAt = new DateTime(2026, 5, 1, 9, 0, 0, DateTimeKind.Utc),
                SubmittedBy = new SubmittedByModel { FullName = "Sam Patel", JobTitle = "Director", Email = "sam@example.com" },
                Sites =
                [
                    new ChangeRequestSite
                    {
                        ChangeType = AccreditationChangeRequest.UpdateOverseasSiteChangeType,
                        SiteId = SiteId,
                        OrsId = "001",
                        SiteName = "Hamburg",
                        Status = ChangeItemStatus.Submitted,
                        CaseManagementWorkItemId = _workItemId,
                        Previous = current,
                        Proposed = current with { ContactName = "New Contact" },
                        Answers = answers ?? new ChangeRequestSiteAnswers(),
                    },
                ],
            }
        );
    }

    private async Task Queried(MaterialType material = MaterialType.Steel, ChangeRequestSiteAnswers? answers = null)
    {
        SeedRequest(material, answers);
        var response = await _client.PostAsJsonAsync(
            "/" + QueriedItemEndpoints.QueryRoute.Replace("{workItemId}", _workItemId.ToString()),
            new { note = "Please add the Basel codes." },
            Ct
        );
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // The item as the request view shows it, after a PATCH of the answers.
    private async Task<JsonElement> Patched(string json)
    {
        var response = await PatchJson(json);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return ItemIn(await response.Content.ReadFromJsonAsync<JsonElement>(Ct));
    }

    private JsonElement ItemIn(JsonElement view) =>
        view.GetProperty("sites").EnumerateArray().Single(s => s.GetProperty("itemId").GetGuid() == Item().ItemId);

    private static IEnumerable<string?> Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString());

    private Task<HttpResponseMessage> PatchJson(string json) =>
        _client.PatchAsync(
            ItemUrl("answers"),
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            Ct
        );

    [Fact]
    public async Task TheQuery_OffersTheAnswersTheOrsLacks_AsEditableAndMissing()
    {
        await Queried();

        var item = await Patched("""{"contactEmail":"new@example.com"}""");

        var query = item.GetProperty("query");
        Strings(query.GetProperty("editableFields")).Should().Contain(AddableFields);
        Strings(query.GetProperty("lockedFields")).Should().NotContain(AddableFields);
        Strings(query.GetProperty("lockedFields")).Should().Contain(["country", "coordinates"]);
        Strings(item.GetProperty("missingFields")).Should().Contain(AddableFields);
    }

    [Fact]
    public async Task AddedAnswers_AreKeptInTheItemsAnswers_AndShownAsEffective()
    {
        await Queried();

        var item = await Patched(
            """{"baselCodes":[" b3011 ","A1181"],"operationCodes":["R3","R13"],"conditionsOfExport":true}"""
        );

        Item().Answers.BaselCodes.Should().Equal(BaselCodes);
        Item().Answers.OperationCodes.Should().Equal(OperationCodes);
        Item().Answers.ConditionsOfExport.Should().BeTrue();
        var effective = item.GetProperty("effective");
        Strings(effective.GetProperty("baselCodes")).Should().Equal(BaselCodes);
        Strings(effective.GetProperty("operationCodes")).Should().Equal(OperationCodes);
        effective.GetProperty("conditionsOfExport").GetBoolean().Should().BeTrue();
        // Still editable once added: the ORS holds none yet.
        Strings(item.GetProperty("query").GetProperty("editableFields")).Should().Contain(AddableFields);
        Strings(item.GetProperty("missingFields")).Should().NotContain(AddableFields);
    }

    [Theory]
    [InlineData("""{"baselCodes":["NOTACODE"]}""", "baselCodes")]
    [InlineData("""{"baselCodes":[]}""", "baselCodes")]
    [InlineData("""{"baselCodes":["B3011","B3011"]}""", "baselCodes")]
    [InlineData("""{"operationCodes":["R99"]}""", "operationCodes")]
    [InlineData("""{"operationCodes":[]}""", "operationCodes")]
    [InlineData("""{"operationCodes":["R13"]}""", "operationCodes")]
    public async Task AnAddedAnswer_IsValidatedAsAnAddsIs(string json, string field)
    {
        await Queried();

        var response = await PatchJson(json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct))
            .GetProperty("errors")
            .TryGetProperty(field, out _)
            .Should()
            .BeTrue();
        Item().Answers.BaselCodes.Should().BeNull();
        Item().Answers.OperationCodes.Should().BeNull();
    }

    [Theory]
    [InlineData("baselCodes", """["A1181"]""")]
    [InlineData("operationCodes", """["R4"]""")]
    [InlineData("conditionsOfExport", "false")]
    public async Task AnAnswerTheOrsHolds_StaysLocked(string field, string json)
    {
        Site.Code1 = "B3011";
        Site.OperationCodes = ["R3"];
        Site.ConditionsOfExport = true;
        await Queried();

        var response = await PatchJson($$"""{"{{field}}":{{json}}}""");

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        Item().Answers.BaselCodes.Should().BeNull();
        Item().Answers.OperationCodes.Should().BeNull();
        Item().Answers.ConditionsOfExport.Should().BeNull();
        var item = await Patched("""{"contactEmail":"new@example.com"}""");
        Strings(item.GetProperty("query").GetProperty("editableFields")).Should().NotContain(field);
        Strings(item.GetProperty("query").GetProperty("lockedFields")).Should().Contain(field);
    }

    // As before RA-935: the recycling operations the ORS holds, sent back empty, are no change, not a refused one.
    [Fact]
    public async Task EmptyOperationCodes_AreANoOp_WhenTheOrsHoldsThem()
    {
        Site.OperationCodes = ["R3"];
        await Queried();

        var response = await PatchJson("""{"operationCodes":[]}""");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        Item().Answers.OperationCodes.Should().BeNull();
    }

    // As before RA-935: a body refused whatever the item is (a locked field, a blank required one) is refused before
    // the item is looked up, so a missing or unqueried item answers as an existing queried one does.
    [Theory]
    [InlineData("""{"country":"Spain"}""", HttpStatusCode.UnprocessableEntity, true)]
    [InlineData("""{"country":"Spain"}""", HttpStatusCode.UnprocessableEntity, false)]
    [InlineData("""{"siteName":""}""", HttpStatusCode.BadRequest, true)]
    [InlineData("""{"siteName":""}""", HttpStatusCode.BadRequest, false)]
    public async Task ABodyRefusedWhateverTheItem_IsRefused_BeforeTheItemIsFound(
        string json,
        HttpStatusCode expected,
        bool missing
    )
    {
        SeedRequest(MaterialType.Steel);
        var itemId = missing ? Guid.NewGuid() : Item().ItemId;

        var response = await _client.PatchAsync(
            $"{Base}/items/{itemId}/answers",
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            Ct
        );

        response.StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task ConditionsOfExport_StayLocked_ForAMaterialTheyDoNotApplyTo()
    {
        await Queried(MaterialType.Plastic);

        (await PatchJson("""{"conditionsOfExport":true}""")).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var item = await Patched("""{"baselCodes":["B3011"]}""");
        Strings(item.GetProperty("query").GetProperty("editableFields")).Should().NotContain("conditionsOfExport");
        Strings(item.GetProperty("missingFields")).Should().NotContain("conditionsOfExport");
        Item().Answers.ConditionsOfExport.Should().BeNull();
    }

    [Theory]
    [InlineData("country", "\"Spain\"")]
    [InlineData("coordinates", "\"1, 2\"")]
    public async Task CountryAndCoordinates_StayLocked(string field, string json)
    {
        Site.Coordinates = null;
        await Queried();

        (await PatchJson($$"""{"{{field}}":{{json}}}""")).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task AResponseThatOnlyAddsAnswers_CanBeResubmitted_AndRecordsThemAsChanged()
    {
        await Queried();
        await Patched("""{"baselCodes":["B3011","A1181"],"operationCodes":["R3","R13"],"conditionsOfExport":false}""");

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        Item().Status.Should().Be(ChangeItemStatus.Updated);
        Item().Query!.QuerySubmissions.Single().ChangedFields.Should().BeEquivalentTo(AddableFields);
        Item().Answers.BaselCodes.Should().Equal(BaselCodes);
    }

    // AC9: Case Management gets the added answers in the response's site changes, as ManagementBe takes them: the Basel
    // codes comma-joined in order, the recycling operations comma-joined and sorted, conditions of export "true"/"false".
    [Fact]
    public async Task AResponseThatAddsAnswers_SendsThemToCaseManagement_InItsSiteChanges()
    {
        await Queried();
        await Patched("""{"baselCodes":["B3011","A1181"],"operationCodes":["R3","R13"],"conditionsOfExport":false}""");

        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        var sent = SentResponse();
        sent.Site.Should()
            .BeEquivalentTo(
                new Dictionary<string, string?>
                {
                    ["baselCodes"] = "B3011,A1181",
                    ["operationCodes"] = "R13,R3",
                    ["conditionsOfExport"] = "false",
                }
            );
    }

    // Answers the update added before the query, unchanged in the response, are already with Case Management.
    [Fact]
    public async Task AnswersAddedBeforeTheQuery_AreNotSentAgain_WhenTheResponseLeavesThem()
    {
        await Queried(
            answers: new ChangeRequestSiteAnswers
            {
                BaselCodes = ["B3011"],
                OperationCodes = ["R3"],
                ConditionsOfExport = true,
            }
        );
        await Patched("""{"siteName":"Hamburg Corrected","baselCodes":["A1181"]}""");

        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        SentResponse().Site.Should()
            .BeEquivalentTo(new Dictionary<string, string?> { ["siteName"] = "Hamburg Corrected", ["baselCodes"] = "A1181" });
    }

    private ChangeRequestQueryResponse SentResponse() =>
        (ChangeRequestQueryResponse)
            _factory
                .MockCaseWorkingAdapter.ReceivedCalls()
                .Single(c => c.GetMethodInfo().Name == nameof(ICaseWorkingApiAdapter.ResumeChangeRequestItemFromQueryAsync))
                .GetArguments()[2]!;

    [Fact]
    public async Task AResponse_CannotBeResubmitted_WhileARequiredAnswerTheOrsLacksIsMissing()
    {
        await Queried();
        await Patched("""{"siteName":"Hamburg Corrected","baselCodes":["B3011"]}""");

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        errors.EnumerateObject().Select(e => e.Name).Should().BeEquivalentTo("operationCodes", "conditionsOfExport");
        errors.GetProperty("operationCodes")[0].GetString().Should().Be(ChangeRequestRules.MissingFieldMessages["operationCodes"]);
        Item().Status.Should().Be(ChangeItemStatus.Queried);
        await _factory
            .MockCaseWorkingAdapter.DidNotReceive()
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Any<ChangeRequestSite>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<ChangeRequestQueryResponse>(),
                Arg.Any<CancellationToken>()
            );
    }
}
