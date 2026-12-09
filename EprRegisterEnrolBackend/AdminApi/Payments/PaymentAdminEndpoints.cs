using System.Text.RegularExpressions;
using EprRegisterEnrolBackend.AccreditationApi;
using EprRegisterEnrolBackend.AdminApi.OperatorJourney;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.Payments;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AdminApi.Payments;

/// <summary>
/// RA-600: the payments the operator backend has recorded (GOV.UK Pay attempts and offline payments recorded
/// at duly making), for the Admin UI. Follows the Operator journey search: <c>q</c> with <c>searchFields</c>,
/// repeatable filters, <c>pageNumber</c> and <c>limit</c>, newest first, the same page envelope and errors. The
/// detail returns the stored document, which can hold the regulator who recorded an offline payment.
/// </summary>
public static class PaymentAdminEndpoints
{
    public const string Path = "/payments";

    private const string QueryParameter = "q";
    private const string SearchFieldsParameter = "searchFields";

    internal static readonly string[] SearchFields =
    [
        OperatorJourneySearch.IdField,
        "paymentReference",
        "applicationReference",
        "submissionReference",
        "organisation",
        "govUkPayPaymentId",
    ];

    internal static readonly SearchFilter[] Filters =
    [
        SearchFilter.EnumNames<PaymentMethod>("method", "invalid_method"),
        SearchFilter.EnumNames<PaymentStatus>("status", "invalid_status"),
        SearchFilter.OneOf("regulator", "invalid_regulator", ["EA", "NRW", "Other"]),
        SearchFilter.TrueOrFalse("paid", "invalid_paid"),
    ];

    internal static void MapPaymentAdminEndpoints(this RouteGroupBuilder admin)
    {
        admin.MapGet(Path, Search).WithName("SearchAdminPayments");
        admin.MapGet($"{Path}/{{paymentId}}", Get).WithName("GetAdminPayment");
    }

    private static async Task<IResult> Search(
        HttpContext http,
        IOptions<ServiceClientsConfig> config,
        CancellationToken cancellationToken
    )
    {
        var query = http.Request.Query;
        string[] allowed = [QueryParameter, SearchFieldsParameter, "pageNumber", "limit", .. Filters.Select(f => f.Name)];
        var unknown = query.Keys.FirstOrDefault(key => !allowed.Contains(key, StringComparer.Ordinal));
        if (unknown is not null)
            return AdminApiEndpoints.Bad(
                "unknown_parameter",
                $"{unknown} is not a parameter of this search. It takes {string.Join(", ", allowed)}."
            );
        if (AdminApiEndpoints.ParseText(query, out var text) is { } badText)
            return badText;
        var fields = new List<string>();
        foreach (var value in query[SearchFieldsParameter])
        {
            if (value is null || !SearchFields.Contains(value, StringComparer.Ordinal))
                return AdminApiEndpoints.Bad(
                    "invalid_search_fields",
                    $"searchFields must each be one of {string.Join(", ", SearchFields)}."
                );
            fields.Add(value);
        }
        var filters = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var filter in Filters)
        {
            var values = query[filter.Name];
            if (values.Count == 0)
                continue;
            if (values.Any(value => value is null || !filter.Accepts(value)))
                return AdminApiEndpoints.Bad(filter.ErrorCode, filter.Rule);
            filters[filter.Name] = values.Select(value => value!).ToList();
        }
        if (AdminApiEndpoints.ParsePaging(query, out var pageNumber, out var limit) is { } badPaging)
            return badPaging;

        if (http.RequestServices.GetService<IPaymentPersistence>() is not { } payments)
            return Results.Ok(new PageDto<PaymentAdminRow> { PageNumber = pageNumber, Limit = limit, TotalItems = 0, Items = [] });

