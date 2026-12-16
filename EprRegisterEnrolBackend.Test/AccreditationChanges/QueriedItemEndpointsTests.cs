using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.CdpUploader.Models;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-698: the regulator's query on an add-ORS item and the operator's response to it. Org 50019's accreditation
// (DevExporterAccreditationSeedService), whose registered ORS 901914 (Rotterdam) has an interim site, and a Submitted
// request for it and for 901910 (Lyon), each with its own Case Management work item.
public sealed class QueriedItemEndpointsTests : IDisposable
{
    private const int Year = 2026;
    private const int QueriedSiteId = 901914;
    private const int SiblingSiteId = 901910;
    private static readonly string Org = DevExporterOrg.InYearChange.OrganisationId;
    private static readonly string AppId = DevExporterAccreditationSeedService
        .ApplicationIdFor(DevExporterOrg.InYearChange, Year)
        .ToString();
    private static readonly string Base = $"/api/v1/accreditation-changes/{Org}/{AppId}";
    private static readonly DateTime SubmittedAt = new(2026, 5, 1, 9, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Constant request and expected values, shared rather than allocated per call (CA1861).
    private static readonly string[] OperationCodeR3 = ["R3"];
    private static readonly string[] OperationCodeR12 = ["R12"];
    private static readonly string[] OperationCodeR13 = ["R13"];
    private static readonly string[] BaselCodeB1010 = ["B1010"];
    private static readonly string[] NewFileIds = ["new-file"];

    private readonly AccreditationChangeTestFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _workItemId = Guid.NewGuid();
    private readonly Guid _siblingWorkItemId = Guid.NewGuid();
    private readonly AccreditationApplicationModel _accreditation;

    public QueriedItemEndpointsTests()
    {
        _factory = new AccreditationChangeTestFactory();
        _accreditation = DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.InYearChange, Year);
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

    private OverseasSiteModel QueriedSite => _accreditation.OverseasSites!.Sites.Single(s => s.SiteId == QueriedSiteId);

    private InterimSiteModel InterimSite => QueriedSite.InterimSites.First(s => s.RemovedAt is null);

    private static string QueryUrl(Guid workItemId) =>
        "/" + QueriedItemEndpoints.QueryRoute.Replace("{workItemId}", workItemId.ToString());

    private string ItemUrl(string suffix) => $"{Base}/items/{Item().ItemId}/{suffix}";

    private AccreditationChangeRequest SeedRequest(
        ChangeItemStatus status = ChangeItemStatus.Submitted,
        BesEvidenceModel? bes = null,
        List<InterimSiteChange>? interimChanges = null
    )
    {
        var request = new AccreditationChangeRequest
        {
            OrganisationId = Org,
            ApplicationId = AppId,
            RegistrationId = DevExporterOrg.InYearChange.RegistrationId.ToString(),
            MaterialType = MaterialType.Plastic,
            Year = Year,
            Status = ChangeRequestStatus.Submitted,
            SubmittedAt = SubmittedAt,
            SubmittedBy = new SubmittedByModel
            {
                FullName = "Sam Patel",
                JobTitle = "Director",
                Email = "sam@example.com",
            },
            Sites =
            [
                new ChangeRequestSite
                {
                    SiteId = QueriedSiteId,
                    OrsId = "009",
                    SiteName = "Rotterdam",
                    Status = status,
                    BesEvidence = bes,
                    CaseManagementWorkItemId = _workItemId,
                    InterimSiteChanges = interimChanges ?? [],
                },
                new ChangeRequestSite
                {
                    SiteId = SiblingSiteId,
                    OrsId = "005",
                    SiteName = "Lyon",
                    Status = ChangeItemStatus.Submitted,
                    CaseManagementWorkItemId = _siblingWorkItemId,
                },
            ],
        };
        _factory.FakeChangeRequests.Seed(request);
        return request;
    }

    private Task<HttpResponseMessage> RaiseQuery(string note = "Please confirm the contact details.", Guid? workItemId = null) =>
        _client.PostAsJsonAsync(QueryUrl(workItemId ?? _workItemId), new { note }, Ct);

    private async Task SeedQueried()
    {
        SeedRequest();
        (await RaiseQuery()).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private ChangeRequestSite Item(Guid? workItemId = null) =>
        _factory
            .FakeChangeRequests.All.SelectMany(r => r.Sites)
            .Single(s => s.CaseManagementWorkItemId == (workItemId ?? _workItemId));

    private static object Declaration => new { fullName = "Jane Smith", jobTitle = "Director" };

    // ---------------------------------------------------------------- the query (AC11)

    [Fact]
    public async Task Query_MovesTheItemToQueriedAndRecordsTheNote()
    {
        SeedRequest();

        var response = await RaiseQuery("Check the address.");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(ChangeItemStatus.Queried);
        Item().Query!.QueryNote.Should().Be("Check the address.");
        // The sibling is its own work item.
        Item(_siblingWorkItemId).Status.Should().Be(ChangeItemStatus.Submitted);
        Item(_siblingWorkItemId).Query.Should().BeNull();
    }

    [Theory]
    [InlineData(ChangeItemStatus.DulyMade)]
    [InlineData(ChangeItemStatus.Updated)]
    public async Task Query_IsAcceptedWhileTheRegulatorIsAssessing(ChangeItemStatus status)
    {
        SeedRequest(status);

        (await RaiseQuery()).StatusCode.Should().Be(HttpStatusCode.OK);

        Item().Status.Should().Be(ChangeItemStatus.Queried);
    }

    [Fact]
    public async Task Query_WhileOneIsOpen_Is409AndKeepsTheFirstNote()
    {
        SeedRequest();
        await RaiseQuery("First.");

        (await RaiseQuery("Second.")).StatusCode.Should().Be(HttpStatusCode.Conflict);

        Item().Query!.QueryNote.Should().Be("First.");
    }

    [Theory]
    [InlineData(ChangeItemStatus.Approved)]
    [InlineData(ChangeItemStatus.Rejected)]
    [InlineData(ChangeItemStatus.Withdrawn)]
    public async Task Query_OnAnItemNoLongerUnderAssessment_Is409(ChangeItemStatus status)
    {
        SeedRequest(status);

        (await RaiseQuery()).StatusCode.Should().Be(HttpStatusCode.Conflict);

        Item().Status.Should().Be(status);
    }

    [Fact]
    public async Task Query_ForAnUnknownWorkItem_Is404()
    {
        SeedRequest();

        (await RaiseQuery(workItemId: Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Query_WithoutANote_Is400()
    {
        SeedRequest();

        (await RaiseQuery(note: "  ")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        Item().Status.Should().Be(ChangeItemStatus.Submitted);
    }

    // ---------------------------------------------------------------- the view (AC01, AC05, AC09)

    [Fact]
    public async Task Get_ForAQueriedItem_ExposesTheQueryAndWhatMayBeChanged()
    {
        await SeedQueried();

        var view = await GetView();

        view.GetProperty("hasOpenQuery").GetBoolean().Should().BeTrue();
        var item = view.GetProperty("requests")[0].GetProperty("sites").EnumerateArray().Single(s => s.GetProperty("siteId").GetInt32() == QueriedSiteId);
        var query = item.GetProperty("query");
        query.GetProperty("queryNote").GetString().Should().Be("Please confirm the contact details.");
        Strings(query.GetProperty("editableFields")).Should().Contain(["siteName", "contactEmail", "rejectedLoadsArrangements", "besEvidence"]);
        Strings(query.GetProperty("lockedFields")).Should().Contain(["country", "coordinates", "operationCodes", "conditionsOfExport"]);
        var interim = query.GetProperty("interimSites").EnumerateArray().First();
        // An existing interim site's country and recycling operations stay locked (RA-856 AC02B).
        Strings(interim.GetProperty("editableFields")).Should().NotContain(["country", "operationCodes"]);
        Strings(interim.GetProperty("lockedFields")).Should().Equal("country", "operationCodes");
        interim.GetProperty("values").GetProperty("siteName").GetString().Should().Be(InterimSite.SiteName);
    }

    [Fact]
    public async Task Get_WithNoQueriedItem_HasNoOpenQuery()
    {
        SeedRequest();

        (await GetView()).GetProperty("hasOpenQuery").GetBoolean().Should().BeFalse();
    }

    // ---------------------------------------------------------------- changing the ORS (AC03, AC04, AC07)

    [Fact]
    public async Task Patch_ChangesOnlyTheSuppliedEditableFields()
    {
        await SeedQueried();

        var response = await _client.PatchAsJsonAsync(
            ItemUrl("answers"),
            new { siteName = "Rotterdam Renamed BV", contactEmail = "new@example.com" },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var answers = Item().Answers;
        answers.SiteName.Should().Be("Rotterdam Renamed BV");
        answers.ContactEmail.Should().Be("new@example.com");
        answers.ContactName.Should().BeNull();
    }

    [Fact]
    public async Task Patch_BackToTheOrssOwnValue_DropsTheAnswer()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Changed" }, Ct);

        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = QueriedSite.SiteName }, Ct);

        Item().Answers.SiteName.Should().BeNull();
    }

    [Theory]
    [InlineData("country", "Germany")]
    [InlineData("coordinates", "51.9,4.4")]
    [InlineData("conditionsOfExport", true)]
    public async Task Patch_OfALockedField_Is422AndChangesNothing(string field, object value)
    {
        await SeedQueried();

        var response = await _client.PatchAsJsonAsync(ItemUrl("answers"), new Dictionary<string, object> { [field] = value }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        Item().Answers.Country.Should().BeNull();
        Item().Answers.Coordinates.Should().BeNull();
    }

    [Fact]
    public async Task Patch_OfOperationCodesOrBaselCodes_Is422()
    {
        await SeedQueried();

        (await _client.PatchAsJsonAsync(ItemUrl("answers"), new { operationCodes = OperationCodeR3 }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.UnprocessableEntity);
        (await _client.PatchAsJsonAsync(ItemUrl("answers"), new { baselCodes = BaselCodeB1010 }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.UnprocessableEntity);
    }

    [Theory]
    [InlineData("siteName")]
    [InlineData("contactName")]
    [InlineData("contactEmail")]
    [InlineData("rejectedLoadsArrangements")]
    public async Task Patch_BlankingARequiredField_Is400(string field)
    {
        await SeedQueried();

        var response = await _client.PatchAsJsonAsync(ItemUrl("answers"), new Dictionary<string, object> { [field] = " " }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Patch_WithABadEmail_Is400()
    {
        await SeedQueried();

        (await _client.PatchAsJsonAsync(ItemUrl("answers"), new { contactEmail = "not-an-email" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(ChangeItemStatus.Submitted)]
    [InlineData(ChangeItemStatus.Updated)]
    [InlineData(ChangeItemStatus.Approved)]
    public async Task Patch_OnAnItemThatIsNotQueried_Is409(ChangeItemStatus status)
    {
        var request = SeedRequest(status);
        var itemId = request.Sites[0].ItemId;

        var response = await _client.PatchAsJsonAsync($"{Base}/items/{itemId}/answers", new { siteName = "X" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Patch_OnAnotherItemOfTheRequest_Is409()
    {
        await SeedQueried();
        var siblingId = Item(_siblingWorkItemId).ItemId;

        var response = await _client.PatchAsJsonAsync($"{Base}/items/{siblingId}/answers", new { siteName = "X" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Item(_siblingWorkItemId).Answers.SiteName.Should().BeNull();
    }

    [Fact]
    public async Task Patch_OnAnUnknownItem_Is404()
    {
        await SeedQueried();

        (await _client.PatchAsJsonAsync($"{Base}/items/{Guid.NewGuid()}/answers", new { siteName = "X" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    // ---------------------------------------------------------------- interim sites (AC03, AC04)

    [Fact]
    public async Task PatchInterimSite_ChangesItsOwnEditableFields()
    {
        await SeedQueried();
        var interimId = InterimSite.SiteId;

        var response = await _client.PatchAsJsonAsync(
            ItemUrl($"interim-sites/{interimId}/answers"),
            new { siteName = "Bharat Recycling", contactPhone = "+31 99 999 9999" },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var answers = Item().Answers.InterimSites.Single();
        answers.SiteId.Should().Be(interimId);
        answers.SiteName.Should().Be("Bharat Recycling");
        answers.ContactPhone.Should().Be("+31 99 999 9999");
        // The ORS itself is untouched.
        Item().Answers.SiteName.Should().BeNull();
    }

    [Theory]
    [InlineData("rejectedLoadsArrangements", "Take them back")]
    public async Task PatchInterimSite_OfALockedField_Is422(string field, string value)
    {
        await SeedQueried();

        var response = await _client.PatchAsJsonAsync(
            ItemUrl($"interim-sites/{InterimSite.SiteId}/answers"),
            new Dictionary<string, object> { [field] = value },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        Item().Answers.InterimSites.Should().BeEmpty();
    }

    [Fact]
    public async Task PatchInterimSite_OfASiteThatIsNotTheQueriedOrss_Is422()
    {
        await SeedQueried();

        var response = await _client.PatchAsJsonAsync(
            ItemUrl("interim-sites/999999/answers"),
            new { siteName = "Nope" },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        Item().Answers.InterimSites.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- interim sites the item adds (RA-667)

    private static readonly Guid AddedChangeId = Guid.NewGuid();

    private static InterimSiteDetails AddedDetails =>
        new()
        {
            Country = "Belgium",
            SiteName = "Antwerp Hub",
            AddressLine1 = "1 Havenstraat",
            TownOrCity = "Antwerp",
            ContactName = "An Peeters",
            ContactEmail = "an@example.com",
            ContactPhone = "+32 3 000 0000",
            OperationCodes = ["R12"],
        };

    private async Task SeedQueriedWithAnAddedInterimSite()
    {
        SeedRequest(
            interimChanges:
            [
                new InterimSiteChange
                {
                    ChangeId = AddedChangeId,
                    Action = InterimSiteChangeAction.Add,
                    Proposed = AddedDetails,
                },
            ]
        );
        (await RaiseQuery()).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private string AddedUrl => ItemUrl($"interim-sites/{AddedChangeId}/answers");

    [Fact]
    public async Task Get_ForAQueriedItemThatAddsAnInterimSite_ExposesItByItsChangeId()
    {
        await SeedQueriedWithAnAddedInterimSite();

        var view = await GetView();

        var item = view.GetProperty("requests")[0].GetProperty("sites").EnumerateArray().Single(s => s.GetProperty("siteId").GetInt32() == QueriedSiteId);
        var added = item.GetProperty("query").GetProperty("interimSites").EnumerateArray()
            .Single(i => i.TryGetProperty("changeId", out var id) && id.ValueKind == JsonValueKind.String);
        added.GetProperty("changeId").GetGuid().Should().Be(AddedChangeId);
        added.GetProperty("siteId").ValueKind.Should().Be(JsonValueKind.Null);
        added.GetProperty("country").GetString().Should().Be("Belgium");
        Strings(added.GetProperty("operationCodes")).Should().Equal("R12");
        added.GetProperty("values").GetProperty("siteName").GetString().Should().Be("Antwerp Hub");
        Strings(added.GetProperty("editableFields")).Should().Contain(["siteName", "addressLine1", "contactPhone"]);
        Strings(added.GetProperty("editableFields")).Should().NotContain(["country", "operationCodes"]);
        Strings(added.GetProperty("lockedFields")).Should().Equal("country", "operationCodes");
    }

    [Fact]
    public async Task PatchAddedInterimSite_AnswersItsNameAddressAndContact_OverItsProposedDetails()
    {
        await SeedQueriedWithAnAddedInterimSite();

        var response = await _client.PatchAsJsonAsync(
            AddedUrl,
            new { siteName = "Antwerp Hub BV", townOrCity = "Antwerpen", contactEmail = "new@example.com" },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var answers = Item().Answers.InterimSites.Single();
        answers.ChangeId.Should().Be(AddedChangeId);
        answers.SiteId.Should().BeNull();
        answers.SiteName.Should().Be("Antwerp Hub BV");
        answers.TownOrCity.Should().Be("Antwerpen");
        answers.ContactEmail.Should().Be("new@example.com");
        // The submitted details stand until the grant folds the answers in.
        Item().InterimSiteChanges.Single().Proposed.Should().Be(AddedDetails);
        var view = await GetView();
        var added = view.GetProperty("requests")[0].GetProperty("sites")[0].GetProperty("query").GetProperty("interimSites")
            .EnumerateArray().Single(i => i.GetProperty("siteId").ValueKind == JsonValueKind.Null);
        added.GetProperty("values").GetProperty("siteName").GetString().Should().Be("Antwerp Hub BV");
    }

    [Fact]
    public async Task PatchAddedInterimSite_BackToItsProposedValue_DropsTheAnswer()
    {
        await SeedQueriedWithAnAddedInterimSite();
        await _client.PatchAsJsonAsync(AddedUrl, new { siteName = "Changed" }, Ct);

        await _client.PatchAsJsonAsync(AddedUrl, new { siteName = "Antwerp Hub" }, Ct);

        Item().Answers.InterimSites.Should().BeEmpty();
    }

    [Theory]
    [InlineData("rejectedLoadsArrangements", "Take them back")]
    public async Task PatchAddedInterimSite_OfALockedField_Is422(string field, string value)
    {
        await SeedQueriedWithAnAddedInterimSite();

        var response = await _client.PatchAsJsonAsync(AddedUrl, new Dictionary<string, object> { [field] = value }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        Item().Answers.InterimSites.Should().BeEmpty();
    }

    [Fact]
    public async Task PatchAddedInterimSite_OfItsRecyclingOperations_IsLocked_ForASubmittedAddition()
    {
        await SeedQueriedWithAnAddedInterimSite();

        var response = await _client.PatchAsJsonAsync(AddedUrl, new { operationCodes = OperationCodeR13 }, Ct);

        // Only a site the operator adds in the response has its operations open; a submitted one's are locked.
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        Item().Answers.InterimSites.Should().BeEmpty();
    }

    [Fact]
    public async Task PatchAddedInterimSite_OfItsCountry_IsLocked_ForASubmittedAddition()
    {
        await SeedQueriedWithAnAddedInterimSite();

        var response = await _client.PatchAsJsonAsync(AddedUrl, new { country = "Germany" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        Item().Answers.InterimSites.Should().BeEmpty();
    }

    [Fact]
    public async Task PatchAddedInterimSite_WithABlankPhone_Is400()
    {
        await SeedQueriedWithAnAddedInterimSite();

        var response = await _client.PatchAsJsonAsync(AddedUrl, new { contactPhone = " " }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Item().Answers.InterimSites.Should().BeEmpty();
    }

    [Fact]
    public async Task PatchAddedInterimSite_ThatTheItemDoesNotAdd_Is422()
    {
        await SeedQueriedWithAnAddedInterimSite();

        var response = await _client.PatchAsJsonAsync(
            ItemUrl($"interim-sites/{Guid.NewGuid()}/answers"),
            new { siteName = "Nope" },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        Item().Answers.InterimSites.Should().BeEmpty();
    }

    [Fact]
    public async Task PatchAddedInterimSite_OnAnItemThatIsNotQueried_Is409()
    {
        SeedRequest(
            interimChanges:
            [
                new InterimSiteChange { ChangeId = AddedChangeId, Action = InterimSiteChangeAction.Add, Proposed = AddedDetails },
            ]
        );

        (await _client.PatchAsJsonAsync(AddedUrl, new { siteName = "X" }, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Resubmit_WithAnAnswerToAnAddedInterimSite_SendsItByItsChangeId()
    {
        await SeedQueriedWithAnAddedInterimSite();
        await _client.PatchAsJsonAsync(AddedUrl, new { contactName = "Jan Peeters" }, Ct);

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(ChangeItemStatus.Updated);
        Item().Query!.QuerySubmissions.Single().ChangedFields
            .Should().Equal($"interimSites[{AddedChangeId}].contactName");
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Any<ChangeRequestSite>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Is<ChangeRequestQueryResponse>(r =>
                    r.InterimSites.Count == 1
                    && r.InterimSites[0].ChangeId == AddedChangeId
                    && r.InterimSites[0].SiteId == null
                    && r.InterimSites[0].SiteNumber == null
                    && r.InterimSites[0].Changes.Count == 1
                    && r.InterimSites[0].Changes["contactName"] == "Jan Peeters"
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task FoldAddedInterimAnswers_WritesTheAnswersIntoTheAdditionsProposedDetails()
    {
        await SeedQueriedWithAnAddedInterimSite();
        await _client.PatchAsJsonAsync(AddedUrl, new { siteName = "Antwerp Hub BV", postcode = "2000" }, Ct);
        var item = Item();

        QueriedItemRules.FoldAddedInterimAnswers(item);
        QueriedItemRules.FoldAddedInterimAnswers(item);

        item.InterimSiteChanges.Single().Proposed.Should().Be(AddedDetails with { SiteName = "Antwerp Hub BV", Postcode = "2000" });
    }

    // ---------------------------------------------------------------- existing interim sites the item changes or removes

    private InterimSiteDetails ChangedDetails =>
        InterimSiteDetails.From(InterimSite) with { SiteName = "Requested Name", ContactName = "Requested Contact" };

    private async Task SeedQueriedWithAnInterimChange(InterimSiteChangeAction action)
    {
        SeedRequest(
            interimChanges:
            [
                new InterimSiteChange
                {
                    Action = action,
                    InterimSiteId = InterimSite.SiteId,
                    Previous = InterimSiteDetails.From(InterimSite),
                    Proposed = action == InterimSiteChangeAction.Change ? ChangedDetails : null,
                },
            ]
        );
        (await RaiseQuery()).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<List<JsonElement>> QueriedInterimSites()
    {
        var view = await GetView();
        var item = view.GetProperty("requests")[0].GetProperty("sites").EnumerateArray()
            .Single(s => s.GetProperty("siteId").GetInt32() == QueriedSiteId);
        return [.. item.GetProperty("query").GetProperty("interimSites").EnumerateArray()];
    }

    private static bool IsSite(JsonElement interim, int siteId) =>
        interim.GetProperty("siteId").ValueKind == JsonValueKind.Number && interim.GetProperty("siteId").GetInt32() == siteId;

    [Fact]
    public async Task Get_ForAQueriedItemThatChangesAnInterimSite_ExposesItAtItsRequestedValues()
    {
        await SeedQueriedWithAnInterimChange(InterimSiteChangeAction.Change);

        var changed = (await QueriedInterimSites()).Single(i => IsSite(i, InterimSite.SiteId));

        changed.GetProperty("values").GetProperty("siteName").GetString().Should().Be("Requested Name");
        changed.GetProperty("values").GetProperty("contactName").GetString().Should().Be("Requested Contact");
        changed.GetProperty("values").GetProperty("contactEmail").GetString().Should().Be(InterimSite.ContactEmail);
    }

    [Fact]
    public async Task Get_ForAQueriedItemThatRemovesAnInterimSite_DoesNotOfferIt()
    {
        await SeedQueriedWithAnInterimChange(InterimSiteChangeAction.Remove);

        (await QueriedInterimSites()).Should().NotContain(i => IsSite(i, InterimSite.SiteId));
    }

    [Fact]
    public async Task PatchInterimSite_ThatTheItemRemoves_Is422()
    {
        await SeedQueriedWithAnInterimChange(InterimSiteChangeAction.Remove);

        var response = await _client.PatchAsJsonAsync(
            ItemUrl($"interim-sites/{InterimSite.SiteId}/answers"),
            new { siteName = "Nope" },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        Item().Answers.InterimSites.Should().BeEmpty();
    }

    [Fact]
    public async Task PatchInterimSite_ThatTheItemChanges_IsAnsweredOverItsRequestedValues()
    {
        await SeedQueriedWithAnInterimChange(InterimSiteChangeAction.Change);
        var url = ItemUrl($"interim-sites/{InterimSite.SiteId}/answers");

        // Back at the requested name: no answer. The ORS's own name differs from it, so it is an answer.
        (await _client.PatchAsJsonAsync(url, new { siteName = "Requested Name" }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Answers.InterimSites.Should().BeEmpty();
        (await _client.PatchAsJsonAsync(url, new { siteName = InterimSite.SiteName }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        Item().Answers.InterimSites.Single().SiteName.Should().Be(InterimSite.SiteName);
    }

    [Fact]
    public async Task Resubmit_AnAnswerUndoneOnAnInterimSiteTheItemChanges_IsSentAsItsRequestedValue()
    {
        await SeedQueriedWithAnInterimChange(InterimSiteChangeAction.Change);
        var url = ItemUrl($"interim-sites/{InterimSite.SiteId}/answers");
        await _client.PatchAsJsonAsync(url, new { contactName = "Answered Contact" }, Ct);
        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RaiseQuery("Again.")).StatusCode.Should().Be(HttpStatusCode.OK);
        await _client.PatchAsJsonAsync(url, new { contactName = "Requested Contact" }, Ct);

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Any<ChangeRequestSite>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Is<ChangeRequestQueryResponse>(r =>
                    r.InterimSites.Count == 1
                    && r.InterimSites[0].SiteId == InterimSite.SiteId
                    && r.InterimSites[0].Changes["contactName"] == "Requested Contact"
                ),
                Arg.Any<CancellationToken>()
            );
    }

    // ---------------------------------------------------------------- resubmit (AC06, AC07, AC08, AC10)

    [Fact]
    public async Task Resubmit_WithNothingChanged_Is422AndTellsNobody()
    {
        await SeedQueried();

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        Item().Status.Should().Be(ChangeItemStatus.Queried);
        await _factory
            .MockCaseWorkingAdapter.DidNotReceiveWithAnyArgs()
            .ResumeChangeRequestItemFromQueryAsync(default!, default!, default!, Ct);
    }

    [Fact]
    public async Task Resubmit_WithAChange_SendsItToManagementBeAndMarksTheItemUpdated()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Rotterdam Renamed BV" }, Ct);
        await _client.PatchAsJsonAsync(
            ItemUrl($"interim-sites/{InterimSite.SiteId}/answers"),
            new { contactName = "Piet Renamed" },
            Ct
        );

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(ChangeItemStatus.Updated);
        var submission = Item().Query!.QuerySubmissions.Single();
        submission.FullName.Should().Be("Jane Smith");
        submission.JobTitle.Should().Be("Director");
        submission.ChangedFields.Should().BeEquivalentTo(["siteName", $"interimSites[{InterimSite.SiteId}].contactName"]);
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Is<ChangeRequestSite>(i => i.ItemId == Item().ItemId),
                Arg.Is<QuerySubmitterContactDetails>(c => c.FullName == "Jane Smith" && c.Role == "Director"),
                Arg.Is<ChangeRequestQueryResponse>(r =>
                    r.Site["siteName"] == "Rotterdam Renamed BV"
                    && r.InterimSites.Count == 1
                    && r.InterimSites[0].Changes["contactName"] == "Piet Renamed"
                ),
                Arg.Any<CancellationToken>()
            );
        // Sibling items are independent.
        Item(_siblingWorkItemId).Status.Should().Be(ChangeItemStatus.Submitted);
    }

    [Fact]
    public async Task Resubmit_IsOnlyPossibleOnce()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Changed" }, Ct);
        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        Item().Query!.QuerySubmissions.Should().HaveCount(1);
    }

    [Fact]
    public async Task Resubmit_WhenManagementBeFails_Is503AndTheItemStaysQueried()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Changed" }, Ct);
        _factory.MockCaseWorkingAdapter
            .ResumeChangeRequestItemFromQueryAsync(default!, default!, default!, Ct)
            .ReturnsForAnyArgs(ResumeFromQueryResult.Failed);

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        Item().Status.Should().Be(ChangeItemStatus.Queried);
        Item().Query!.QuerySubmissions.Should().BeEmpty();
    }

    // RA-884: a resubmit racing the regulator's determination. ManagementBe refuses the resume (409) because the
    // determination is closing the query, whose close push has already moved the item on here.
    private void ManagementBeRefusesTheResume(Func<Task>? meanwhile = null) =>
        _factory.MockCaseWorkingAdapter
            .ResumeChangeRequestItemFromQueryAsync(default!, default!, default!, Ct)
            .ReturnsForAnyArgs(async _ =>
            {
                if (meanwhile is not null)
                    await meanwhile();
                return ResumeFromQueryResult.Refused;
            });

    private async Task CloseTheQueryByDetermination()
    {
        var request = await _factory.FakeChangeRequests.GetByCaseManagementWorkItemIdAsync(_workItemId, Ct);
        request!.Sites.Single(s => s.CaseManagementWorkItemId == _workItemId).Status = ChangeItemStatus.DulyMade;
        (await _factory.FakeChangeRequests.UpdateAsync(request, Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task Resubmit_RefusedBecauseADeterminationClosedTheQuery_Is409AndTheItemStaysClosed()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Changed" }, Ct);
        ManagementBeRefusesTheResume(CloseTheQueryByDetermination);

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Item().Status.Should().Be(ChangeItemStatus.DulyMade);
        Item().Query!.QuerySubmissions.Should().BeEmpty();
    }

    [Fact]
    public async Task Resubmit_RefusedWhileStillQueriedHere_Is503SoTheOperatorCanTryAgain()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Changed" }, Ct);
        ManagementBeRefusesTheResume();

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        Item().Status.Should().Be(ChangeItemStatus.Queried);
    }

    [Theory]
    [InlineData("", "Director")]
    [InlineData("Jane Smith", "")]
    public async Task Resubmit_WithoutTheDeclarationsNameAndTitle_Is400(string fullName, string jobTitle)
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Changed" }, Ct);

        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), new { fullName, jobTitle }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task SecondQuery_KeepsTheEarlierResponsesAndOnlyCountsNewChanges()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "First change" }, Ct);
        await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);
        (await RaiseQuery("Again.")).StatusCode.Should().Be(HttpStatusCode.OK);
        // The same value again is no change since the second query.
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "First change" }, Ct);

        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.UnprocessableEntity);
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { contactName = "Piet Renamed" }, Ct);
        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        var submissions = Item().Query!.QuerySubmissions;
        submissions.Should().HaveCount(2);
        submissions[1].ChangedFields.Should().Equal("contactName");
    }

    // ---------------------------------------------------------------- undone answers, retried saves, late pushes

    [Fact]
    public async Task Resubmit_AnswersUndoneSinceTheQuery_AreSentAsTheOrsOwnValuesAndCountAsChanges()
    {
        await SeedQueried();
        var interimUrl = ItemUrl($"interim-sites/{InterimSite.SiteId}/answers");
        await _client.PatchAsJsonAsync(
            ItemUrl("answers"),
            new { contactName = "Changed Contact", postcode = "75001" },
            Ct
        );
        await _client.PatchAsJsonAsync(interimUrl, new { contactName = "Changed Interim" }, Ct);
        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RaiseQuery("Again.")).StatusCode.Should().Be(HttpStatusCode.OK);
        // Nothing but undoing the earlier answers.
        await _client.PatchAsJsonAsync(
            ItemUrl("answers"),
            new { contactName = QueriedSite.ContactName, postcode = "" },
            Ct
        );
        await _client.PatchAsJsonAsync(interimUrl, new { contactName = InterimSite.ContactName }, Ct);

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item()
            .Query!.QuerySubmissions[1]
            .ChangedFields.Should()
            .BeEquivalentTo(["contactName", "postcode", $"interimSites[{InterimSite.SiteId}].contactName"]);
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Any<ChangeRequestSite>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Is<ChangeRequestQueryResponse>(r =>
                    r.Site["contactName"] == QueriedSite.ContactName
                    && r.Site["postcode"] == ""
                    && r.InterimSites.Count == 1
                    && r.InterimSites[0].Changes["contactName"] == InterimSite.ContactName
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Resubmit_WhenTheSaveLosesToAConcurrentEdit_RetriesAndStillRecordsWhatWasSent()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Changed" }, Ct);
        var lost = false;
        _factory.FakeChangeRequests.LoseUpdateWhen = r =>
        {
            if (lost || !r.Sites.Exists(s => s.Status == ChangeItemStatus.Updated))
                return false;
            lost = true;
            return true;
        };

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        lost.Should().BeTrue();
        Item().Status.Should().Be(ChangeItemStatus.Updated);
        Item().Query!.QuerySubmissions.Should().ContainSingle().Which.ChangedFields.Should().Equal("siteName");
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Any<ChangeRequestSite>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<ChangeRequestQueryResponse>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Resubmit_WhenTheSaveKeepsLosing_Is409AndTheItemStaysQueried()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Changed" }, Ct);
        _factory.FakeChangeRequests.LoseUpdateWhen = r => r.Sites.Exists(s => s.Status == ChangeItemStatus.Updated);

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Item().Status.Should().Be(ChangeItemStatus.Queried);
    }

    [Fact]
    public async Task Resubmit_WhenTheItemIsAnsweredElsewhereDuringTheRetry_Is409()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Changed" }, Ct);
        var lost = false;
        _factory.FakeChangeRequests.LoseUpdateWhen = _ =>
        {
            if (lost)
                return false;
            lost = true;
            // Another tab answers the query between this save's read and write.
            var other = _factory.FakeChangeRequests.All.Single();
            other.Sites.Single(s => s.CaseManagementWorkItemId == _workItemId).Status = ChangeItemStatus.Updated;
            _factory.FakeChangeRequests.UpdateAsync(other, Ct).GetAwaiter().GetResult();
            return true;
        };

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    // A second tab saves between this resubmit's send to ManagementBe and its save: the save is refused, and the
    // reloaded item holds something the response did not carry.
    private void LoseTheSaveToAnotherTabThat(Action<ChangeRequestSite> edit)
    {
        var lost = false;
        _factory.FakeChangeRequests.LoseUpdateWhen = _ =>
        {
            if (lost)
                return false;
            lost = true;
            var other = _factory.FakeChangeRequests.All.Single();
            edit(other.Sites.Single(s => s.CaseManagementWorkItemId == _workItemId));
            _factory.FakeChangeRequests.UpdateAsync(other, Ct).GetAwaiter().GetResult();
            return true;
        };
    }

    [Fact]
    public async Task Resubmit_WhenAnotherTabAddedAnAnswerBeforeTheSaveWasRefused_Is409AndDoesNotRecordItAsSent()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Changed" }, Ct);
        LoseTheSaveToAnotherTabThat(item => item.Answers.ContactName = "Y");

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Item().Status.Should().Be(ChangeItemStatus.Queried);
        Item().Query!.QuerySubmissions.Should().BeEmpty();
        Item().Answers.ContactName.Should().Be("Y");
    }

    [Fact]
    public async Task Resubmit_WhenAnotherTabChangedASentAnswerBeforeTheSaveWasRefused_Is409()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Changed" }, Ct);
        LoseTheSaveToAnotherTabThat(item => item.Answers.SiteName = "Changed again");

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Item().Status.Should().Be(ChangeItemStatus.Queried);
    }

    [Fact]
    public async Task Resubmit_WhenAnotherTabAddedABesFileBeforeTheSaveWasRefused_Is409()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Changed" }, Ct);
        LoseTheSaveToAnotherTabThat(item =>
            (item.BesEvidence ??= new BesEvidenceModel()).BesEvidenceUploads.Add(
                new BesEvidenceFileModel { FileId = "late-file", Filename = "late.pdf", S3Key = "k" }
            )
        );

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Item().Status.Should().Be(ChangeItemStatus.Queried);
    }

    [Fact]
    public async Task Resubmit_WhenAnotherTabUndidASentAnswer_Is409RecordsWhatWasSentAndTheNextResubmitSendsTheUndo()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { contactName = "B" }, Ct);
        LoseTheSaveToAnotherTabThat(item => item.Answers.ContactName = null);

        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        Item().Status.Should().Be(ChangeItemStatus.Queried);
        Item().Query!.QuerySubmissions.Should().BeEmpty();
        Item().Query!.AnswersSent!.ContactName.Should().Be("B");
        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(ChangeItemStatus.Updated);
        Item().Query!.QuerySubmissions.Single().ChangedFields.Should().Equal("contactName");
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Any<ChangeRequestSite>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Is<ChangeRequestQueryResponse>(r => r.Site["contactName"] == QueriedSite.ContactName),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Resubmit_WhenAnotherTabRemovedASentBesFile_Is409AndTheNextResubmitSendsTheRemoval()
    {
        await SeedQueried();
        await AddFile("new-file", "new.pdf");
        LoseTheSaveToAnotherTabThat(item => item.BesEvidence!.BesEvidenceUploads.Clear());

        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        Item().Query!.BesFileIdsSent.Should().Equal("new-file");
        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(ChangeItemStatus.Updated);
        Item().Query!.QuerySubmissions.Single().NewBesFileIds.Should().BeEmpty();
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Any<ChangeRequestSite>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Is<ChangeRequestQueryResponse>(r =>
                    r.NewBesFiles.Count == 0 && r.RemovedBesFileIds != null && r.RemovedBesFileIds.SequenceEqual(NewFileIds)
                ),
                Arg.Any<CancellationToken>()
            );
        // Only the first send (before the 409) carried the file, and it carried no removal.
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Any<ChangeRequestSite>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Is<ChangeRequestQueryResponse>(r => r.NewBesFiles.Count == 1 && r.RemovedBesFileIds == null),
                Arg.Any<CancellationToken>()
            );
    }

    // Refuses the first `refusals` saves of the resubmit; before each, edit(n) is what another tab saved meanwhile (the
    // nested save of that edit is not itself counted or refused).
    private void LoseTheSavesToAnotherTab(int refusals, Action<int, ChangeRequestSite> edit)
    {
        var n = 0;
        var nested = false;
        _factory.FakeChangeRequests.LoseUpdateWhen = _ =>
        {
            if (nested)
                return false;
            if (++n > refusals)
                return false;
            nested = true;
            var other = _factory.FakeChangeRequests.All.Single();
            edit(n, other.Sites.Single(s => s.CaseManagementWorkItemId == _workItemId));
            _factory.FakeChangeRequests.UpdateAsync(other, Ct).GetAwaiter().GetResult();
            nested = false;
            return true;
        };
    }

    [Fact]
    public async Task Resubmit_WhenRecordingWhatWasSentLosesTheSaveToo_ReloadsAndRecordsIt()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { contactName = "B" }, Ct);
        LoseTheSavesToAnotherTab(2, (n, item) => item.Answers.ContactName = n == 1 ? null : item.Answers.ContactName);

        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        Item().Query!.AnswersSent!.ContactName.Should().Be("B");
        Item().Status.Should().Be(ChangeItemStatus.Queried);
    }

    [Fact]
    public async Task Resubmit_WhenRecordingWhatWasSentKeepsLosingTheSave_StillAnswers409WithoutARecord()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { contactName = "B" }, Ct);
        LoseTheSavesToAnotherTab(100, (n, item) => item.Answers.ContactName = n == 1 ? null : item.Answers.ContactName);

        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        Item().Query!.AnswersSent.Should().BeNull();
    }

    [Fact]
    public async Task Resubmit_WhenTheItemIsAnsweredElsewhereWhileRecordingWhatWasSent_Is409WithoutARecord()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { contactName = "B" }, Ct);
        LoseTheSavesToAnotherTab(2, (n, item) =>
        {
            if (n == 1)
                item.Answers.ContactName = null;
            else
                item.Status = ChangeItemStatus.Updated;
        });

        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        Item().Query!.AnswersSent.Should().BeNull();
    }

    [Fact]
    public async Task Query_AdvancesTheStatusClockSoAnOlderPushCannotCloseIt()
    {
        SeedRequest();
        var raisedAt = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc);

        var response = await _client.PostAsJsonAsync(QueryUrl(_workItemId), new { note = "Query.", raisedAt }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().CaseManagementStatusUpdatedAt.Should().Be(raisedAt);
    }

    [Fact]
    public async Task Query_NeverMovesTheStatusClockBackwards()
    {
        SeedRequest();
        var later = new DateTime(2026, 7, 1, 10, 0, 0, DateTimeKind.Utc);
        var stored = _factory.FakeChangeRequests.All.Single();
        stored.Sites.Single(s => s.CaseManagementWorkItemId == _workItemId).CaseManagementStatusUpdatedAt = later;
        (await _factory.FakeChangeRequests.UpdateAsync(stored, Ct)).Should().BeTrue();

        var response = await _client.PostAsJsonAsync(
            QueryUrl(_workItemId),
            new { note = "Query.", raisedAt = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc) },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().CaseManagementStatusUpdatedAt.Should().Be(later);
    }

    [Fact]
    public async Task Patch_UsesTheAddOrsJourneysRules_PhoneOptionalAndItsLengthLimits()
    {
        await SeedQueried();
        var url = ItemUrl("answers");

        (await _client.PatchAsJsonAsync(url, new { contactPhone = "" }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.PatchAsJsonAsync(url, new { rejectedLoadsArrangements = new string('x', 5000) }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);
        (await _client.PatchAsJsonAsync(url, new { rejectedLoadsArrangements = new string('x', 5001) }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (await _client.PatchAsJsonAsync(url, new { contactEmail = new string('a', 242) + "@example.com" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);
        (await _client.PatchAsJsonAsync(url, new { contactEmail = new string('a', 243) + "@example.com" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (await _client.PatchAsJsonAsync(url, new { contactPhone = new string('1', 31) }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (await _client.PatchAsJsonAsync(url, new { townOrCity = new string('t', 101) }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PatchInterimSite_WithABlankPhone_Is400AndKeepsThePhone_ButTheOrsPhoneCanBeBlanked()
    {
        await SeedQueried();
        var interimUrl = ItemUrl($"interim-sites/{InterimSite.SiteId}/answers");

        var blank = await _client.PatchAsJsonAsync(interimUrl, new { contactPhone = "" }, Ct);

        blank.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await blank.Content.ReadAsStringAsync(Ct)).Should().Contain("contactPhone");
        Item().Answers.InterimSites.Should().BeEmpty();
        (await _client.PatchAsJsonAsync(interimUrl, new { contactPhone = "+31 99 999 9999" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);
        (await _client.PatchAsJsonAsync(interimUrl, new { contactPhone = new string('1', 31) }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (await _client.PatchAsJsonAsync(ItemUrl("answers"), new { contactPhone = "" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);
    }

    // ---------------------------------------------------------------- BES evidence (AC04, AC12)

    [Fact]
    public async Task DeleteBesFile_UploadedBeforeTheQuery_Is422AndKeepsIt()
    {
        SeedRequest(
            bes: new BesEvidenceModel
            {
                BesEvidenceUploads = [new BesEvidenceFileModel { FileId = "old-file", Filename = "old.pdf", S3Key = "k" }],
            }
        );
        await RaiseQuery();

        var response = await _client.DeleteAsync(ItemUrl("bes-evidence/files/old-file"), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    private async Task<string> SeedCleanUpload(string fileId, string filename)
    {
        var fileUploadId = Guid.NewGuid().ToString();
        await _factory.FakePendingUploadService.CreateAsync(fileUploadId, "http://cdp/status", ct: Ct);
        await _factory.FakePendingUploadService.CompleteAsync(
            fileUploadId,
            new CdpCallbackFile
            {
                FileId = fileId,
                Filename = filename,
                FileStatus = "complete",
                ContentType = "application/pdf",
                S3Key = $"bes-evidence/{fileId}",
                S3Bucket = "bes-evidence",
            },
            Ct
        );
        return fileUploadId;
    }

    private async Task<HttpResponseMessage> AddFile(string fileId, string filename) =>
        await _client.PostAsJsonAsync(
            ItemUrl("bes-evidence/files"),
            new { fileUploadId = await SeedCleanUpload(fileId, filename) },
            Ct
        );

    private static object InitiateBody =>
        new { redirectUrl = "http://frontend/back", s3Bucket = "bucket", s3Path = "ors/901914" };

    [Fact]
    public async Task AddBesFile_AddsItToTheItemAndCanBeRemovedAgain()
    {
        await SeedQueried();

        (await AddFile("new-file", "new.pdf")).StatusCode.Should().Be(HttpStatusCode.Created);
        Item().BesEvidence!.BesEvidenceUploads.Should().ContainSingle(f => f.FileId == "new-file");

        (await _client.DeleteAsync(ItemUrl("bes-evidence/files/new-file"), Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        Item().BesEvidence!.BesEvidenceUploads.Should().BeEmpty();
    }

    [Fact]
    public async Task AddBesFile_WithTheSameFilenameTwice_Is422()
    {
        await SeedQueried();
        await AddFile("f1", "same.pdf");

        (await AddFile("f2", "same.pdf")).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task AddBesFile_WithAnUnknownUpload_Is422()
    {
        await SeedQueried();

        (await _client.PostAsJsonAsync(ItemUrl("bes-evidence/files"), new { fileUploadId = "nope" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task AddBesFile_WithoutAnUploadId_Is400()
    {
        await SeedQueried();

        (await _client.PostAsJsonAsync(ItemUrl("bes-evidence/files"), new { fileUploadId = "" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AddBesFile_OnAnItemThatIsNotQueried_Is409()
    {
        SeedRequest();

        (await AddFile("f", "f.pdf")).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task DeleteBesFile_ThatIsNotOnTheItem_Is404()
    {
        await SeedQueried();

        (await _client.DeleteAsync(ItemUrl("bes-evidence/files/missing"), Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteBesFile_OnAnItemThatIsNotQueried_Is409()
    {
        SeedRequest();

        (await _client.DeleteAsync(ItemUrl("bes-evidence/files/x"), Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task InitiateBesUpload_ForAQueriedItem_StartsTheUpload()
    {
        await SeedQueried();
        _factory
            .MockCdpUploaderService.InitiateAsync(Arg.Any<CdpInitiateRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CdpInitiateResponse { UploadId = "u1", UploadUrl = "http://cdp/upload/u1", StatusUrl = "http://cdp/status/u1" });

        (await _client.PostAsJsonAsync(ItemUrl("bes-evidence/initiate"), InitiateBody, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task InitiateBesUpload_OnAnItemThatIsNotQueried_Is409()
    {
        SeedRequest();

        (await _client.PostAsJsonAsync(ItemUrl("bes-evidence/initiate"), InitiateBody, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task PatchInterimSite_WithABlankName_Is400()
    {
        await SeedQueried();

        (await _client.PatchAsJsonAsync(ItemUrl($"interim-sites/{InterimSite.SiteId}/answers"), new { siteName = " " }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PatchInterimSite_OnAnItemThatIsNotQueried_Is409()
    {
        SeedRequest();

        (await _client.PatchAsJsonAsync(ItemUrl($"interim-sites/{InterimSite.SiteId}/answers"), new { siteName = "X" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Patch_ForAnUnknownApplication_IsRefused()
    {
        await SeedQueried();

        var response = await _client.PatchAsJsonAsync(
            $"/api/v1/accreditation-changes/{Org}/{Guid.NewGuid()}/items/{Item().ItemId}/answers",
            new { siteName = "X" },
            Ct
        );

        response.IsSuccessStatusCode.Should().BeFalse();
    }

    [Fact]
    public async Task Patch_WhenTheSiteIsNoLongerOnTheAccreditation_Is409()
    {
        await SeedQueried();
        _accreditation.OverseasSites!.Sites.Remove(QueriedSite);

        (await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "X" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Resubmit_WithOnlyANewBesFile_IsAccepted()
    {
        await SeedQueried();
        await AddFile("new-file", "new.pdf");

        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        Item().Query!.QuerySubmissions.Single().NewBesFileIds.Should().Equal("new-file");
    }

    [Fact]
    public async Task Resubmit_WhenBesEvidenceIsRequiredAndMissing_Is422()
    {
        await SeedQueried();
        QueriedSite.IsEu = false;
        QueriedSite.IsOecd = false;
        QueriedSite.ConditionsOfExport = false;
        (await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Changed" }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("besEvidence");
    }

    [Fact]
    public async Task Query_WhenEverySaveIsLost_Is503()
    {
        SeedRequest();
        _factory.FakeChangeRequests.LoseUpdateWhen = _ => true;

        (await RaiseQuery()).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    // ---------------------------------------------------------------- helpers

    private async Task<JsonElement> GetView()
    {
        var response = await _client.GetAsync(Base, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static List<string> Strings(JsonElement array) =>
        array.EnumerateArray().Select(e => e.GetString()!).ToList();

    // ---------------------------------------------------------------- RA-884: query closed by determination

    private static string StatusUrl(Guid workItemId) =>
        "/" + ChangeRequestStatusEndpoints.Route.Replace("{workItemId}", workItemId.ToString());

    // Case Management closes an open query when the regulator makes a determination: it pushes awaiting-decision.
    private Task<HttpResponseMessage> PushStatus(string toStateId, DateTime occurredAt) =>
        _client.PostAsJsonAsync(
            StatusUrl(_workItemId),
            new { toStateId, actionId = "close-query-for-determination", occurredAt },
            Ct
        );

    [Fact]
    public async Task QueryClosedByDetermination_ItemIsBackUnderAssessmentAndNoLongerQueried()
    {
        await SeedQueried();

        var response = await PushStatus("awaiting-decision", DateTime.UtcNow.AddMinutes(1));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(ChangeItemStatus.DulyMade);
        Item().Query!.QueryNote.Should().Be("Please confirm the contact details.");
        Item(_siblingWorkItemId).Status.Should().Be(ChangeItemStatus.Submitted);
    }

    [Fact]
    public async Task QueryClosedByDetermination_ResubmitIs409AndTellsNobody()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Rotterdam Renamed BV" }, Ct);
        (await PushStatus("awaiting-decision", DateTime.UtcNow.AddMinutes(1))).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Item().Status.Should().Be(ChangeItemStatus.DulyMade);
        await _factory
            .MockCaseWorkingAdapter.DidNotReceiveWithAnyArgs()
            .ResumeChangeRequestItemFromQueryAsync(default!, default!, default!, Ct);
    }

    [Fact]
    public async Task QueryClosedByDetermination_AnswersCanNoLongerBeChanged()
    {
        await SeedQueried();
        (await PushStatus("awaiting-decision", DateTime.UtcNow.AddMinutes(1))).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "X" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Item().Answers.SiteName.Should().BeNull();
    }

    [Fact]
    public async Task QueryClosedByDetermination_TheRefusalThatFollowsIsApplied()
    {
        await SeedQueried();
        var closedAt = DateTime.UtcNow.AddMinutes(1);
        (await PushStatus("awaiting-decision", closedAt)).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await PushStatus("rejected", closedAt.AddMinutes(1));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(ChangeItemStatus.Rejected);
    }

    // ---------------------------------------------------------------- RA-884 AC20: unsent changes discarded on close

    private Task<HttpResponseMessage> CloseQueryByDetermination() =>
        PushStatus("awaiting-decision", DateTime.UtcNow.AddMinutes(1));

    // A first round answered and sent, then a second query: what Case Management last received is the first answer.
    private async Task SeedQueriedAgainAfterSendingContactName(string sent)
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { contactName = sent }, Ct);
        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RaiseQuery("And the address, please.")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task QueryClosedByDetermination_DiscardsAnswersNotSent_AndKeepsTheAnswersCaseManagementLastReceived()
    {
        await SeedQueriedAgainAfterSendingContactName("Sent Contact");
        await _client.PatchAsJsonAsync(
            ItemUrl("answers"),
            new { contactName = "Unsent Contact", siteName = "Unsent Name BV" },
            Ct
        );
        await _client.PatchAsJsonAsync(
            ItemUrl($"interim-sites/{InterimSite.SiteId}/answers"),
            new { contactName = "Unsent Interim Contact" },
            Ct
        );

        (await CloseQueryByDetermination()).StatusCode.Should().Be(HttpStatusCode.OK);

        Item().Answers.ContactName.Should().Be("Sent Contact");
        Item().Answers.SiteName.Should().BeNull();
        Item().Answers.InterimSites.Should().BeEmpty();
        Item().SiteName.Should().Be("Rotterdam");
    }

    [Fact]
    public async Task QueryClosedByDetermination_DiscardsInterimSitesAddedAndRemovedInTheResponse()
    {
        await SeedQueriedWithAnAddedInterimSite();
        (await _client.PostAsJsonAsync(
            ItemUrl("interim-sites"),
            new
            {
                country = "Spain",
                siteName = "Valencia Interim",
                addressLine1 = "1 Calle Mayor",
                townOrCity = "Valencia",
                contactName = "Ana Lopez",
                contactEmail = "ana@example.com",
                contactPhone = "+34 600 000 000",
                operationCodes = OperationCodeR12,
            },
            Ct
        )).StatusCode.Should().Be(HttpStatusCode.Created);
        (await _client.DeleteAsync(ItemUrl($"interim-sites/{InterimSite.SiteId}"), Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.DeleteAsync(ItemUrl($"interim-sites/{AddedChangeId}"), Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await CloseQueryByDetermination()).StatusCode.Should().Be(HttpStatusCode.OK);

        var change = Item().InterimSiteChanges.Should().ContainSingle().Subject;
        change.ChangeId.Should().Be(AddedChangeId);
        change.Action.Should().Be(InterimSiteChangeAction.Add);
        change.Proposed.Should().Be(AddedDetails);
        Item().Query!.RemovedAdditions.Should().BeEmpty();
    }

    [Fact]
    public async Task QueryClosedByDetermination_DiscardsBesFilesAddedInTheResponse_AndKeepsTheOnesSent()
    {
        SeedRequest(
            bes: new BesEvidenceModel
            {
                BesEvidenceUploads = [new BesEvidenceFileModel { FileId = "old-file", Filename = "old.pdf", S3Key = "k" }],
            }
        );
        await RaiseQuery();
        (await AddFile("new-file", "new.pdf")).StatusCode.Should().Be(HttpStatusCode.Created);

        (await CloseQueryByDetermination()).StatusCode.Should().Be(HttpStatusCode.OK);

        Item().BesEvidence!.BesEvidenceUploads.Select(f => f.FileId).Should().Equal("old-file");
    }

    [Fact]
    public async Task QueryClosedByDetermination_WithNothingChangedInTheResponse_LeavesTheItemAsItWas()
    {
        await SeedQueriedAgainAfterSendingContactName("Sent Contact");
        var before = Item();

        (await CloseQueryByDetermination()).StatusCode.Should().Be(HttpStatusCode.OK);

        Item().Should().BeEquivalentTo(
            before,
            o => o.Excluding(i => i.Status).Excluding(i => i.CaseManagementStatusUpdatedAt)
        );
    }

    [Fact]
    public async Task QueryClosedByDetermination_ThenApproved_GrantsOnlyTheAnswersCaseManagementSaw()
    {
        await SeedQueriedAgainAfterSendingContactName("Sent Contact");
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { contactName = "Unsent Contact" }, Ct);
        var closedAt = DateTime.UtcNow.AddMinutes(1);
        (await PushStatus("awaiting-decision", closedAt)).StatusCode.Should().Be(HttpStatusCode.OK);

        var approved = await _client.PostAsJsonAsync(
            StatusUrl(_workItemId),
            new
            {
                toStateId = "approved",
                actionId = "confirm-contact-approved",
                occurredAt = closedAt.AddMinutes(1),
                effectiveDate = "2026-12-01",
            },
            Ct
        );

        approved.StatusCode.Should().Be(HttpStatusCode.OK);
        var granted = (await _factory.FakePersistence.GetByIdAsync(Org, AppId))!
            .OverseasSites!.Sites.Single(s => s.SiteId == QueriedSiteId);
        granted.ContactName.Should().Be("Sent Contact");
    }

    // Review F11: only Case Management's close action closes the query. Another awaiting-decision push landing on an
    // item still Queried here (an earlier push lost) must not discard the response Case Management did receive.
    [Fact]
    public async Task AwaitingDecisionByAnotherAction_OnAQueriedItem_LeavesTheQueryOpenAndTheResponseAsItIs()
    {
        await SeedQueried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { contactName = "Answered" }, Ct);

        var response = await _client.PostAsJsonAsync(
            StatusUrl(_workItemId),
            new { toStateId = "awaiting-decision", actionId = "submit-for-decision", occurredAt = DateTime.UtcNow.AddMinutes(1) },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(ChangeItemStatus.Queried);
        Item().Answers.ContactName.Should().Be("Answered");
    }

    private Task<HttpResponseMessage> AddInterimSiteInResponse(string siteName) =>
        _client.PostAsJsonAsync(
            ItemUrl("interim-sites"),
            new
            {
                country = "Spain",
                siteName,
                addressLine1 = "1 Calle Mayor",
                townOrCity = "Valencia",
                contactName = "Ana Lopez",
                contactEmail = "ana@example.com",
                contactPhone = "+34 600 000 000",
                operationCodes = OperationCodeR12,
            },
            Ct
        );

    // Review F13: a resubmit whose save was refused still reached Case Management, interim sites added and removed in
    // it included, so the close keeps those and discards only what was changed after it.
    [Fact]
    public async Task QueryClosedByDetermination_AfterARefusedSave_KeepsTheInterimSiteChangesCaseManagementReceived()
    {
        await SeedQueriedWithAnAddedInterimSite();
        (await AddInterimSiteInResponse("Valencia Sent")).StatusCode.Should().Be(HttpStatusCode.Created);
        (await _client.DeleteAsync(ItemUrl($"interim-sites/{InterimSite.SiteId}"), Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.DeleteAsync(ItemUrl($"interim-sites/{AddedChangeId}"), Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        LoseTheSaveToAnotherTabThat(item => item.Answers.ContactName = "Y");
        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var sent = Item().InterimSiteChanges.Select(c => c.ChangeId).ToList();
        (await AddInterimSiteInResponse("Valencia Unsent")).StatusCode.Should().Be(HttpStatusCode.Created);

        (await CloseQueryByDetermination()).StatusCode.Should().Be(HttpStatusCode.OK);

        Item().InterimSiteChanges.Select(c => c.ChangeId).Should().BeEquivalentTo(sent);
        Item().InterimSiteChanges.Should().Contain(c => c.Action == InterimSiteChangeAction.Remove && c.InterimSiteId == InterimSite.SiteId);
        Item().InterimSiteChanges.Should().ContainSingle(c => c.Action == InterimSiteChangeAction.Add);
        Item().Query!.RemovedAdditions.Should().ContainSingle(c => c.ChangeId == AddedChangeId);
        Item().Answers.ContactName.Should().BeNull();
    }

    // Review F10: a BES file sent by a refused save and deleted since has no copy left to put back, which is reported.
    [Fact]
    public async Task QueryClosedByDetermination_WhenASentBesFileWasDeletedSince_LogsAWarning()
    {
        await SeedQueried();
        await AddFile("new-file", "new.pdf");
        LoseTheSaveToAnotherTabThat(item => item.BesEvidence!.BesEvidenceUploads.Clear());
        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var logs = new CapturingLoggerFactory();
        using var client = _factory
            .WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services => services.AddSingleton<ILoggerFactory>(logs))
            )
            .CreateClient();

        var response = await client.PostAsJsonAsync(
            StatusUrl(_workItemId),
            new { toStateId = "awaiting-decision", actionId = "close-query-for-determination", occurredAt = DateTime.UtcNow.AddMinutes(1) },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(ChangeItemStatus.DulyMade);
        var warning = logs.Entries.Should().ContainSingle(e => e.LogLevel == LogLevel.Warning && e.Message.Contains("new-file")).Subject;
        warning.Message.Should().Contain($"workItemId={_workItemId}");
    }
}
