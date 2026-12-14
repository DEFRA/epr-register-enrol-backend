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

// RA-856: the regulator's query on an update of an approved ORS and the operator's response to it. Org 50019's
// accreditation (DevExporterAccreditationSeedService), whose ORS 901914 (Rotterdam) has an interim site. The update
// proposes a new name and contact; the response is kept beside that proposal, not over it, and is folded into it only
// when the update is granted.
public sealed class QueriedUpdateItemEndpointsTests : IDisposable
{
    private const int Year = 2026;
    private const int SiteId = 901914;
    private static readonly string Org = DevExporterOrg.InYearChange.OrganisationId;
    private static readonly string AppId = DevExporterAccreditationSeedService
        .ApplicationIdFor(DevExporterOrg.InYearChange, Year)
        .ToString();
    private static readonly string Base = $"/api/v1/accreditation-changes/{Org}/{AppId}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly AccreditationChangeTestFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _workItemId = Guid.NewGuid();
    private readonly AccreditationApplicationModel _accreditation;

    public QueriedUpdateItemEndpointsTests()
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
            .Returns(new ResumeFromQueryResult(true));
        _client = _factory.CreateClient();
        SeedRequest();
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

    private void SeedRequest()
    {
        var current = OverseasSiteDetails.From(Site);
        _factory.FakeChangeRequests.Seed(
            new AccreditationChangeRequest
            {
                OrganisationId = Org,
                ApplicationId = AppId,
                RegistrationId = DevExporterOrg.InYearChange.RegistrationId.ToString(),
                MaterialType = MaterialType.Plastic,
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
                        OrsId = "009",
                        SiteName = "Rotterdam",
                        Status = ChangeItemStatus.Submitted,
                        CaseManagementWorkItemId = _workItemId,
                        Previous = current,
                        Proposed = current with { SiteName = "Rotterdam Renamed", ContactName = "New Contact" },
                    },
                ],
            }
        );
    }

    private async Task<JsonElement> Queried()
    {
        var response = await _client.PostAsJsonAsync(
            "/" + QueriedItemEndpoints.QueryRoute.Replace("{workItemId}", _workItemId.ToString()),
            new { note = "Please confirm the new contact." },
            Ct
        );
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private JsonElement ItemIn(JsonElement view) =>
        view.GetProperty("sites").EnumerateArray().Single(s => s.GetProperty("itemId").GetGuid() == Item().ItemId);

    [Fact]
    public async Task AnUpdateIsQueried_AndItsQueryOffersTheSameFieldsAsAnAddOrs()
    {
        await Queried();

        Item().Status.Should().Be(ChangeItemStatus.Queried);
        var patched = await _client.PatchAsJsonAsync(ItemUrl("answers"), new { contactEmail = "new@example.com" }, Ct);
        patched.StatusCode.Should().Be(HttpStatusCode.OK);
        ItemIn(await patched.Content.ReadFromJsonAsync<JsonElement>(Ct))
            .GetProperty("query")
            .GetProperty("editableFields")
            .EnumerateArray()
            .Select(f => f.GetString())
            .Should()
            .Contain(["siteName", "contactEmail", "rejectedLoadsArrangements", "besEvidence"]);
    }

    [Fact]
    public async Task AnAnswer_IsKeptBesideTheProposal_AndShownOverIt()
    {
        await Queried();

        var patched = await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Rotterdam Corrected" }, Ct);

        patched.StatusCode.Should().Be(HttpStatusCode.OK);
        var site = ItemIn(await patched.Content.ReadFromJsonAsync<JsonElement>(Ct));
        site.GetProperty("effective").GetProperty("siteName").GetString().Should().Be("Rotterdam Corrected");
        // What the update proposed is as submitted, and still shown.
        site.GetProperty("proposed").GetProperty("siteName").GetString().Should().Be("Rotterdam Renamed");
        Item().Answers.SiteName.Should().Be("Rotterdam Corrected");
        Item().Proposed!.SiteName.Should().Be("Rotterdam Renamed");
    }

    [Fact]
    public async Task WithNoAnswer_TheEffectiveValuesAreWhatTheUpdateProposes()
    {
        await Queried();

        var patched = await _client.PatchAsJsonAsync(ItemUrl("answers"), new { contactEmail = "new@example.com" }, Ct);

        var effective = ItemIn(await patched.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("effective");
        effective.GetProperty("siteName").GetString().Should().Be("Rotterdam Renamed");
        effective.GetProperty("contactName").GetString().Should().Be("New Contact");
    }

    [Fact]
    public async Task AnAnswerThatIsWhatTheUpdateProposes_IsNotAnAnswer()
    {
        await Queried();

        (await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Rotterdam Renamed" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        Item().Answers.SiteName.Should().BeNull();
    }

    [Fact]
    public async Task AnAnswerToAnInterimSiteTheUpdateDoesNotChange_IsKept()
    {
        await Queried();
        var interim = Site.InterimSites.First(s => s.RemovedAt is null);

        var patched = await _client.PatchAsJsonAsync(
            ItemUrl($"interim-sites/{interim.SiteId}/answers"),
            new { contactName = "Interim Answer" },
            Ct
        );

        patched.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Answers.InterimSites.Single().ContactName.Should().Be("Interim Answer");
        Item().InterimSiteChanges.Should().BeEmpty("the answer is folded into a change only when the update is granted");
    }

    [Theory]
    [InlineData("country", "\"Spain\"")]
    [InlineData("coordinates", "\"1, 2\"")]
    [InlineData("operationCodes", "[\"R4\"]")]
    public async Task ALockedField_Returns422(string field, string json)
    {
        await Queried();

        var response = await _client.PatchAsync(
            ItemUrl("answers"),
            new StringContent($"{{\"{field}\":{json}}}", System.Text.Encoding.UTF8, "application/json"),
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task Resubmit_SendsTheChangedFieldsAsTheResponse_AndMarksTheItemUpdated()
    {
        await Queried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Rotterdam Corrected" }, Ct);

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Status.Should().Be(ChangeItemStatus.Updated);
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Is<ChangeRequestSite>(s => s.ChangeType == AccreditationChangeRequest.UpdateOverseasSiteChangeType),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Is<ChangeRequestQueryResponse>(r => r.Site.Count == 1 && r.Site["siteName"] == "Rotterdam Corrected"),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Resubmit_WithNothingChanged_Returns422()
    {
        await Queried();

        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct))
            .StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task Resubmit_LeavesWhatTheUpdateProposedAsSubmitted()
    {
        await Queried();
        await _client.PatchAsJsonAsync(ItemUrl("answers"), new { siteName = "Rotterdam Corrected" }, Ct);
        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        Item().Answers.SiteName.Should().Be("Rotterdam Corrected");
        // The proposal is untouched by the resubmit.
        Item().Proposed!.SiteName.Should().Be("Rotterdam Renamed");
    }
}
