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
        IReadOnlyList<PaymentApplicationView> Applications
    );

    public sealed record PaymentApplicationView(string? Label, string? ApplicationReference, int ChargePence);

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

        var charged = request.Sites.Where(s => s.ChargePence is > 0).ToList();
        if (charged.Count == 0)
            return Problem(NothingToPay, StatusCodes.Status409Conflict);

        if (RegulatorFor(accreditation!.Nation) is not { } regulator)
            return Problem(NotAvailable, StatusCodes.Status422UnprocessableEntity);

        var amount = charged.Sum(s => s.ChargePence!.Value);
        if (amount > config.CardLimitPence)
            return Problem(OverLimit, StatusCodes.Status422UnprocessableEntity);

        var previous = new List<PaymentRecord>();
        foreach (var site in charged)
            previous.AddRange(await payments.Payments.ListForItemAsync(site.ItemId, ct));
        previous = previous.DistinctBy(p => p.PaymentId).ToList();
        if (previous.Exists(p => p.Paid))
            return Problem(AlreadyPaid, StatusCodes.Status409Conflict);

        // An attempt left open (the operator never came back) is checked with GOV.UK Pay first: it may have finished.
        foreach (var open in previous.Where(p => !p.Finished && p.GovUkPay?.PaymentId is not null))
        {
            await RefreshAsync(open, PaymentHistorySources.Recheck, payments, ct);
            if (open.Paid)
            {
                await NotifyCaseManagementAsync(open, payments);
                return Problem(AlreadyPaid, StatusCodes.Status409Conflict);
            }
            if (!open.Finished)
                return Problem(InProgress, StatusCodes.Status409Conflict);
        }

        var token = NewToken();
        var now = DateTime.UtcNow;
        var description = Description(request, accreditation, charged.Count);
        var payment = new PaymentRecord
        {
            PaymentId = Guid.NewGuid().ToString(),
            OrganisationId = organisationId,
            Purpose = "OrsChange",
            Regulator = regulator,
            SubmissionReference = request.SubmissionReference,
            Attempt = previous.Count + 1,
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
            AmountPence = amount,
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

        payment.GovUkPay.PaymentId = response.PaymentId;
        payment.GovUkPay.CreatedDate = response.CreatedDate;
        Apply(payment, response, PaymentHistorySources.Create);
        if (!await payments.Payments.UpdateAsync(payment, CancellationToken.None))
            logger.LogError(
                "Payment {PaymentId} was created in GOV.UK Pay as {GovUkPayId} but was not saved",
                payment.PaymentId,
                response.PaymentId
            );

        return Results.Ok(new CreatePaymentResponse(payment.PaymentId, response.NextUrl));
    }

    private static async Task<IResult> GetPayment(
        string organisationId,
        string applicationId,
        string token,
        [AsParameters] PaymentServices payments,
        CancellationToken ct
    )
    {
        var payment = await payments.Payments.GetByReturnTokenHashAsync(Hash(token), ct);
        if (payment is null || payment.OrganisationId != organisationId)
            return Results.NotFound();

        if (!payment.Finished && payment.GovUkPay?.PaymentId is not null)
            await RefreshAsync(payment, PaymentHistorySources.Return, payments, ct);

        // Also retries any work item Case Management wasn't told about last time.
        await NotifyCaseManagementAsync(payment, payments);

        return Results.Ok(ToView(payment));
    }

    // Asks GOV.UK Pay for the payment's state and records it. A lost version check means someone else recorded
    // a newer state; it is read again rather than overwritten.
    private static async Task RefreshAsync(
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
            return;
        }
        if (!response.IsSuccess)
        {
            logger.LogWarning(
                "GOV.UK Pay answered HTTP {Status} checking payment {PaymentId}",
                response.HttpStatus,
                payment.PaymentId
            );
            return;
        }

        Apply(payment, response, source);
        if (!await payments.Payments.UpdateAsync(payment, CancellationToken.None))
            logger.LogWarning("Payment {PaymentId} changed while it was being checked", payment.PaymentId);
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
        ILogger logger
    )
    {
        payment.Status = PaymentStatus.Error;
        payment.Finished = true;
        payment.History.Add(
            new PaymentHistoryEntry
            {
                At = DateTime.UtcNow,
                Source = PaymentHistorySources.Create,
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

    private static string Description(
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
            p.Applications.Select(a => new PaymentApplicationView(a.Label, a.ApplicationReference, a.ChargePence))
                .ToList()
        );

    private static IResult Problem(string detail, int status) => Results.Problem(detail: detail, statusCode: status);

    private static string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    internal static string Hash(string token) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
