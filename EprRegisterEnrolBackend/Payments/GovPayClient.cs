using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace EprRegisterEnrolBackend.Payments;

/// <summary>A GOV.UK Pay response: its HTTP status and body. Not redacted; redact before storing.</summary>
public sealed record GovPayResponse(int HttpStatus, JsonObject Body)
{
    private const string State = "state";

    public bool IsSuccess => HttpStatus is >= 200 and < 300;

    public string? PaymentId => Body["payment_id"]?.GetValue<string>();
    public string? NextUrl => Body["_links"]?["next_url"]?["href"]?.GetValue<string>();
    public string? Status => Body[State]?["status"]?.GetValue<string>();
    public bool Finished => Body[State]?["finished"]?.GetValue<bool>() ?? false;
    public string? Code => Body[State]?["code"]?.GetValue<string>();
    public string? Message => Body[State]?["message"]?.GetValue<string>();

    /// <summary>The code of an error GOV.UK Pay answered with (P0501, say), not the payment's own state code.</summary>
    public string? ErrorCode => Body["code"]?.GetValue<string>();

    public int? Amount => Body["amount"]?.GetValue<int>();
    public string? WalletType => Body["wallet_type"]?.GetValue<string>();

    /// <summary>When GOV.UK Pay sent the payment for capture: the time the money was taken.</summary>
    public DateTime? CapturedAt =>
        Body["settlement_summary"]?["capture_submit_time"]?.GetValue<string>() is { } s
        && DateTime.TryParse(
            s,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var d
        )
            ? d
            : null;

    public DateTime? CreatedDate =>
        Body["created_date"]?.GetValue<string>() is { } s && DateTime.TryParse(
            s,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var d
        )
            ? d
            : null;
}

/// <summary>
/// RA-719: a payment to create in GOV.UK Pay. <see cref="Language"/> is GOV.UK Pay's page language, en or cy.
/// </summary>
public sealed record NewGovPayPayment(
    int AmountPence,
    string Reference,
    string Description,
    string ReturnUrl,
    string Language
);

public interface IGovPayClient
{
    /// <summary>POST /v1/payments, in the GOV.UK Pay service of the agency whose code is <paramref name="service"/>.</summary>
    Task<GovPayResponse> CreatePaymentAsync(string service, NewGovPayPayment payment, CancellationToken ct);

    /// <summary>GET /v1/payments/{paymentId}, from the GOV.UK Pay service that took the payment.</summary>
    Task<GovPayResponse> GetPaymentAsync(string service, string paymentId, CancellationToken ct);

    /// <summary>
    /// RA-920: POST /v1/payments/{paymentId}/cancel, 204 when cancelled. A payment past the point it can be cancelled
    /// is answered 400 (P0501) or 409 (P0502), not thrown, so the caller can read how it stands.
    /// </summary>
    Task<GovPayResponse> CancelPaymentAsync(string service, string paymentId, CancellationToken ct);
}

/// <summary>RA-719: GOV.UK Pay's public API. RA-860: authenticated with the API key of the agency's service.</summary>
public class GovPayClient(HttpClient http, IOptions<GovPayConfig> options) : IGovPayClient
{
    private readonly GovPayConfig _config = options.Value;

    public Task<GovPayResponse> CreatePaymentAsync(string service, NewGovPayPayment payment, CancellationToken ct) =>
        SendAsync(
            service,
            HttpMethod.Post,
            "v1/payments",
            JsonContent.Create(
                new
                {
                    amount = payment.AmountPence,
                    reference = payment.Reference,
                    description = payment.Description,
                    return_url = payment.ReturnUrl,
                    language = payment.Language,
                }
            ),
            ct
        );

    public Task<GovPayResponse> GetPaymentAsync(string service, string paymentId, CancellationToken ct) =>
        SendAsync(service, HttpMethod.Get, $"v1/payments/{Uri.EscapeDataString(paymentId)}", null, ct);

    public Task<GovPayResponse> CancelPaymentAsync(string service, string paymentId, CancellationToken ct) =>
        SendAsync(service, HttpMethod.Post, $"v1/payments/{Uri.EscapeDataString(paymentId)}/cancel", null, ct);

    private async Task<GovPayResponse> SendAsync(
        string service,
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken ct
    )
    {
        var apiKey = _config.ApiKeyFor(service) ?? throw new GovPayNotConfiguredException(service);

        using var request = new HttpRequestMessage(method, new Uri(new Uri(_config.BaseUrl.TrimEnd('/') + "/"), path))
        {
            Content = content,
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(text))
            return new GovPayResponse((int)response.StatusCode, new JsonObject());
        try
        {
            return new GovPayResponse((int)response.StatusCode, JsonNode.Parse(text) as JsonObject ?? new JsonObject());
        }
        catch (JsonException ex)
        {
            // An HTML error page from GOV.UK Pay or a proxy in front of it: an upstream failure, as an unreachable
            // GOV.UK Pay is, so callers fall back the same way.
            throw new HttpRequestException(
                $"GOV.UK Pay answered HTTP {(int)response.StatusCode} with a body that isn't JSON",
                ex,
                response.StatusCode
            );
        }
    }
}
