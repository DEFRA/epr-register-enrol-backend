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

    /// <summary>RA-860: the GOV.UK Pay service each payment was created in, in order.</summary>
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

    private int _next;

    public Task<GovPayResponse> CreatePaymentAsync(
        string service,
        int amountPence,
        string reference,
        string description,
        string returnUrl,
        string language,
        CancellationToken ct
    )
    {
        if (CreateThrows is not null)
            throw CreateThrows;
        Created.Add((amountPence, reference, description, returnUrl));
        CreatedIn.Add(service);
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
}
