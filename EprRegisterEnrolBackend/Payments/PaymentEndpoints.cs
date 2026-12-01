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
/// RA-600: pay for a submitted in-year change request through GOV.UK Pay, synchronously.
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
    internal const string CardNotAvailableTitle = "card-not-available";
    internal const string OverCardLimitTitle = "over-card-limit";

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
        PaymentLifecycle Lifecycle,
        ILoggerFactory LoggerFactory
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

        if (PaymentRules.RegulatorFor(accreditation!.Nation) is not { } regulator)
            return Problem(NotAvailable, StatusCodes.Status422UnprocessableEntity, CardNotAvailableTitle);

        var previous = await payments.Lifecycle.PaymentsForAsync(allCharged, ct);
        await payments.Lifecycle.ExpireOrphansAsync(previous);
        if (await OpenAttemptRefusalAsync(previous, payments, ct) is { } openRefusal)
            return openRefusal;
        if (PaidRefusal(allCharged, previous) is { } paidRefusal)
            return paidRefusal;
        var charged = allCharged;

        var amount = charged.Sum(s => s.ChargePence!.Value);
        if (amount > config.CardLimitPence)
            return Problem(OverLimit, StatusCodes.Status422UnprocessableEntity, OverCardLimitTitle);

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
            await payments.Lifecycle.FailAsync(payment, null);
            return Problem(CouldNotStart, StatusCodes.Status503ServiceUnavailable);
        }

        if (!response.IsSuccess || response.PaymentId is null || response.NextUrl is null)
        {
            logger.LogError(
                "GOV.UK Pay refused payment {PaymentId}: HTTP {Status}",
                payment.PaymentId,
                response.HttpStatus
            );
            await payments.Lifecycle.FailAsync(payment, response);
            return Problem(CouldNotStart, StatusCodes.Status503ServiceUnavailable);
        }

        // NewCardPayment always sets the GOV.UK Pay details.
        var govUkPay = payment.GovUkPay!;
        govUkPay.PaymentId = response.PaymentId;
        govUkPay.CreatedDate = response.CreatedDate;
        PaymentLifecycle.Apply(payment, response, PaymentHistorySources.Create);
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
            if (await payments.Lifecycle.RefreshAsync(previous[i], PaymentHistorySources.Recheck, ct) is not { } open)
                return Problem(CannotConfirm, StatusCodes.Status503ServiceUnavailable, StatusUnknownTitle);
            previous[i] = open;
            await payments.Lifecycle.NotifyCaseManagementAsync(open);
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
            payment = await payments.Lifecycle.RefreshAsync(payment, PaymentHistorySources.Return, ct) ?? payment;

        // Also retries any work item Case Management wasn't told about last time.
        await payments.Lifecycle.NotifyCaseManagementAsync(payment);

        return Results.Ok(PaymentView.From(payment));
    }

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
        var cardAvailable = await CardAvailableAsync(organisationId, applicationId, changes);
        return Results.Ok(
            await payments.Lifecycle.RequestPaymentAsync(request, cardAvailable, verify == true, changes.CancellationToken)
        );
    }

    private static async Task<IResult> GetPaymentStatuses(
        string organisationId,
        string applicationId,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices changes,
        [AsParameters] PaymentServices payments
    )
    {
        var requests = await changes.Requests.ListAsync(organisationId, applicationId, changes.CancellationToken);
        var cardAvailable = await CardAvailableAsync(organisationId, applicationId, changes);
        var views = new List<RequestPaymentView>();
        foreach (var request in requests.Where(r => r.Status == ChangeRequestStatus.Submitted))
            views.Add(
                await payments.Lifecycle.RequestPaymentAsync(request, cardAvailable, false, changes.CancellationToken)
            );
        return Results.Ok(views);
    }

    private static async Task<bool> CardAvailableAsync(
        string organisationId,
        string applicationId,
        AccreditationChangeEndpoints.ChangeServices changes
    )
    {
        var (_, accreditation) = await AccreditationChangeEndpoints.LoadGrantedExporterAsync(
            organisationId,
            applicationId,
            changes
        );
        return PaymentRules.RegulatorFor(accreditation?.Nation) is not null;
    }

    private static IResult Problem(string detail, int status, string? title = null) =>
        Results.Problem(detail: detail, statusCode: status, title: title);

    private static string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    internal static string Hash(string token) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
