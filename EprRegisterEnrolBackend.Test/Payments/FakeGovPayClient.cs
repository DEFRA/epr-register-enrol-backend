using System.Text.Json.Nodes;
using EprRegisterEnrolBackend.Payments;

namespace EprRegisterEnrolBackend.Test.Payments;

// GOV.UK Pay for endpoint tests: answers as the real API does, or fails as a test tells it to.
public sealed class FakeGovPayClient : IGovPayClient
{
    public const string NextUrl = "https://card.payments.service.gov.uk/secure/test";

    public List<(int Amount, string Reference, string Description, string ReturnUrl)> Created { get; } = [];

    /// <summary>The page language each created payment asked for, in order.</summary>
    public List<string> Languages { get; } = [];

    /// <summary>RA-860: the GOV.UK Pay service each create asked, in order, including any that threw.</summary>
    public List<string> CreatedIn { get; } = [];

    /// <summary>RA-860: the GOV.UK Pay service each status check asked, in order.</summary>
    public List<string> CheckedIn { get; } = [];

    /// <summary>RA-860: what a status check throws for one service only, as a service with no API key set does.</summary>
    public Dictionary<string, Exception> GetThrowsIn { get; } = [];

    // The state GET /v1/payments/{id} answers with, by GOV.UK Pay payment id; "created" when not set.
    public Dictionary<string, (string Status, string? Code, int? Amount)> States { get; } = [];

    /// <summary>When a successful payment says GOV.UK Pay captured it.</summary>
    public const string CapturedAt = "2026-11-30T23:50:12.000Z";

    public Exception? CreateThrows { get; set; }
    public int? CreateHttpStatus { get; set; }
    public Exception? GetThrows { get; set; }
    public int? GetHttpStatus { get; set; }

    /// <summary>An error GET /v1/payments/{id} answers with for one GOV.UK Pay payment id only.</summary>
    public Dictionary<string, int> GetHttpStatuses { get; } = [];

    /// <summary>RA-920: the GOV.UK Pay payment ids a cancel was asked for, in order.</summary>
    public List<string> Cancelled { get; } = [];

    /// <summary>
    /// RA-920: what a cancel answers, by GOV.UK Pay payment id; 204 when not set. A 204 also makes the payment
    /// cancelled (P0040), as GOV.UK Pay does; any other answer leaves its state as the test set it.
    /// </summary>
    public Dictionary<string, int> CancelHttpStatuses { get; } = [];

    /// <summary>
    /// RA-920: the GOV.UK Pay error code a refused cancel answers with, by payment id; P0502 for a 409, else P0501.
    /// </summary>
    public Dictionary<string, string> CancelErrorCodes { get; } = [];

    public Exception? CancelThrows { get; set; }

    /// <summary>RA-920: run as a cancel is asked, before it is answered: the payment moving on in GOV.UK Pay meanwhile.</summary>
    public Action<string>? Cancelling { get; set; }

    private int _next;

    public Task<GovPayResponse> CreatePaymentAsync(string service, NewGovPayPayment payment, CancellationToken ct)
    {
        CreatedIn.Add(service);
        if (CreateThrows is not null)
            throw CreateThrows;
        var (amountPence, reference, description, returnUrl, language) = payment;
        Created.Add((amountPence, reference, description, returnUrl));
        Languages.Add(language);
        if (CreateHttpStatus is { } status)
            return Task.FromResult(new GovPayResponse(status, new JsonObject { ["code"] = "P0900" }));
        var id = $"govpay{++_next}";
        return Task.FromResult(
            new GovPayResponse(
                201,
                new JsonObject
                {
                    ["payment_id"] = id,
                    ["amount"] = amountPence,
                    ["created_date"] = "2026-12-01T10:00:00.000Z",
                    ["state"] = new JsonObject { ["status"] = "created", ["finished"] = false },
                    ["return_url"] = returnUrl,
                    ["_links"] = new JsonObject { ["next_url"] = new JsonObject { ["href"] = NextUrl } },
                }
            )
        );
    }

    public Task<GovPayResponse> GetPaymentAsync(string service, string paymentId, CancellationToken ct)
    {
        CheckedIn.Add(service);
        if (GetThrows is not null)
            throw GetThrows;
        if (GetThrowsIn.TryGetValue(service, out var thrown))
            throw thrown;
        if (GetHttpStatus is { } status || GetHttpStatuses.TryGetValue(paymentId, out status))
            return Task.FromResult(new GovPayResponse(status, new JsonObject()));
        var (state, code, amount) = States.GetValueOrDefault(paymentId, ("created", null, null));
        var stateNode = new JsonObject { ["status"] = state, ["finished"] = state is not ("created" or "started" or "submitted") };
        if (code is not null)
            stateNode["code"] = code;
        var body = new JsonObject
        {
            ["payment_id"] = paymentId,
            ["amount"] = amount ?? 32800,
            ["email"] = "payer@example.com",
            ["card_details"] = new JsonObject { ["last_digits_card_number"] = "1111", ["cardholder_name"] = "A Payer" },
            ["state"] = stateNode,
        };
        if (state == "success")
            body["settlement_summary"] = new JsonObject { ["capture_submit_time"] = CapturedAt };
        return Task.FromResult(new GovPayResponse(200, body));
    }

    public Task<GovPayResponse> CancelPaymentAsync(string service, string paymentId, CancellationToken ct)
    {
        Cancelled.Add(paymentId);
        Cancelling?.Invoke(paymentId);
        if (CancelThrows is not null)
            throw CancelThrows;
        var status = CancelHttpStatuses.GetValueOrDefault(paymentId, 204);
        if (status != 204)
        {
            var code = CancelErrorCodes.GetValueOrDefault(paymentId, status == 409 ? "P0502" : "P0501");
            return Task.FromResult(new GovPayResponse(status, new JsonObject { ["code"] = code }));
        }
        States[paymentId] = ("cancelled", "P0040", States.TryGetValue(paymentId, out var was) ? was.Amount : null);
        return Task.FromResult(new GovPayResponse(204, new JsonObject()));
    }
}
