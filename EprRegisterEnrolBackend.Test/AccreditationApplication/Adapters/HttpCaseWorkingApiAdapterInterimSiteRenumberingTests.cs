using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Adapters;

/// <summary>
/// RA-872: ManagementBe is asked to renumber the interim sites its work items hold
/// (<c>PUT /work-items/interim-site-numbers</c>), and its answer says, for each work item, whether it settled.
/// </summary>
public sealed class HttpCaseWorkingApiAdapterInterimSiteRenumberingTests
{
    private const string Url = "http://management-be";
    private static readonly Guid First = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01");
    private static readonly Guid Second = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a02");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly CaseManagementInterimSiteRenumbering Renumbering = new(
        "The domain model migration renumbered the interim site",
        "Domain model migration",
        "6512a0f0c0ffee00000000aa",
        [
            new CaseManagementInterimSiteWorkItem(First, [new CaseManagementInterimSite("2", "SN-0101", "003")]),
            new CaseManagementInterimSiteWorkItem(Second, [new CaseManagementInterimSite("5", "SN-0101", "003")]),
        ]
    );

    private static object Outcomes(params (Guid Id, string Outcome)[] items) =>
        items.Select(i => new { workItemId = i.Id, outcome = i.Outcome }).ToArray();

    private static HttpCaseWorkingApiAdapter AdapterFor(HttpMessageHandler handler, string url = Url)
    {
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("DefaultClient").Returns(new HttpClient(handler));
        return new HttpCaseWorkingApiAdapter(
            httpClientFactory,
            Options.Create(new CaseWorkingApiConfig { Url = url, ClientId = "operator-backend" }),
            EnabledNullLogger<HttpCaseWorkingApiAdapter>.Instance
        );
    }

    [Fact]
    public async Task RenumberInterimSitesAsync_PutsTheRenumbering_OnBehalfOfTheMigration()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, new { workItems = Outcomes((First, "updated"), (Second, "unchanged")) });

        await AdapterFor(handler).RenumberInterimSitesAsync(Renumbering, Ct);

        handler.Method.Should().Be(HttpMethod.Put);
        handler.Uri.Should().Be($"{Url}/work-items/interim-site-numbers");
        handler.Headers["x-cdp-user-id"].Should().Be(HttpCaseWorkingApiAdapter.MigrationUserId);
        handler.Headers["x-cdp-user-name"].Should().Be(HttpCaseWorkingApiAdapter.MigrationUserName);
        handler.Body!.ToJsonString().Should().Be(
            JsonNode.Parse(
                """
                {"reason":"The domain model migration renumbered the interim site","source":"Domain model migration","requestId":"6512a0f0c0ffee00000000aa","workItems":[
                {"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"2","fromSiteNumber":"SN-0101","toSiteNumber":"003"}]},
                {"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a02","sites":[{"siteId":"5","fromSiteNumber":"SN-0101","toSiteNumber":"003"}]}]}
                """
            )!.ToJsonString()
        );
    }

    [Fact]
    public async Task RenumberInterimSitesAsync_IsSettled_WhenManagementBeAnswers200()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, new { workItems = Outcomes((First, "updated"), (Second, "skipped-closed")) });

        var result = await AdapterFor(handler).RenumberInterimSitesAsync(Renumbering, Ct);

        result.Reached.Should().BeTrue();
        result.Settled.Should().BeTrue();
        result.Outcomes.Select(o => (o.WorkItemId, o.Outcome)).Should().Equal((First, "updated"), (Second, "skipped-closed"));
    }

    [Fact]
    public async Task RenumberInterimSitesAsync_ReadsTheSitesAWorkItemDoesNotHold()
    {
        var handler = new RecordingHandler(
            HttpStatusCode.OK,
            new
            {
                workItems = new object[]
                {
                    new { workItemId = First, outcome = "updated", notHeldSiteIds = new[] { "9", "10" } },
                    new { workItemId = Second, outcome = "unchanged" },
                },
            }
        );

        var result = await AdapterFor(handler).RenumberInterimSitesAsync(Renumbering, Ct);

        result.Settled.Should().BeTrue();
        result.Outcomes[0].NotHeldSiteIds.Should().Equal("9", "10");
        result.Outcomes[1].NotHeldSiteIds.Should().BeEmpty();
    }

    [Fact]
    public async Task RenumberInterimSitesAsync_IsReachedButNotSettled_WhenManagementBeAnswers409()
    {
        var handler = new RecordingHandler(
            HttpStatusCode.Conflict,
            new { errorCode = "interim-site-renumbering-not-settled", workItems = Outcomes((First, "updated"), (Second, "conflict")) }
        );

        var result = await AdapterFor(handler).RenumberInterimSitesAsync(Renumbering, Ct);

        result.Reached.Should().BeTrue();
        result.Settled.Should().BeFalse();
        result.Outcomes.Select(o => (o.WorkItemId, o.Outcome)).Should().Contain((Second, "conflict"));
    }

    [Fact]
    public async Task RenumberInterimSitesAsync_IsNotReached_WhenManagementBeFails()
    {
        var result = await AdapterFor(new RecordingHandler(HttpStatusCode.InternalServerError, new { }))
            .RenumberInterimSitesAsync(Renumbering, Ct);

        result.Reached.Should().BeFalse();
        result.Detail.Should().Contain("500");
    }

    [Fact]
    public async Task RenumberInterimSitesAsync_IsNotReached_WhenAnAnswerHasNoOutcomes()
    {
        var result = await AdapterFor(new RecordingHandler(HttpStatusCode.OK, new { unexpected = true }))
            .RenumberInterimSitesAsync(Renumbering, Ct);

        result.Reached.Should().BeFalse();
    }

    [Fact]
    public async Task RenumberInterimSitesAsync_IsNotReached_WhenManagementBeCannotBeReached()
    {
        var result = await AdapterFor(new ThrowingHandler()).RenumberInterimSitesAsync(Renumbering, Ct);

        result.Reached.Should().BeFalse();
    }

    [Fact]
    public async Task RenumberInterimSitesAsync_IsNotReached_WhenNoUrlIsConfigured()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, new { });

        var result = await AdapterFor(handler, url: "").RenumberInterimSitesAsync(Renumbering, Ct);

        result.Reached.Should().BeFalse();
        handler.Uri.Should().BeNull();
    }

    private sealed class RecordingHandler(HttpStatusCode status, object body) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public string? Uri { get; private set; }
        public Dictionary<string, string> Headers { get; } = [];
        public JsonNode? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Uri = request.RequestUri!.ToString();
            foreach (var header in request.Headers)
            {
                Headers[header.Key] = string.Join(",", header.Value);
            }
            Body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(status) { Content = JsonContent.Create(body) };
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Connection refused");
    }
}