        var (items, total) = await payments.PageAsync(
            Match(new OperatorJourneySearch(text, fields, filters)),
            (long)(pageNumber - 1) * limit,
            limit,
            config.Value.QueryTimeout,
            cancellationToken
        );
        return Results.Ok(
            new PageDto<PaymentAdminRow>
            {
                PageNumber = pageNumber,
                Limit = limit,
                TotalItems = (int)total,
                Items = items.Select(PaymentAdminRow.From).ToList(),
            }
        );
    }

    private static async Task<IResult> Get(
        string paymentId,
        HttpContext http,
        IOptions<ServiceClientsConfig> config,
        CancellationToken cancellationToken
    )
    {
        var trimmed = paymentId.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 100 || trimmed.Any(char.IsControl))
            return AdminApiEndpoints.Bad("invalid_payment_id", "paymentId must be 1 to 100 characters, with no control characters.");

        var stored = http.RequestServices.GetService<IPaymentPersistence>() is { } payments
            ? await payments.GetStoredAsync(trimmed, config.Value.QueryTimeout, cancellationToken)
            : null;
        if (stored is null)
            return new ServiceProblemResult(StatusCodes.Status404NotFound, "payment_not_found", "No payment has that id.");

        return Results.Text(
            stored.ToJson(new JsonWriterSettings { OutputMode = JsonOutputMode.RelaxedExtendedJson }),
            "application/json",
            System.Text.Encoding.UTF8
        );
    }

    internal static FilterDefinition<PaymentRecord> Match(OperatorJourneySearch search)
    {
        var f = Builders<PaymentRecord>.Filter;
        var all = new List<FilterDefinition<PaymentRecord>>();

        if (search.Text is { } text)
            all.Add(TextMatch(search, text));

        if (search.Values<PaymentMethod>("method") is { Count: > 0 } methods)
            all.Add(f.In(p => p.Method, methods));
        if (search.Values<PaymentStatus>("status") is { Count: > 0 } statuses)
            all.Add(f.In(p => p.Status, statuses));
        if (search.Values("regulator") is { Count: > 0 } regulators)
            all.Add(f.In("regulator.code", regulators));
        if (search.Values("paid") is { Count: > 0 } paid)
            all.Add(f.In(p => p.Paid, paid.Select(bool.Parse).Distinct()));

        return all.Count == 0 ? f.Empty : f.And(all);
    }

    // The free text matches any of the fields the search covers; with none, it matches nothing.
    private static FilterDefinition<PaymentRecord> TextMatch(OperatorJourneySearch search, string text)
    {
        var f = Builders<PaymentRecord>.Filter;
        var contains = new BsonRegularExpression(Regex.Escape(text), "i");
        var fields = new (string Field, Func<FilterDefinition<PaymentRecord>> Filter)[]
        {
            (OperatorJourneySearch.IdField, () => f.Eq(p => p.PaymentId, text)),
            ("paymentReference", () => f.Regex(p => p.PaymentReference, contains)),
            ("applicationReference", () => f.Regex("applications.applicationReference", contains)),
            ("submissionReference", () => f.Regex(p => p.SubmissionReference, contains)),
            ("organisation", () => f.Eq(p => p.OrganisationId, text)),
            ("govUkPayPaymentId", () => f.Eq("govUkPay.paymentId", text)),
        };
        var any = fields.Where(x => search.Searches(x.Field)).Select(x => x.Filter()).ToList();
        return any.Count == 0 ? f.Where(_ => false) : f.Or(any);
    }
}

/// <summary>RA-600: one payment in the admin listing. No card or personal data: the detail has the stored record.</summary>
public sealed record PaymentAdminRow(
    string PaymentId,
    string OrganisationId,
    string Method,
    string Status,
    string CanonicalStatus,
    bool Finished,
    bool Paid,
    int AmountPence,
    int? PaidAmountPence,
    string? PaymentReference,
    string? SubmissionReference,
    string RegulatorCode,
    int Attempt,
    string? GovUkPayPaymentId,
    string? GovUkPayService,
    string? GovUkPayCode,
    string? OfflineChannel,
    DateTime? PaidAt,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    IReadOnlyList<PaymentAdminApplication> Applications
)
{
    public static PaymentAdminRow From(PaymentRecord p) =>
        new(
            p.PaymentId,
            p.OrganisationId,
            p.Method.ToString(),
            p.Status.ToString(),
            PaymentStatusRules.Canonical(p.Status),
            p.Finished,
            p.Paid,
            p.AmountPence,
            p.PaidAmountPence,
            p.PaymentReference,
            p.SubmissionReference,
            p.Regulator.Code,
            p.Attempt,
            p.GovUkPay?.PaymentId,
            p.GovUkPay?.Service,
            p.GovUkPay?.State?.Code,
            p.Offline?.Channel,
            p.PaidAt,
            p.CreatedAt,
            p.UpdatedAt,
            p.Applications
                .Select(a => new PaymentAdminApplication(
                    a.ApplicationReference,
                    a.Label,
                    a.ChargePence,
                    a.WorkItemId,
                    a.CaseManagementNotifiedAt,
                    a.CaseManagementRejectedAt
                ))
                .ToList()
        );
}

public sealed record PaymentAdminApplication(
    string? ApplicationReference,
    string? Label,
    int ChargePence,
    Guid? WorkItemId,
    DateTime? CaseManagementNotifiedAt,
    DateTime? CaseManagementRejectedAt
);
