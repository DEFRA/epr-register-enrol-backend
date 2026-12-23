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
/// RA-920: POST <c>requests/{requestId}/payments/cancel-open</c> cancels any unfinished card attempt for the request
/// when the operator chooses bank transfer instead.
/// An operator who pays and never comes back is followed up by <see cref="OpenPaymentFollowUpService"/>; GOV.UK Pay
/// webhooks are not used.
/// </summary>
public static class PaymentEndpoints
{
    private const string NothingToPay = "This request has no charge to pay.";
    private const string NotAvailable = "Card payment through GOV.UK Pay is only available for the Environment Agency and Natural Resources Wales.";
    private const string NotConfigured = "Card payment is not available right now, so it must be paid by bank transfer.";
    private const string OverLimit = "The total charge is over the card payment limit, so it must be paid by bank transfer.";
    private const string AlreadyPaid = "This request has already been paid.";
    private const string InProgress = "A payment for this request is already in progress.";
    private const string CouldNotStart = "The payment could not be started. Try again.";
    private const string PayingByBankTransfer =
        "Your regulator is recording your bank transfer for this request, so it cannot be paid by card.";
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
        group.MapPost("requests/{requestId}/payments/cancel-open", CancelOpenPayment);
        group.MapGet("payments/{token}", GetPayment);
        group.MapGet("requests/{requestId}/payment-status", GetRequestPaymentStatus);
        group.MapGet("payment-status", GetPaymentStatuses);
    }

    internal sealed record PaymentServices(
        IPaymentPersistence Payments,
        IGovPayClient GovPay,
        IOptions<GovPayConfig> Config,
        PaymentLifecycle Lifecycle,
        TimeProvider Clock,
        ILoggerFactory LoggerFactory
    );

    private static async Task<IResult> CreatePayment(
        string organisationId,
        string applicationId,
        string requestId,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices changes,
        [AsParameters] PaymentServices payments,
        string? language = null
    )
    {
        var ct = changes.CancellationToken;
        var logger = payments.LoggerFactory.CreateLogger(typeof(PaymentEndpoints));
        var config = payments.Config.Value;

        var (error, accreditation, payable) = await LoadPayableRequestAsync(
            organisationId,
            applicationId,
            requestId,
            changes
        );
        if (error is not null)
            return error;

        var request = payable!;
        var charged = PaymentRules.ChargedItems(request);
        if (charged.Count == 0)
            return Problem(NothingToPay, StatusCodes.Status409Conflict);

        if (PaymentRules.RegulatorFor(accreditation!.Nation) is not { } regulator)
            return Problem(NotAvailable, StatusCodes.Status422UnprocessableEntity, CardNotAvailableTitle);

        var previous = await payments.Lifecycle.PaymentsForAsync(charged, ct);
        await payments.Lifecycle.ExpireOrphansAsync(previous);
        if (await RecheckRefusalAsync(charged, previous, payments, ct) is { } recheckRefusal)
            return recheckRefusal;

        var amount = charged.Sum(i => i.ChargePence!.Value);
        if (amount > config.CardLimitPence)
            return Problem(OverLimit, StatusCodes.Status422UnprocessableEntity, OverCardLimitTitle);
        if (NotConfiguredRefusal(regulator, config, logger) is { } notConfigured)
            return notConfigured;
        if (await CancelOpenAttemptsAsync(previous, CancelReason.NewPayment, payments, ct) is { } openRefusal)
            return openRefusal;
        if (PaidRefusal(charged, previous) is { } paidOnCancel)
            return paidOnCancel;

        var token = NewToken();
        var description = DescriptionFor(request, accreditation, charged.Count);
        // RA-719: the reference GOV.UK Pay is given is the one we store, so the two always reconcile.
        var reference = request.PaymentReference ?? request.RequestId;
        var payment = PaymentRecords.New(
            request,
            charged,
            regulator,
            previous.Count + 1,
            new NewPayment(PaymentMethod.GovUkPay, PaymentStatus.Created, reference),
            payments.Clock.GetUtcNow().UtcDateTime
        );
        payment.Description = description;
        payment.GovUkPay = new GovUkPayDetails
        {
            Service = regulator.Code,
            Account = config.Account,
            ReturnTokenHash = Hash(token),
        };

        // Saved before GOV.UK Pay is called: the one-open-attempt index refuses a second, concurrent attempt.
        if (!await payments.Payments.InsertAsync(payment, ct))
            return Problem(InProgress, StatusCodes.Status409Conflict, InProgressTitle);

        var returnUrl = ReturnUrl(config.FrontendBaseUrl, request.RequestId, accreditation, token);

        var response = await CreateInGovPayAsync(
            payment,
            regulator.Code,
            new NewGovPayPayment(amount, reference, description, returnUrl, GovPayLanguage(language)),
            payments,
            logger,
            ct
        );
        if (response is null)
            return Problem(CouldNotStart, StatusCodes.Status503ServiceUnavailable);

        if (!response.IsSuccess || response.PaymentId is null || response.NextUrl is null)
        {
            logger.LogError(
                "GOV.UK Pay ({GovUkPayService}) refused payment {PaymentId}: HTTP {Status}",
                regulator.Code,
                payment.PaymentId,
                response.HttpStatus
            );
            await payments.Lifecycle.FailAsync(payment, response);
            return Problem(CouldNotStart, StatusCodes.Status503ServiceUnavailable);
        }

        var govUkPay = payment.GovUkPay;
        govUkPay.PaymentId = response.PaymentId;
        govUkPay.CreatedDate = response.CreatedDate;
        PaymentLifecycle.Apply(payment, response, PaymentHistorySources.Create, payments.Clock.GetUtcNow().UtcDateTime);
        // Unsaved, the record has no GOV.UK Pay id: it would be closed as never reaching GOV.UK Pay while the
        // operator could still pay. So the operator isn't sent there; the unused GOV.UK Pay payment expires.
        if (!await payments.Payments.UpdateAsync(payment, CancellationToken.None))
        {
            logger.LogError(
                "Payment {PaymentId} was created in GOV.UK Pay as {GovUkPayId} but was not saved; the operator was not sent to pay",
                payment.PaymentId,
                response.PaymentId
            );
            return Problem(CouldNotStart, StatusCodes.Status503ServiceUnavailable);
        }

        return Results.Ok(new CreatePaymentResponse(payment.PaymentId, response.NextUrl));
    }

    // The Submitted request, by id, that its granted accreditation pays for, or why it can't be paid for: the
    // accreditation's refusal, 404 for no such (or unsubmitted) request, or 409 for one its accreditation doesn't pay.
    private static async Task<(
        IResult? Error,
        AccreditationApplicationModel? Accreditation,
        AccreditationChangeRequest? Request
    )> LoadPayableRequestAsync(
        string organisationId,
        string applicationId,
        string requestId,
        AccreditationChangeEndpoints.ChangeServices changes
    )
    {
        var (error, accreditation) = await AccreditationChangeEndpoints.LoadGrantedAsync(
            organisationId,
            applicationId,
            changes
        );
        if (error is not null)
            return (error, null, null);

        var request = (
            await changes.Requests.ListAsync(organisationId, applicationId, changes.CancellationToken)
        ).FirstOrDefault(r => r.RequestId == requestId);
        if (request is null)
            return (Results.NotFound(), null, null);
        return (RequestRefusal(accreditation!, request), accreditation, request);
    }

    // RA-920: the operator chose bank transfer (each way into the bank details page asks this first), so any
    // unfinished card attempt for the request is cancelled with GOV.UK Pay, reason BankTransfer: it can't then also
    // be paid in an old GOV.UK Pay tab. 204 once none is left open; asking again is harmless. Refused only when the
    // request is all paid (now, or found paid when GOV.UK Pay won't cancel it): 409 already-paid. Part paid by bank
    // transfer is not refused (unlike creating a payment): the rest goes by bank transfer too, so its card attempt is
    // cancelled. Still being paid is 409 payment-in-progress; GOV.UK Pay can't say how one stands is 503
    // payment-status-unknown. An agency with no GOV.UK Pay key (or a request with no charge) has nothing to cancel:
    // 204, GOV.UK Pay isn't asked and nothing is logged. Card payments turned off for an agency whose key is set
    // still cancels: one may have been started before they were turned off. The card limit doesn't apply: bank
    // transfer is the way round it.
    private static async Task<IResult> CancelOpenPayment(
        string organisationId,
        string applicationId,
        string requestId,
        [AsParameters] AccreditationChangeEndpoints.ChangeServices changes,
        [AsParameters] PaymentServices payments
    )
    {
        var ct = changes.CancellationToken;
        var (error, accreditation, payable) = await LoadPayableRequestAsync(
            organisationId,
            applicationId,
            requestId,
            changes
        );
        if (error is not null)
            return error;

        var request = payable!;
        var charged = PaymentRules.ChargedItems(request);
        var regulator = PaymentRules.RegulatorFor(accreditation!.Nation);
        if (charged.Count == 0 || regulator is null || payments.Config.Value.ApiKeyFor(regulator.Code) is null)
            return Results.NoContent();

        var previous = await payments.Lifecycle.PaymentsForAsync(charged, ct);
        await payments.Lifecycle.ExpireOrphansAsync(previous);
        if (await payments.Lifecycle.RefreshOpenAsync(previous, PaymentHistorySources.Recheck, ct))
            return StatusUnknown;
        return AllPaidRefusal(charged, previous)
            ?? await CancelOpenAttemptsAsync(previous, CancelReason.BankTransfer, payments, ct)
            ?? AllPaidRefusal(charged, previous)
            ?? Results.NoContent();
    }

    // An attempt left open (the operator never came back) is checked with GOV.UK Pay first: it may have finished, so
    // the request may now be paid. RA-777 AC08: when GOV.UK Pay can't be asked, no new payment is started.
    private static async Task<IResult?> RecheckRefusalAsync(
        List<ChangeRequestItem> charged,
        List<PaymentRecord> previous,
        PaymentServices payments,
        CancellationToken ct
    )
    {
        if (await payments.Lifecycle.RefreshOpenAsync(previous, PaymentHistorySources.Recheck, ct))
            return StatusUnknown;
        return PaidRefusal(charged, previous);
    }

    // Creates the payment in GOV.UK Pay for the attempt saved as payment. Null when GOV.UK Pay can't be reached, once
    // the attempt is saved failed.
    private static async Task<GovPayResponse?> CreateInGovPayAsync(
        PaymentRecord payment,
        string service,
        NewGovPayPayment govPayPayment,
        PaymentServices payments,
        ILogger logger,
        CancellationToken ct
    )
    {
        try
        {
            return await payments.GovPay.CreatePaymentAsync(service, govPayPayment, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogError(
                ex,
                "GOV.UK Pay ({GovUkPayService}) could not be reached to create payment {PaymentId}",
                service,
                payment.PaymentId
            );
            await payments.Lifecycle.FailAsync(payment, null);
            return null;
        }
    }

    /// <summary>
    /// Where GOV.UK Pay sends the operator back to: the manage path's payment page for the change request, which takes
    /// everything it needs from the URL. The accreditation-keyed address needs the frontend session an operator only
    /// has after opening the overseas sites page, so it is only for an accreditation without the organisation or
    /// registration number the manage path is keyed by (legacy data).
    /// </summary>
    internal static string ReturnUrl(
        string frontendBaseUrl,
        string requestId,
        AccreditationApplicationModel accreditation,
        string token
    )
    {
        var baseUrl = frontendBaseUrl.TrimEnd('/');
        return accreditation.OrgId is { } organisationNumber
            && !string.IsNullOrWhiteSpace(accreditation.RegistrationReference)
            ? $"{baseUrl}/manage/{organisationNumber}/{Uri.EscapeDataString(accreditation.RegistrationReference)}/{accreditation.MaterialType}/change-applications/{Uri.EscapeDataString(requestId)}/payment/return/{token}"
            : $"{baseUrl}/accreditation/manage-overseas-sites/{Uri.EscapeDataString(accreditation.ApplicationId!)}/payment/return/{token}";
    }

    // RA-920: an attempt still open once rechecked (the operator left GOV.UK Pay without finishing) doesn't block a
    // new one, whatever its age, or a bank transfer (reason says which): it is cancelled with GOV.UK Pay, so no money
    // can be taken for it, and saved finished before any new attempt is inserted (the one-open-attempt index stays
    // the backstop). Creating a payment asks just before the new attempt is started, so nothing is cancelled for a
    // request that is refused anyway. Callers recheck previous first (RefreshOpenAsync). Each element of previous is
    // replaced with the record as now saved, so one GOV.UK Pay says has since been paid is refused as paid. One whose
    // card is being authorised can't be cancelled and is still in progress; one GOV.UK Pay can't be asked about is
    // unknown, so no new payment is started (RA-777 AC08).
    private static async Task<IResult?> CancelOpenAttemptsAsync(
        List<PaymentRecord> previous,
        CancelReason reason,
        PaymentServices payments,
        CancellationToken ct
    )
    {
        for (var i = 0; i < previous.Count; i++)
        {
            if (!previous[i].IsOpenInGovPay)
                continue;
            if (await payments.Lifecycle.CancelAsync(previous[i], reason, ct) is not { } current)
                return StatusUnknown;
            previous[i] = current;
            if (!current.Finished)
                return Problem(InProgress, StatusCodes.Status409Conflict, InProgressTitle);
        }
        return null;
    }

    private static IResult StatusUnknown =>
        Problem(CannotConfirm, StatusCodes.Status503ServiceUnavailable, StatusUnknownTitle);

    // RA-860, RA-891: an agency whose card payments are turned off, or whose GOV.UK Pay key isn't set, takes no card
    // payments: the rule CardAvailable gives the frontend. Asked after paid and over-limit, so those requests get that
    // answer instead, and before an open attempt is cancelled. Nothing is saved.
    private static IResult? NotConfiguredRefusal(PaymentRegulator regulator, GovPayConfig config, ILogger logger)
    {
        if (config.TakesCardsFor(regulator))
            return null;
        if (!config.CardPaymentsEnabled.GetValueOrDefault(regulator.Code))
            logger.LogWarning(
                "Card payment refused for {RegulatorCode}: card payments are turned off (GovPay__CardPaymentsEnabled)",
                regulator.Code
            );
        else
            logger.LogWarning(
                "Card payment refused for {RegulatorCode}: {Secret} is not set",
                regulator.Code,
                GovPayConfig.ApiKeySecretName(regulator.Code)
            );
        return Problem(NotConfigured, StatusCodes.Status422UnprocessableEntity, CardNotAvailableTitle);
    }

    // A request is paid all by card or all by bank transfer, never part of each. Once any item is paid (by card,
    // or by bank transfer once Case Management duly made it), no card payment is started: RA-721 AC04 when it
    // is all paid, and the rest goes by bank transfer when the regulator has started recording one.
    private static IResult? PaidRefusal(List<ChangeRequestItem> charged, List<PaymentRecord> previous)
    {
        var paidItems = charged.Count(i => PaymentRules.IsItemPaid(i, previous));
        if (paidItems == charged.Count)
            return Problem(AlreadyPaid, StatusCodes.Status409Conflict, AlreadyPaidTitle);
        return paidItems > 0
            ? Problem(PayingByBankTransfer, StatusCodes.Status409Conflict, PayingByBankTransferTitle)
            : null;
    }

    // RA-920: going to bank transfer is refused only for a request with every item paid (by card, or duly made).
    private static IResult? AllPaidRefusal(List<ChangeRequestItem> charged, List<PaymentRecord> previous) =>
        charged.TrueForAll(i => PaymentRules.IsItemPaid(i, previous))
            ? Problem(AlreadyPaid, StatusCodes.Status409Conflict, AlreadyPaidTitle)
            : null;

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

        if (payment.IsOpenInGovPay)
            payment = await payments.Lifecycle.RefreshAsync(payment, PaymentHistorySources.Return, ct) ?? payment;

        // Also retries any work item Case Management wasn't told about last time.
        await payments.Lifecycle.NotifyCaseManagementAsync(payment);

        return Results.Ok(PaymentView.From(payment));
    }

    // GOV.UK Pay shows its pages in English or Welsh; the operator's language picks which.
    internal static string GovPayLanguage(string? language) =>
        string.Equals(language, "cy", StringComparison.OrdinalIgnoreCase) ? "cy" : "en";

    // The description is shown on GOV.UK Pay's payment page and is English even when language=cy: the service's own
    // Welsh copy hasn't been translated yet, so there is no agreed Welsh wording to send. RA-497: it says what is
    // being paid for, so it is worded for the request's type of change.
    private static string DescriptionFor(
        AccreditationChangeRequest request,
        AccreditationApplicationModel accreditation,
        int items
    )
    {
        var text = request.TonnageBandUpgrade is { } upgrade
            ? TonnageDescription(upgrade, accreditation)
            : SitesDescription(request, accreditation, items);
        return text.Length <= 255 ? text : text[..255];
    }

    private static string SitesDescription(
        AccreditationChangeRequest request,
        AccreditationApplicationModel accreditation,
        int sites
    )
    {
        var siteWord = sites == 1 ? "site" : "sites";
        var perSite = request.Sites.First(s => s.ChargePence is > 0).ChargePence!.Value / 100m;
        return $"Application charges to add {sites} new overseas reprocessing {siteWord} to your {request.Year} accreditation for "
            + $"{request.MaterialType.ToString().ToLowerInvariant()} ({accreditation.AccreditationReference}), charged at £{perSite:0.##} each.";
    }

    // RA-497: e.g. "Upgrade tonnage to up to 5,000 tonnes for accreditation R26ENG...".
    private static string TonnageDescription(TonnageBandUpgradeItem upgrade, AccreditationApplicationModel accreditation)
    {
        var band = TonnageUpgradeCharges.Label(upgrade.RequestedBand);
        return $"Upgrade tonnage to {char.ToLowerInvariant(band[0])}{band[1..]} for accreditation {accreditation.AccreditationReference}";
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
        var accreditation = await GrantedAccreditationAsync(organisationId, applicationId, changes);
        return Results.Ok(
            await payments.Lifecycle.RequestPaymentAsync(
                request,
                CardAvailable(accreditation, request, payments.Config.Value),
                verify == true,
                changes.CancellationToken
            )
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
        var accreditation = await GrantedAccreditationAsync(organisationId, applicationId, changes);
        var views = new List<RequestPaymentView>();
        foreach (var request in requests.Where(r => r.Status == ChangeRequestStatus.Submitted))
            views.Add(
                await payments.Lifecycle.RequestPaymentAsync(
                    request,
                    CardAvailable(accreditation, request, payments.Config.Value),
                    false,
                    changes.CancellationToken
                )
            );
        return Results.Ok(views);
    }

    private static async Task<AccreditationApplicationModel?> GrantedAccreditationAsync(
        string organisationId,
        string applicationId,
        AccreditationChangeEndpoints.ChangeServices changes
    ) => (await AccreditationChangeEndpoints.LoadGrantedAsync(organisationId, applicationId, changes)).Accreditation;

    // RA-497: a tonnage band upgrade is paid for on a granted accreditation of either type. Any other request changes
    // overseas sites, which only an exporter has, so it is paid for only on an exporter's.
    private static bool PaidForBy(AccreditationApplicationModel accreditation, AccreditationChangeRequest? request) =>
        accreditation.IsExporter || request?.TonnageBandUpgrade is not null;

    // Only a Submitted request its accreditation pays for can be paid for by card.
    private static IResult? RequestRefusal(
        AccreditationApplicationModel accreditation,
        AccreditationChangeRequest request
    )
    {
        if (!PaidForBy(accreditation, request))
            return ExporterOnly;
        return request.Status != ChangeRequestStatus.Submitted ? Results.NotFound() : null;
    }

    private static IResult ExporterOnly =>Results.Conflict(AccreditationChangeEndpoints.ExporterOnlyMessage);

    // RA-860, RA-891: an agency whose card payments are turned off, or part way through set-up with no GOV.UK Pay key
    // yet, is offered bank transfer instead. Nor is card offered for a request its accreditation can't pay for.
    private static bool CardAvailable(
        AccreditationApplicationModel? accreditation,
        AccreditationChangeRequest request,
        GovPayConfig config
    ) =>
        accreditation is not null
        && PaidForBy(accreditation, request)
        && config.TakesCardsFor(PaymentRules.RegulatorFor(accreditation.Nation));

    private static IResult Problem(string detail, int status, string? title = null) =>
        Results.Problem(detail: detail, statusCode: status, title: title);

    private static string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    internal static string Hash(string token) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
