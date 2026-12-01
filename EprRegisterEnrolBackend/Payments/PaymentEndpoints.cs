using System.Security.Cryptography;
using System.Text;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Payments;

/// <summary>
/// RA-834 spike: pay for a submitted in-year change request through GOV.UK Pay, synchronously.
/// <list type="number">
/// <item>POST <c>requests/{requestId}/payments</c> creates the GOV.UK Pay payment and answers with <c>nextUrl</c>,
/// where the frontend sends the operator.</item>
/// <item>GOV.UK Pay sends the operator back to the frontend's return URL, which carries only our token.</item>
/// <item>GET <c>payments/{token}</c> asks GOV.UK Pay for the outcome, records it and answers with it.</item>
/// </list>
/// Webhooks and the mop-up job are out of scope.
/// </summary>
public static class PaymentEndpoints
{
    private const string NothingToPay = "This request has no charge to pay.";
    private const string NotAvailable = "Card payment through GOV.UK Pay is only available for the Environment Agency and Natural Resources Wales.";
    private const string OverLimit = "The total charge is over the card payment limit, so it must be paid by bank transfer.";
    private const string AlreadyPaid = "This request has already been paid.";
    private const string InProgress = "A payment for this request is already in progress.";
    private const string CouldNotStart = "The payment could not be started. Try again.";
    private const string PayingByBankTransfer =
        "Your regulator has started recording a bank transfer for this request, so the rest must be paid by bank transfer too.";
    private const string CannotConfirm = "The status of an earlier payment cannot be confirmed right now. Try again later.";

    // Problem titles the frontend tells apart.
    internal const string AlreadyPaidTitle = "already-paid";
    internal const string InProgressTitle = "payment-in-progress";
    internal const string StatusUnknownTitle = "payment-status-unknown";
    internal const string PayingByBankTransferTitle = "paying-by-bank-transfer";

    public static void UsePaymentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(AccreditationChangeEndpoints.RoutePrefix)
            .RequireAuthorization(policy =>
                policy
                    .AddAuthenticationSchemes(FrontendAuthenticationHandler.SchemeName)
                    .RequireAuthenticatedUser()
            );

