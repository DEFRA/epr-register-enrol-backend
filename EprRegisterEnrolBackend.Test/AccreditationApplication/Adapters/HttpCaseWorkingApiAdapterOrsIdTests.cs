using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.OrsIdAlignment;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Adapters;

/// <summary>
/// RA-867: ManagementBe is asked to correct the ORS IDs its work items hold (<c>PUT /work-items/ors-ids</c>) on behalf
/// of the user, and its answer says whether it applied them and which work items it changed.
/// </summary>
public sealed class HttpCaseWorkingApiAdapterOrsIdTests
{
    private const string Url = "http://management-be";
    private static readonly Guid First = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01");
    private static readonly Guid Second = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a02");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly CaseManagementOrsIdCorrection Correction = new(
        "Admin data correction",
        "Re/Ex admin",
        [
            new CaseManagementOrsIdWorkItem(First, [new CaseManagementOrsIdSite("7", "007", "003")]),
            new CaseManagementOrsIdWorkItem(Second, [new CaseManagementOrsIdSite("1", "002", "001")]),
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
    public async Task CorrectOrsIdsAsync_PutsTheCorrection_OnBehalfOfTheUser()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, new { workItems = Outcomes((First, "updated"), (Second, "unchanged")) });

        await AdapterFor(handler).CorrectOrsIdsAsync(Correction, "alice-1", "Alice Example", Ct);

        handler.Method.Should().Be(HttpMethod.Put);
        handler.Uri.Should().Be($"{Url}/work-items/ors-ids");
        handler.Headers["x-cdp-user-id"].Should().Be("alice-1");
        handler.Headers["x-cdp-user-name"].Should().Be("Alice Example");
        handler.Body!.ToJsonString().Should().Be(
            JsonNode.Parse(
                """
                {"reason":"Admin data correction","source":"Re/Ex admin","workItems":[
                {"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"7","fromOrsId":"007","toOrsId":"003"}]},
                {"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a02","sites":[{"siteId":"1","fromOrsId":"002","toOrsId":"001"}]}]}
                """
            )!.ToJsonString()
        );
    }

    [Fact]
    public async Task CorrectOrsIdsAsync_IsApplied_WithTheWorkItemsItUpdated_WhenManagementBeAnswers200()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, new { workItems = Outcomes((First, "updated"), (Second, "unchanged")) });

        var result = await AdapterFor(handler).CorrectOrsIdsAsync(Correction, "alice-1", null, Ct);

        result.Applied.Should().BeTrue();
        result.UpdatedWorkItemIds.Should().Equal(First);
    }

    [Fact]
    public async Task CorrectOrsIdsAsync_IsNotApplied_ButSaysWhatWasUpdated_WhenManagementBeRefuses()
    {
        var handler = new RecordingHandler(
            HttpStatusCode.Conflict,
            new { errorCode = "ors-id-correction-refused", workItems = Outcomes((First, "updated"), (Second, "conflict")) }
        );

        var result = await AdapterFor(handler).CorrectOrsIdsAsync(Correction, "alice-1", null, Ct);

        result.Applied.Should().BeFalse();
        result.UpdatedWorkItemIds.Should().Equal(First);
        result.Detail.Should().Contain("409");
    }

    [Fact]
    public async Task CorrectOrsIdsAsync_IsNotApplied_WhenManagementBeFails()
    {
        var result = await AdapterFor(new RecordingHandler(HttpStatusCode.InternalServerError, new { })).CorrectOrsIdsAsync(Correction, "alice-1", null, Ct);

        result.Applied.Should().BeFalse();
        result.UpdatedWorkItemIds.Should().BeEmpty();
    }

    [Fact]
    public async Task CorrectOrsIdsAsync_IsNotApplied_WhenManagementBeCannotBeReached()
    {
        var result = await AdapterFor(new ThrowingHandler()).CorrectOrsIdsAsync(Correction, "alice-1", null, Ct);

        result.Applied.Should().BeFalse();
    }

    [Fact]
    public async Task CorrectOrsIdsAsync_IsNotApplied_WhenNoUrlIsConfigured()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, new { });

        var result = await AdapterFor(handler, url: "").CorrectOrsIdsAsync(Correction, "alice-1", null, Ct);

        result.Applied.Should().BeFalse();
        handler.Uri.Should().BeNull();
    }

    [Fact]
    public void Reversed_SwapsFromAndTo_ForTheNamedWorkItemsOnly()
    {
        var reversed = Correction.Reversed([First]);

        reversed.WorkItems.Should().ContainSingle().Which.Sites.Should().Equal(new CaseManagementOrsIdSite("7", "003", "007"));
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
