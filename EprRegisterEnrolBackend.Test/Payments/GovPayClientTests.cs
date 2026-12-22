using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using EprRegisterEnrolBackend.Payments;
using FluentAssertions;
using Microsoft.Extensions.Options;

namespace EprRegisterEnrolBackend.Test.Payments;

// RA-719: the GOV.UK Pay public API client: what it sends, how it authenticates, and how it reads the answer.
// RA-860: each agency's GOV.UK Pay service has its own API key.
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

    private static GovPayClient Client(Handler handler, string eaKey = "ea-key", string nrwKey = "nrw-key") =>
        new(
            new HttpClient(handler),
            Options.Create(
                new GovPayConfig
                {
                    BaseUrl = "https://pay.example/",
                    ApiKeys = new Dictionary<string, string> { ["EA"] = eaKey, ["NRW"] = nrwKey },
                }
            )
        );

    private static Handler Ok() => new(HttpStatusCode.OK, "{}");

    [Fact]
    public async Task Creates_a_payment_with_the_amount_reference_description_and_return_url()
    {
        var handler = new Handler(
            HttpStatusCode.Created,
            """{"payment_id":"abc","amount":32800,"created_date":"2026-12-01T10:00:00.000Z","state":{"status":"created","finished":false},"_links":{"next_url":{"href":"https://card.example/next"}}}"""
        );

        var response = await Client(handler).CreatePaymentAsync("EA", new NewGovPayPayment(32800, "PR/PK/EXP/1", "Charges", "https://return", "cy"), Ct);

        handler.Request!.Method.Should().Be(HttpMethod.Post);
        handler.Request.RequestUri!.ToString().Should().Be("https://pay.example/v1/payments");
        handler.Request.Headers.Authorization!.ToString().Should().Be("Bearer ea-key");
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

        var response = await Client(handler).GetPaymentAsync("EA", "a/b", Ct);

        handler.Request!.RequestUri!.AbsolutePath.Should().Be("/v1/payments/a%2Fb");
        response.Status.Should().Be("failed");
        response.Finished.Should().BeTrue();
        response.Code.Should().Be("P0010");
        response.Message.Should().Be("Payment method rejected");
        response.WalletType.Should().Be("APPLE_PAY");
        response.NextUrl.Should().BeNull();
        response.CreatedDate.Should().BeNull();
    }

    // RA-920: an unfinished attempt is cancelled before a new one is started. GOV.UK Pay answers 204 with no body.
    [Fact]
    public async Task Cancels_a_payment_in_the_agencys_own_service()
    {
        var handler = new Handler(HttpStatusCode.NoContent, "");

        var response = await Client(handler).CancelPaymentAsync("NRW", "a/b", Ct);

        handler.Request!.Method.Should().Be(HttpMethod.Post);
        handler.Request.RequestUri!.AbsolutePath.Should().Be("/v1/payments/a%2Fb/cancel");
        handler.Request.Headers.Authorization!.ToString().Should().Be("Bearer nrw-key");
        response.IsSuccess.Should().BeTrue();
        response.HttpStatus.Should().Be(204);
    }

    // A payment past the point it can be cancelled (P0501, P0502) is answered, not thrown: the caller reads its state.
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "P0501")]
    [InlineData(HttpStatusCode.Conflict, "P0502")]
    public async Task Answers_GOV_UK_Pays_refusal_to_cancel(HttpStatusCode status, string code)
    {
        var handler = new Handler(status, $$"""{"code":"{{code}}","description":"Cancellation of payment failed"}""");

        var response = await Client(handler).CancelPaymentAsync("EA", "x", Ct);

        response.IsSuccess.Should().BeFalse();
        response.HttpStatus.Should().Be((int)status);
        response.ErrorCode.Should().Be(code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[1,2]")]
    public async Task Answers_an_empty_body_for_a_response_with_no_object(string body)
    {
        var response = await Client(new Handler(HttpStatusCode.BadGateway, body)).GetPaymentAsync("EA", "x", Ct);

        response.IsSuccess.Should().BeFalse();
        response.HttpStatus.Should().Be(502);
        response.Body.Count.Should().Be(0);
    }

    [Fact]
    public async Task Treats_a_body_that_is_not_JSON_as_GOV_UK_Pay_being_unavailable()
    {
        var act = () =>
            Client(new Handler(HttpStatusCode.BadGateway, "<html><body>Bad gateway</body></html>")).GetPaymentAsync("EA", "x", Ct);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }

    [Theory]
    [InlineData("EA", "Bearer ea-key")]
    [InlineData("NRW", "Bearer nrw-key")]
    public async Task Creates_a_payment_with_the_agencys_own_key(string service, string authorization)
    {
        var handler = Ok();

        await Client(handler).CreatePaymentAsync(service, new NewGovPayPayment(32800, "PR/1", "Charges", "https://return", "en"), Ct);

        handler.Request!.Headers.Authorization!.ToString().Should().Be(authorization);
    }

    [Theory]
    [InlineData("EA", "Bearer ea-key")]
    [InlineData("NRW", "Bearer nrw-key")]
    public async Task Checks_a_payment_with_the_agencys_own_key(string service, string authorization)
    {
        var handler = Ok();

        await Client(handler).GetPaymentAsync(service, "x", Ct);

        handler.Request!.Headers.Authorization!.ToString().Should().Be(authorization);
    }

    [Theory]
    [InlineData("EA", "GOV_PAY__EA__API_KEY")]
    [InlineData("NRW", "GOV_PAY__NRW__API_KEY")]
    public async Task Refuses_to_call_GOV_UK_Pay_without_the_agencys_key(string service, string secret)
    {
        var handler = Ok();
        var client = service == "EA" ? Client(handler, eaKey: " ") : Client(handler, nrwKey: "");

        var act = () => client.GetPaymentAsync(service, "x", Ct);

        await act.Should().ThrowAsync<GovPayNotConfiguredException>().WithMessage($"*{secret}*");
        handler.Request.Should().BeNull();
    }
}