        group.MapPost("requests/{requestId}/payments", CreatePayment);
        group.MapGet("payments/{token}", GetPayment);
        group.MapGet("requests/{requestId}/payment-status", GetRequestPaymentStatus);
        group.MapGet("payment-status", GetPaymentStatuses);
    }

    internal sealed record PaymentServices(
        IPaymentPersistence Payments,
        IGovPayClient GovPay,
        IOptions<GovPayConfig> Config,
        ICaseWorkingApiAdapter CaseWorking,
        ILoggerFactory LoggerFactory
    );

    public sealed record CreatePaymentResponse(string PaymentId, string NextUrl);

    public sealed record PaymentView(
        string PaymentId,
        string Status,
        string CanonicalStatus,
        bool Finished,
        bool Paid,
        int AmountPence,
        string? PaymentReference,
        string? Description,
        string? SubmissionReference,
        string RegulatorCode,
        DateTime? PaidAt,
        DateTime CreatedAt,
        IReadOnlyList<PaymentApplicationView> Applications,
        string? RequestId
    );

    public sealed record PaymentApplicationView(
        string? Label,
        string? ApplicationReference,
        int ChargePence,
        Guid ItemId
    );

    private static async Task<IResult> CreatePayment(
        string organisationId,
        string applicationId,
        string requestId,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices changes,
        [AsParameters] PaymentServices payments
    )
    {
        var ct = changes.CancellationToken;
        var logger = payments.LoggerFactory.CreateLogger(typeof(PaymentEndpoints));
        var config = payments.Config.Value;

        var (error, accreditation) = await AccreditationChangeEndpoints.LoadGrantedExporterAsync(
            organisationId,
            applicationId,
            changes
        );
        if (error is not null)
            return error;

        var request = (await changes.Requests.ListAsync(organisationId, applicationId, ct)).FirstOrDefault(r =>
            r.RequestId == requestId
        );
        if (request is null || request.Status != ChangeRequestStatus.Submitted)
            return Results.NotFound();

        var allCharged = PaymentRules.ChargedItems(request);
        if (allCharged.Count == 0)
            return Problem(NothingToPay, StatusCodes.Status409Conflict);

        if (RegulatorFor(accreditation!.Nation) is not { } regulator)
            return Problem(NotAvailable, StatusCodes.Status422UnprocessableEntity);

        var previous = await PaymentsForAsync(allCharged, payments, ct);
        await ExpireOrphansAsync(previous, payments);
        if (await OpenAttemptRefusalAsync(previous, payments, ct) is { } openRefusal)
            return openRefusal;
        if (PaidRefusal(allCharged, previous) is { } paidRefusal)
            return paidRefusal;
        var charged = allCharged;

        var amount = charged.Sum(s => s.ChargePence!.Value);
        if (amount > config.CardLimitPence)
            return Problem(OverLimit, StatusCodes.Status422UnprocessableEntity);

        var token = NewToken();
        var description = DescriptionFor(request, accreditation, charged.Count);
        var payment = NewCardPayment(request, charged, regulator, previous.Count + 1, description, token, config);

        // Saved before GOV.UK Pay is called: the one-open-attempt index refuses a second, concurrent attempt.
        if (!await payments.Payments.InsertAsync(payment, ct))
            return Problem(InProgress, StatusCodes.Status409Conflict);

        var returnUrl =
            $"{config.FrontendBaseUrl.TrimEnd('/')}/accreditation/manage-overseas-sites/{Uri.EscapeDataString(applicationId)}/payment/return/{token}";

        GovPayResponse response;
        try
        {
            response = await payments.GovPay.CreatePaymentAsync(
                amount,
                request.PaymentReference ?? request.RequestId,
                description,
                returnUrl,
                ct
            );
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogError(ex, "GOV.UK Pay could not be reached to create payment {PaymentId}", payment.PaymentId);
            await FailAsync(payment, null, payments, logger);
            return Problem(CouldNotStart, StatusCodes.Status503ServiceUnavailable);
        }

        if (!response.IsSuccess || response.PaymentId is null || response.NextUrl is null)
        {
            logger.LogError(
                "GOV.UK Pay refused payment {PaymentId}: HTTP {Status}",
                payment.PaymentId,
                response.HttpStatus
            );
            await FailAsync(payment, response, payments, logger);
            return Problem(CouldNotStart, StatusCodes.Status503ServiceUnavailable);
        }

        // NewCardPayment always sets the GOV.UK Pay details.
        var govUkPay = payment.GovUkPay!;
        govUkPay.PaymentId = response.PaymentId;
        govUkPay.CreatedDate = response.CreatedDate;
        Apply(payment, response, PaymentHistorySources.Create);
        if (!await payments.Payments.UpdateAsync(payment, CancellationToken.None))
            logger.LogError(
                "Payment {PaymentId} was created in GOV.UK Pay as {GovUkPayId} but was not saved",
                payment.PaymentId,
                response.PaymentId
            );

        return Results.Ok(new CreatePaymentResponse(payment.PaymentId, response.NextUrl));
    }

    // An attempt left open (the operator never came back) is checked with GOV.UK Pay first: it may have finished.
    // RA-777 AC08: when GOV.UK Pay can't be asked, no new payment is started.
    private static async Task<IResult?> OpenAttemptRefusalAsync(
        List<PaymentRecord> previous,
        PaymentServices payments,
        CancellationToken ct
    )
    {
        for (var i = 0; i < previous.Count; i++)
        {
            if (previous[i].Finished || previous[i].GovUkPay?.PaymentId is null)
                continue;
            if (await RefreshAsync(previous[i], PaymentHistorySources.Recheck, payments, ct) is not { } open)
                return Problem(CannotConfirm, StatusCodes.Status503ServiceUnavailable, StatusUnknownTitle);
            previous[i] = open;
            await NotifyCaseManagementAsync(open, payments);
            if (!open.Finished)
                return Problem(InProgress, StatusCodes.Status409Conflict, InProgressTitle);
        }
        return null;
    }

    // A request is paid all by card or all by bank transfer, never part of each. Once any item is paid (by card,
    // or by bank transfer once Case Management duly made it), no card payment is started: RA-721 AC04 when it
    // is all paid, and the rest goes by bank transfer when the regulator has started recording one.
    private static IResult? PaidRefusal(List<ChangeRequestSite> charged, List<PaymentRecord> previous)
    {
        var paidItems = charged.Count(s => PaymentRules.IsItemPaid(s, previous));
        if (paidItems == charged.Count)
            return Problem(AlreadyPaid, StatusCodes.Status409Conflict, AlreadyPaidTitle);
        return paidItems > 0
            ? Problem(PayingByBankTransfer, StatusCodes.Status409Conflict, PayingByBankTransferTitle)
            : null;
    }

    private static PaymentRecord NewCardPayment(
        AccreditationChangeRequest request,
        List<ChangeRequestSite> charged,
        PaymentRegulator regulator,
        int attempt,
        string description,
        string token,
        GovPayConfig config
    )
    {
        var now = DateTime.UtcNow;
        return new PaymentRecord
        {
            PaymentId = Guid.NewGuid().ToString(),
            OrganisationId = request.OrganisationId,
            Purpose = "OrsChange",
            Regulator = regulator,
            SubmissionReference = request.SubmissionReference,
            Attempt = attempt,
            Applications = charged
                .Select(s => new PaymentApplication
                {
                    Legacy = new PaymentLegacyLink
                    {
                        RequestId = request.RequestId,
                        ItemId = s.ItemId,
                        RequestVersion = request.Version,
                    },
                    ApplicationReference = s.CaseManagementReference,
                    WorkItemId = s.CaseManagementWorkItemId,
                    Label = s.OrsId is null ? s.SiteName : $"{s.SiteName} ({s.OrsId})",
                    ChargePence = s.ChargePence!.Value,
                })
                .ToList(),
            AmountPence = charged.Sum(s => s.ChargePence!.Value),
            PaymentReference = request.PaymentReference,
            Description = description,
            Method = PaymentMethod.GovUkPay,
            Status = PaymentStatus.Created,
            Finished = false,
            Paid = false,
            GovUkPay = new GovUkPayDetails { Account = config.Account, ReturnTokenHash = Hash(token) },
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static async Task<IResult> GetPayment(
        string organisationId,
        string token,
        [AsParameters] PaymentServices payments,
        CancellationToken ct
    )
    {
        var payment = await payments.Payments.GetByReturnTokenHashAsync(Hash(token), ct);
        if (payment is null || payment.OrganisationId != organisationId)
            return Results.NotFound();

        if (!payment.Finished && payment.GovUkPay?.PaymentId is not null)
            payment = await RefreshAsync(payment, PaymentHistorySources.Return, payments, ct) ?? payment;

        // Also retries any work item Case Management wasn't told about last time.
        await NotifyCaseManagementAsync(payment, payments);

        return Results.Ok(ToView(payment));
    }

    // Asks GOV.UK Pay for the payment's state and records it. Answers the record as it is now saved, or null when
    // GOV.UK Pay could not be asked. A lost version check means someone else recorded a newer state: that is read
    // again rather than overwritten. A success refused because another payment already paid one of its items (a
    // bank transfer recorded while this attempt was open) is kept, not as paid, and logged for a refund.
    private static async Task<PaymentRecord?> RefreshAsync(
        PaymentRecord payment,
        string source,
        PaymentServices payments,
        CancellationToken ct
    )
    {
        var logger = payments.LoggerFactory.CreateLogger(typeof(PaymentEndpoints));
        GovPayResponse response;
        try
        {
            response = await payments.GovPay.GetPaymentAsync(payment.GovUkPay!.PaymentId!, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "GOV.UK Pay could not be reached to check payment {PaymentId}", payment.PaymentId);
            return null;
        }
        if (!response.IsSuccess)
        {
            logger.LogWarning(
                "GOV.UK Pay answered HTTP {Status} checking payment {PaymentId}",
                response.HttpStatus,
                payment.PaymentId
            );
            return null;
        }

        var readVersion = payment.Version;
        Apply(payment, response, source);
        if (await payments.Payments.UpdateAsync(payment, CancellationToken.None))
            return payment;

        var stored = await payments.Payments.GetAsync(payment.PaymentId, CancellationToken.None);
        if (stored is null || stored.Version != readVersion || !payment.Paid)
        {
            logger.LogWarning("Payment {PaymentId} changed while it was being checked", payment.PaymentId);
            return stored;
        }

        payment.Paid = false;
        logger.LogError(
            "GOV.UK Pay took payment {PaymentId} ({GovUkPayId}) for applications already paid another way; it needs a refund",
            payment.PaymentId,
            payment.GovUkPay!.PaymentId
        );
        return await payments.Payments.UpdateAsync(payment, CancellationToken.None)
            ? payment
            : await payments.Payments.GetAsync(payment.PaymentId, CancellationToken.None);
    }

    // An attempt saved but never given a GOV.UK Pay id (the call failed in a way that wasn't recorded, or the
    // service stopped mid-request) has no payment to ask about. No money can have been taken, as the operator was
    // never sent to GOV.UK Pay, so once the call must be over it is closed and the operator can pay again.
    private static readonly TimeSpan OrphanAfter = TimeSpan.FromMinutes(2);

    private static async Task ExpireOrphansAsync(List<PaymentRecord> records, PaymentServices payments)
    {
        var cutoff = DateTime.UtcNow - OrphanAfter;
        foreach (var orphan in records.Where(p => !p.Finished && p.GovUkPay?.PaymentId is null && p.CreatedAt < cutoff))
        {
            var logger = payments.LoggerFactory.CreateLogger(typeof(PaymentEndpoints));
            logger.LogWarning("Payment {PaymentId} was never given a GOV.UK Pay id; closing it", orphan.PaymentId);
            await FailAsync(orphan, null, payments, logger, PaymentHistorySources.Orphaned);
        }
    }

    // RA-834: once GOV.UK Pay has confirmed the payment, each work item it covers is marked as paid by card in Case
    // Management. Not cancellable (the operator may have gone) and never fails the caller: a work item not told yet
    // keeps a null CaseManagementNotifiedAt and is tried again on the next read.
    private static async Task NotifyCaseManagementAsync(PaymentRecord payment, PaymentServices payments)
    {
        if (!payment.Paid || payment.Method != PaymentMethod.GovUkPay || payment.GovUkPay?.PaymentId is not { } govUkPayId)
            return;
        var pending = payment.Applications.Where(a => a.WorkItemId is not null && a.CaseManagementNotifiedAt is null).ToList();
        if (pending.Count == 0)
            return;

        var logger = payments.LoggerFactory.CreateLogger(typeof(PaymentEndpoints));
        var paidAt = payment.PaidAt ?? DateTime.UtcNow;
        foreach (var application in pending)
        {
            var told = await payments.CaseWorking.RecordCardPaymentAsync(
                application.WorkItemId!.Value,
                new CardPaymentNotice(
                    application.ChargePence,
                    payment.PaidAmountPence ?? payment.AmountPence,
                    payment.PaymentReference,
                    paidAt,
                    govUkPayId
                ),
                CancellationToken.None
            );
            if (told)
                application.CaseManagementNotifiedAt = DateTime.UtcNow;
            else
                logger.LogWarning(
                    "Case Management was not told that work item {WorkItemId} was paid by payment {PaymentId}",
                    application.WorkItemId,
                    payment.PaymentId
                );
        }
        if (!await payments.Payments.UpdateAsync(payment, CancellationToken.None))
            logger.LogWarning("Payment {PaymentId} changed while recording Case Management notifications", payment.PaymentId);
    }

    private static void Apply(PaymentRecord payment, GovPayResponse response, string source)
    {
        var now = DateTime.UtcNow;
        var status = PaymentStatusRules.FromGovUkPay(response.Status, response.Code);
        if (status == PaymentStatus.Succeeded && response.Amount != payment.AmountPence)
            status = PaymentStatus.Error; // never mark paid unless the full charge was taken

        var redacted = BsonDocument.Parse(GovPayRedaction.Redact(response.Body).ToJsonString());
        payment.Status = status;
        payment.Finished = PaymentStatusRules.IsFinished(status);
        payment.Paid = PaymentStatusRules.IsPaid(status);
        if (payment.Paid)
        {
            payment.PaidAmountPence = response.Amount;
            payment.PaidAt ??= now;
        }
        payment.GovUkPay!.State = new GovUkPayState
        {
            Status = response.Status,
            Finished = response.Finished,
            Code = response.Code,
            Message = response.Message,
        };
        payment.GovUkPay.WalletType = response.WalletType;
        payment.GovUkPay.LastResponse = redacted;
        payment.GovUkPay.LastCheckedAt = now;
        payment.History.Add(
            new PaymentHistoryEntry
            {
                At = now,
                Source = source,
                Status = status,
                GovUkPay = new PaymentHistoryGovUkPay { HttpStatus = response.HttpStatus, Body = redacted },
            }
        );
    }

    private static async Task FailAsync(
        PaymentRecord payment,
        GovPayResponse? response,
        PaymentServices payments,
        ILogger logger,
        string source = PaymentHistorySources.Create
    )
    {
        payment.Status = PaymentStatus.Error;
        payment.Finished = true;
        payment.History.Add(
            new PaymentHistoryEntry
            {
                At = DateTime.UtcNow,
                Source = source,
                Status = PaymentStatus.Error,
                GovUkPay = response is null
                    ? null
                    : new PaymentHistoryGovUkPay
                    {
                        HttpStatus = response.HttpStatus,
                        Body = BsonDocument.Parse(GovPayRedaction.Redact(response.Body).ToJsonString()),
                    },
            }
        );
        if (!await payments.Payments.UpdateAsync(payment, CancellationToken.None))
            logger.LogError("Failed payment {PaymentId} could not be marked as an error", payment.PaymentId);
    }

    internal static PaymentRegulator? RegulatorFor(Nation? nation) =>
        nation switch
        {
            Nation.England => new PaymentRegulator { Code = "EA", Nation = "GB-ENG" },
            Nation.Wales => new PaymentRegulator { Code = "NRW", Nation = "GB-WLS" },
            _ => null,
        };

    private static string DescriptionFor(
        AccreditationChangeRequest request,
        AccreditationApplicationModel accreditation,
        int sites
    )
    {
        var siteWord = sites == 1 ? "site" : "sites";
        var perSite = request.Sites.First(s => s.ChargePence is > 0).ChargePence!.Value / 100m;
        var text =
            $"Application charges to add {sites} new overseas reprocessing {siteWord} to your {request.Year} accreditation for "
            + $"{request.MaterialType.ToString().ToLowerInvariant()} ({accreditation.AccreditationReference}), charged at £{perSite:0.##} each.";
        return text.Length <= 255 ? text : text[..255];
    }

    /// <summary>
    /// RA-777: where a submitted request's charge stands. <c>State</c> is one of NotCharged, Outstanding,
    /// InProgress, PayingByBankTransfer, Paid or Unknown (an open card attempt GOV.UK Pay couldn't be asked about).
    /// <c>CardLimitPence</c>
    /// is the configured card limit, so the frontend offers card by the same limit this service enforces.
    /// </summary>
    public sealed record RequestPaymentView(
        string RequestId,
        string? SubmissionReference,
        string? PaymentReference,
        string State,
        int ChargedPence,
        int PaidPence,
        int OutstandingPence,
        IReadOnlyList<ItemPaymentView> Items,
        PaymentView? CardPayment,
        int CardLimitPence
    );

    public sealed record ItemPaymentView(
        Guid ItemId,
        string? ApplicationReference,
        string? Label,
        int ChargePence,
        bool Paid,
        string? PaidBy
    );

    // RA-777 AC07: verify=true asks GOV.UK Pay about any open attempt first (the pay page); the dashboard leaves it
    // false and shows an open attempt as in progress.
    private static async Task<IResult> GetRequestPaymentStatus(
        string organisationId,
        string applicationId,
        string requestId,
        bool? verify,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices changes,
        [AsParameters] PaymentServices payments
    )
    {
        var request = (
            await changes.Requests.ListAsync(organisationId, applicationId, changes.CancellationToken)
        ).FirstOrDefault(r => r.RequestId == requestId && r.Status == ChangeRequestStatus.Submitted);
        if (request is null)
            return Results.NotFound();
        return Results.Ok(await RequestPaymentAsync(request, verify == true, payments, changes.CancellationToken));
    }

    private static async Task<IResult> GetPaymentStatuses(
        string organisationId,
        string applicationId,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices changes,
        [AsParameters] PaymentServices payments
    )
    {
        var requests = await changes.Requests.ListAsync(organisationId, applicationId, changes.CancellationToken);
        var views = new List<RequestPaymentView>();
        foreach (var request in requests.Where(r => r.Status == ChangeRequestStatus.Submitted))
            views.Add(await RequestPaymentAsync(request, false, payments, changes.CancellationToken));
        return Results.Ok(views);
    }

    private static async Task<RequestPaymentView> RequestPaymentAsync(
        AccreditationChangeRequest request,
        bool verify,
        PaymentServices payments,
        CancellationToken ct
    )
    {
        var charged = PaymentRules.ChargedItems(request);
        var records = await PaymentsForAsync(charged, payments, ct);
        var unknown = false;
        await ExpireOrphansAsync(records, payments);
        if (verify)
            for (var i = 0; i < records.Count; i++)
            {
                if (records[i].Finished || records[i].GovUkPay?.PaymentId is null)
                    continue;
                if (await RefreshAsync(records[i], PaymentHistorySources.Recheck, payments, ct) is { } open)
                    records[i] = open;
                else
                    unknown = true;
                await NotifyCaseManagementAsync(records[i], payments);
            }

        var items = charged
            .Select(s =>
            {
                var paidBy = PaymentRules.PaidBy(s, records);
                return new ItemPaymentView(
                    s.ItemId,
                    s.CaseManagementReference,
                    s.OrsId is null ? s.SiteName : $"{s.SiteName} ({s.OrsId})",
                    s.ChargePence!.Value,
                    PaymentRules.IsItemPaid(s, records),
                    paidBy?.Method.ToString()
                );
            })
            .ToList();
        var chargedPence = items.Sum(i => i.ChargePence);
        var paidPence = items.Where(i => i.Paid).Sum(i => i.ChargePence);
        var state = PaymentRules.State(items, records, unknown);
        var card = records
            .Where(p => p.Paid && p.Method == PaymentMethod.GovUkPay)
            .OrderByDescending(p => p.PaidAt)
            .FirstOrDefault();
        return new RequestPaymentView(
            request.RequestId,
            request.SubmissionReference,
            request.PaymentReference,
            state,
            chargedPence,
            paidPence,
            chargedPence - paidPence,
            items,
            card is null ? null : ToView(card),
            payments.Config.Value.CardLimitPence
        );
    }

    private static async Task<List<PaymentRecord>> PaymentsForAsync(
        IEnumerable<ChangeRequestItem> items,
        PaymentServices payments,
        CancellationToken ct
    )
    {
        var records = new List<PaymentRecord>();
        foreach (var item in items)
            records.AddRange(await payments.Payments.ListForItemAsync(item.ItemId, ct));
        return records.DistinctBy(p => p.PaymentId).ToList();
    }

    private static PaymentView ToView(PaymentRecord p) =>
        new(
            p.PaymentId,
            p.Status.ToString(),
            PaymentStatusRules.Canonical(p.Status),
            p.Finished,
            p.Paid,
            p.AmountPence,
            p.PaymentReference,
            p.Description,
            p.SubmissionReference,
            p.Regulator.Code,
            p.PaidAt,
            p.CreatedAt,
            p.Applications.Select(a =>
                    new PaymentApplicationView(a.Label, a.ApplicationReference, a.ChargePence, a.Legacy.ItemId)
                )
                .ToList(),
            p.Applications.FirstOrDefault()?.Legacy.RequestId
        );

    private static IResult Problem(string detail, int status, string? title = null) =>
        Results.Problem(detail: detail, statusCode: status, title: title);

    private static string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    internal static string Hash(string token) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
