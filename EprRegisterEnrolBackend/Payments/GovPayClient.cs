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

public interface IGovPayClient
{
    /// <summary>POST /v1/payments. <paramref name="language"/> is GOV.UK Pay's page language, en or cy.</summary>
    Task<GovPayResponse> CreatePaymentAsync(
        int amountPence,
        string reference,
        string description,
        string returnUrl,
        string language,
        CancellationToken ct
    );

    /// <summary>GET /v1/payments/{paymentId}.</summary>
    Task<GovPayResponse> GetPaymentAsync(string paymentId, CancellationToken ct);
}

/// <summary>RA-719: GOV.UK Pay's public API, authenticated with the account's API key.</summary>
public class GovPayClient(HttpClient http, IOptions<GovPayConfig> options) : IGovPayClient
{
    private readonly GovPayConfig _config = options.Value;

    public Task<GovPayResponse> CreatePaymentAsync(
        int amountPence,
        string reference,
        string description,
        string returnUrl,
        string language,
        CancellationToken ct
    ) =>
        SendAsync(
            HttpMethod.Post,
            "v1/payments",
            JsonContent.Create(
                new
                {
                    amount = amountPence,
                    reference,
                    description,
                    return_url = returnUrl,
                    language,
                }
            ),
            ct
        );

    public Task<GovPayResponse> GetPaymentAsync(string paymentId, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, $"v1/payments/{Uri.EscapeDataString(paymentId)}", null, ct);

    private async Task<GovPayResponse> SendAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken ct
    )
    {
        if (string.IsNullOrWhiteSpace(_config.ApiKey))
            throw new InvalidOperationException("GOV.UK Pay is not configured: GOV_PAY__API_KEY is not set.");

        using var request = new HttpRequestMessage(method, new Uri(new Uri(_config.BaseUrl.TrimEnd('/') + "/"), path))
        {
            Content = content,
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.ApiKey);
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
