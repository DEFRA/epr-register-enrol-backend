using System.Net;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.Test.AccreditationChanges;
using EprRegisterEnrolBackend.Utils.Http;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EprRegisterEnrolBackend.Test.Utils.Http;

// RA-720: the CDP trace header goes onto outgoing calls made while handling a request, and a call made outside one
// (the card payment follow-up) still goes, where ASP.NET's header propagation throws.
public sealed class TraceHeaderHandlerTests
{
    private const string Header = "x-cdp-request-id";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Recorder : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private static (HttpClient Client, Recorder Recorder) Client(HttpContext? context, string? traceHeader = Header)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [TraceHeaderHandler.ConfigKey] = traceHeader })
            .Build();
        var recorder = new Recorder();
        var handler = new TraceHeaderHandler(new HttpContextAccessor { HttpContext = context }, config)
        {
            InnerHandler = recorder,
        };
        return (new HttpClient(handler), recorder);
    }

    private static DefaultHttpContext RequestWith(string? traceId)
    {
        var context = new DefaultHttpContext();
        if (traceId is not null)
            context.Request.Headers[Header] = traceId;
        return context;
    }

    [Fact]
    public async Task Copies_the_trace_header_from_the_request_being_handled()
    {
        var (client, recorder) = Client(RequestWith("trace-123"));

        await client.GetAsync("http://management-be/work-items", Ct);

        recorder.Requests.Single().Headers.GetValues(Header).Should().Equal("trace-123");
    }

    [Fact]
    public async Task Sends_the_call_without_the_header_outside_a_request()
    {
        var (client, recorder) = Client(context: null);

        var response = await client.GetAsync("http://management-be/work-items", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        recorder.Requests.Single().Headers.Contains(Header).Should().BeFalse();
    }

    [Fact]
    public async Task Sends_the_call_without_the_header_when_the_request_has_none()
    {
        var (client, recorder) = Client(RequestWith(null));

        await client.GetAsync("http://management-be/work-items", Ct);

        recorder.Requests.Single().Headers.Contains(Header).Should().BeFalse();
    }

    [Fact]
    public async Task Copies_nothing_when_no_trace_header_is_configured()
    {
        var (client, recorder) = Client(RequestWith("trace-123"), traceHeader: null);

        await client.GetAsync("http://management-be/work-items", Ct);

        recorder.Requests.Single().Headers.Contains(Header).Should().BeFalse();
    }

    [Fact]
    public async Task Keeps_a_trace_header_the_caller_set_itself()
    {
        var (client, recorder) = Client(RequestWith("trace-123"));
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://management-be/work-items");
        request.Headers.Add(Header, "own-trace");

        await client.SendAsync(request, Ct);

        recorder.Requests.Single().Headers.GetValues(Header).Should().Equal("own-trace");
    }

    // The app's own wiring: the real Case Management adapter, called with no request in hand, as the follow-up does.
    [Fact]
    public async Task The_app_tells_Case_Management_about_a_card_payment_outside_a_request()
    {
        using var managementBe = new Recorder();
        using var factory = new AccreditationChangeTestFactory(caseManagement: managementBe);
        var adapter = factory.Services.GetRequiredService<ICaseWorkingApiAdapter>();
        var workItemId = Guid.NewGuid();

        var told = await adapter.RecordCardPaymentAsync(
            workItemId,
            new CardPaymentNotice(32800, 65600, "PR/PK/EXP/50038", DateTime.UtcNow, "govpay123"),
            Ct
        );

        told.Should().Be(CardPaymentNoticeResult.Recorded);
        managementBe
            .Requests.Single()
            .RequestUri!.ToString()
            .Should()
            .Be($"{AccreditationChangeTestFactory.CaseManagementUrl}/work-items/{workItemId}/card-payment");
    }

    // The app's own wiring: a call made while handling a request carries that request's trace header to Case Management.
    [Fact]
    public async Task The_app_passes_the_trace_header_to_Case_Management_within_a_request()
    {
        using var managementBe = new Recorder();
        using var factory = new AccreditationChangeTestFactory(caseManagement: managementBe);
        var adapter = factory.Services.GetRequiredService<ICaseWorkingApiAdapter>();
        factory.Services.GetRequiredService<IHttpContextAccessor>().HttpContext = RequestWith("trace-123");

        var told = await adapter.RecordCardPaymentAsync(
            Guid.NewGuid(),
            new CardPaymentNotice(32800, 65600, "PR/PK/EXP/50038", DateTime.UtcNow, "govpay123"),
            Ct
        );

        told.Should().Be(CardPaymentNoticeResult.Recorded);
        managementBe.Requests.Single().Headers.GetValues(Header).Should().Equal("trace-123");
    }
}
