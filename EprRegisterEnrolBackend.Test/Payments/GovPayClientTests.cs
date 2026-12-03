using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using EprRegisterEnrolBackend.Payments;
using FluentAssertions;
using Microsoft.Extensions.Options;

namespace EprRegisterEnrolBackend.Test.Payments;

// RA-719: the GOV.UK Pay public API client: what it sends, how it authenticates, and how it reads the answer.
public class GovPayClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Request = request;
            RequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static GovPayClient Client(Handler handler, string apiKey = "test-key") =>
        new(
            new HttpClient(handler),
            Options.Create(new GovPayConfig { BaseUrl = "https://pay.example/", ApiKey = apiKey })
        );

    [Fact]
    public async Task Creates_a_payment_with_the_amount_reference_description_and_return_url()
    {
        var handler = new Handler(
            HttpStatusCode.Created,
            """{"payment_id":"abc","amount":32800,"created_date":"2026-12-01T10:00:00.000Z","state":{"status":"created","finished":false},"_links":{"next_url":{"href":"https://card.example/next"}}}"""
        );

        var response = await Client(handler).CreatePaymentAsync(32800, "PR/PK/EXP/1", "Charges", "https://return", "cy", Ct);

        handler.Request!.Method.Should().Be(HttpMethod.Post);
        handler.Request.RequestUri!.ToString().Should().Be("https://pay.example/v1/payments");
        handler.Request.Headers.Authorization!.ToString().Should().Be("Bearer test-key");
        var sent = JsonNode.Parse(handler.RequestBody!)!;
        sent["amount"]!.GetValue<int>().Should().Be(32800);
        sent["reference"]!.GetValue<string>().Should().Be("PR/PK/EXP/1");
        sent["return_url"]!.GetValue<string>().Should().Be("https://return");
        sent["language"]!.GetValue<string>().Should().Be("cy");

        response.IsSuccess.Should().BeTrue();
        response.PaymentId.Should().Be("abc");
        response.NextUrl.Should().Be("https://card.example/next");
        response.Status.Should().Be("created");
        response.Finished.Should().BeFalse();
        response.Amount.Should().Be(32800);
        response.CreatedDate.Should().Be(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task Reads_a_payments_state_code_message_and_wallet()
    {
        var handler = new Handler(
            HttpStatusCode.OK,
            """{"payment_id":"a/b","state":{"status":"failed","finished":true,"code":"P0010","message":"Payment method rejected"},"wallet_type":"APPLE_PAY"}"""
        );

        var response = await Client(handler).GetPaymentAsync("a/b", Ct);

        handler.Request!.RequestUri!.AbsolutePath.Should().Be("/v1/payments/a%2Fb");
        response.Status.Should().Be("failed");
        response.Finished.Should().BeTrue();
        response.Code.Should().Be("P0010");
        response.Message.Should().Be("Payment method rejected");
        response.WalletType.Should().Be("APPLE_PAY");
        response.NextUrl.Should().BeNull();
        response.CreatedDate.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("[1,2]")]
    public async Task Answers_an_empty_body_for_a_response_with_no_object(string body)
    {
        var response = await Client(new Handler(HttpStatusCode.BadGateway, body)).GetPaymentAsync("x", Ct);

        response.IsSuccess.Should().BeFalse();
        response.HttpStatus.Should().Be(502);
        response.Body.Count.Should().Be(0);
    }

    [Fact]
    public async Task Treats_a_body_that_is_not_JSON_as_GOV_UK_Pay_being_unavailable()
    {
        var act = () =>
            Client(new Handler(HttpStatusCode.BadGateway, "<html><body>Bad gateway</body></html>")).GetPaymentAsync("x", Ct);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }

    [Fact]
    public async Task Refuses_to_call_GOV_UK_Pay_without_an_API_key()
    {
        var act = () => Client(new Handler(HttpStatusCode.OK, "{}"), apiKey: " ").GetPaymentAsync("x", Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*GOV_PAY__API_KEY*");
    }
}
