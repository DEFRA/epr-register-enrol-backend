using System.Net;
using System.Text.Json.Nodes;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationApplication.Adapters;

// RA-720: once GOV.UK Pay confirms a card payment, each work item it covers is told through ManagementBe's
// POST /work-items/{id}/card-payment. A failure is reported, never thrown: Retry for the next read to try again,
// Rejected for a 400, which won't change on a retry.
public sealed class CaseWorkingCardPaymentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Guid WorkItemId = Guid.Parse("2f1c8d0a-5e4b-4c39-8a71-0d6b9e3f4a12");

    private static readonly CardPaymentNotice Notice = new(
        32800,
        65600,
        "PR/PK/EXP/50019",
        new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
        "govpay123"
    );

    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public JsonNode? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Request = request;
            Body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            return respond();
        }
    }

    private static HttpCaseWorkingApiAdapter Adapter(
        HttpMessageHandler handler,
        string url = "http://management-be/",
        ILogger<HttpCaseWorkingApiAdapter>? logger = null
    )
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("DefaultClient").Returns(new HttpClient(handler));
        return new HttpCaseWorkingApiAdapter(
            factory,
            Options.Create(new CaseWorkingApiConfig { Url = url, ClientId = "operator-backend" }),
            logger ?? EnabledNullLogger<HttpCaseWorkingApiAdapter>.Instance
        );
    }

    [Fact]
    public async Task Posts_the_card_payment_to_the_work_item()
    {
        var handler = new Handler(() => new HttpResponseMessage(HttpStatusCode.OK));

        var told = await Adapter(handler).RecordCardPaymentAsync(WorkItemId, Notice, Ct);

        told.Should().Be(CardPaymentNoticeResult.Recorded);
        handler.Request!.Method.Should().Be(HttpMethod.Post);
        handler.Request.RequestUri!.ToString().Should().Be($"http://management-be/work-items/{WorkItemId}/card-payment");
        handler.Body!["amountPence"]!.GetValue<int>().Should().Be(32800);
        handler.Body["totalPaidPence"]!.GetValue<int>().Should().Be(65600);
        handler.Body["paymentReference"]!.GetValue<string>().Should().Be("PR/PK/EXP/50019");
        handler.Body["govUkPayPaymentId"]!.GetValue<string>().Should().Be("govpay123");
        handler.Body["paidAt"]!.GetValue<DateTime>().Should().Be(Notice.PaidAt);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Reports_a_refusal_that_may_pass_later_as_retry_at_warning(HttpStatusCode status)
    {
        var handler = new Handler(() => new HttpResponseMessage(status) { Content = new StringContent("{\"detail\":\"no\"}") });
        var logger = new CapturingLogger<HttpCaseWorkingApiAdapter>();

        (await Adapter(handler, logger: logger).RecordCardPaymentAsync(WorkItemId, Notice, Ct))
            .Should().Be(CardPaymentNoticeResult.Retry);
        logger.Entries.Should().ContainSingle().Which.LogLevel.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task Reports_a_bad_request_as_rejected()
    {
        var handler = new Handler(() =>
            new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"detail\":\"amount\"}") }
        );
        var logger = new CapturingLogger<HttpCaseWorkingApiAdapter>();

        (await Adapter(handler, logger: logger).RecordCardPaymentAsync(WorkItemId, Notice, Ct))
            .Should().Be(CardPaymentNoticeResult.Rejected);
        // The caller logs the Error, once, as it stops trying.
        logger.Entries.Should().ContainSingle().Which.LogLevel.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task Reports_ManagementBe_being_unreachable_as_not_told()
    {
        var handler = new Handler(() => throw new HttpRequestException("down"));

        (await Adapter(handler).RecordCardPaymentAsync(WorkItemId, Notice, Ct)).Should().Be(CardPaymentNoticeResult.Retry);
    }

    [Fact]
    public async Task Tells_nothing_without_a_ManagementBe_url()
    {
        var handler = new Handler(() => new HttpResponseMessage(HttpStatusCode.OK));

        (await Adapter(handler, url: " ").RecordCardPaymentAsync(WorkItemId, Notice, Ct))
            .Should().Be(CardPaymentNoticeResult.Retry);
        handler.Request.Should().BeNull();
    }

    [Fact]
    public async Task The_stub_always_says_told()
    {
        var stub = new StubCaseWorkingApiAdapter(EnabledNullLogger<StubCaseWorkingApiAdapter>.Instance);

        (await stub.RecordCardPaymentAsync(WorkItemId, Notice, Ct)).Should().Be(CardPaymentNoticeResult.Recorded);
    }
}
