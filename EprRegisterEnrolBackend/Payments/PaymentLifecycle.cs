using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationChanges;
using Microsoft.Extensions.Options;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Payments;

/// <summary>
/// RA-600: a payment's life after it is created: asking GOV.UK Pay how an attempt stands and recording it, closing
/// attempts that never reached GOV.UK Pay, telling Case Management about a card payment (RA-720), and where a
/// submitted request's charge stands (RA-777).
/// </summary>
public sealed class PaymentLifecycle(
    IPaymentPersistence store,
    IGovPayClient govPay,
    IOptions<GovPayConfig> config,
    ICaseWorkingApiAdapter caseWorking,
    TimeProvider clock,
    ILogger<PaymentLifecycle> logger
)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // Asks GOV.UK Pay for the payment's state and records it. Answers the record as it is now saved, or null when
    // GOV.UK Pay could not be asked. A lost version check means someone else recorded a newer state: that is read
    // again rather than overwritten. A success refused because another payment already paid one of its items (a
    // bank transfer recorded while this attempt was open) is kept, not as paid, and logged for a refund.
    public async Task<PaymentRecord?> RefreshAsync(
        PaymentRecord payment,
        string source,
        CancellationToken ct
    )
    {
        // RA-860: a card payment with no service can't be asked: guessing would send another agency's key, or name the
        // wrong service for a refund. GovUkPayServiceBackfill records it on payments made before RA-860.
        if (payment.GovUkPay?.Service is not { } service)
        {
            logger.LogError(
                "Card payment {PaymentId} has no GOV.UK Pay service recorded, so it could not be checked",
                payment.PaymentId
            );
            return null;
        }
        GovPayResponse response;
        try
        {
            response = await govPay.GetPaymentAsync(service, payment.GovUkPay.PaymentId!, ct);
        }
        // RA-860: a service with no API key set can't be asked; the other service's payments still are.
        catch (GovPayNotConfiguredException ex)
        {
            logger.LogError(
                ex,
                "GOV.UK Pay ({GovUkPayService}) is not configured, so payment {PaymentId} could not be checked",
                service,
                payment.PaymentId
            );
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(
                ex,
                "GOV.UK Pay ({GovUkPayService}) could not be reached to check payment {PaymentId}",
                service,
                payment.PaymentId
            );
            return null;
        }
        if (!response.IsSuccess)
        {
            logger.LogWarning(
                "GOV.UK Pay ({GovUkPayService}) answered HTTP {Status} checking payment {PaymentId}",
                service,
                response.HttpStatus,
                payment.PaymentId
            );
            return null;
        }

        var readVersion = payment.Version;
        Apply(payment, response, source, Now);
        if (await store.UpdateAsync(payment, CancellationToken.None))
        {
            LogOutcome(payment);
            return payment;
        }

        var stored = await store.GetAsync(payment.PaymentId, CancellationToken.None);
        if (stored is null || stored.Version != readVersion || !payment.Paid)
        {
            logger.LogWarning("Payment {PaymentId} changed while it was being checked", payment.PaymentId);
            return stored;
        }

        payment.Paid = false;
        LogOutcome(payment);
        return await store.UpdateAsync(payment, CancellationToken.None)
            ? payment
            : await store.GetAsync(payment.PaymentId, CancellationToken.None);
    }

    // An attempt saved but never given a GOV.UK Pay id (the call failed in a way that wasn't recorded, or the
    // service stopped mid-request) has no payment to ask about. No money can have been taken, as the operator was
    // never sent to GOV.UK Pay, so once the call must be over it is closed and the operator can pay again.
    private static readonly TimeSpan OrphanAfter = TimeSpan.FromMinutes(2);

    public async Task ExpireOrphansAsync(List<PaymentRecord> records)
    {
        var cutoff = Now - OrphanAfter;
        foreach (var orphan in records.Where(p => !p.Finished && p.GovUkPay?.PaymentId is null && p.CreatedAt < cutoff))
        {
            logger.LogWarning("Payment {PaymentId} was never given a GOV.UK Pay id; closing it", orphan.PaymentId);
            await FailAsync(orphan, null, PaymentHistorySources.Orphaned);
        }
    }

    // RA-720: once GOV.UK Pay has confirmed the payment, each work item it covers is marked as paid by card in Case
    // Management. Not cancellable (the operator may have gone) and never fails the caller: a work item not told yet
    // keeps a null CaseManagementNotifiedAt and is tried again on the next read. One Case Management refuses as
    // invalid (400) gets CaseManagementRejectedAt instead and is not sent again, as resending won't change the
    // answer; it is logged at Error, to be alerted on and the work item marked as paid by hand. That Error is logged
    // only by the caller whose save records the refusal, so a second instance sending the same notice at the same
    // time (its save loses the version check) doesn't log it again.
    public async Task NotifyCaseManagementAsync(PaymentRecord payment)
    {
        if (!payment.Paid || payment.Method != PaymentMethod.GovUkPay || payment.GovUkPay?.PaymentId is not { } govUkPayId)
            return;
        var pending = payment
            .Applications.Where(a =>
                a.WorkItemId is not null && a.CaseManagementNotifiedAt is null && a.CaseManagementRejectedAt is null
            )
            .ToList();
        if (pending.Count == 0)
            return;
        var paidAt = payment.PaidAt ?? Now;
        var rejected = new List<PaymentApplication>();
        foreach (var application in pending)
        {
            var result = await caseWorking.RecordCardPaymentAsync(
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
            switch (result)
            {
                case CardPaymentNoticeResult.Recorded:
                    application.CaseManagementNotifiedAt = Now;
                    break;
                case CardPaymentNoticeResult.Rejected:
                    application.CaseManagementRejectedAt = Now;
                    rejected.Add(application);
                    break;
                default:
                    logger.LogWarning(
                        "Case Management was not told that work item {WorkItemId} was paid by payment {PaymentId}",
                        application.WorkItemId,
                        payment.PaymentId
                    );
                    break;
            }
        }
        if (await store.UpdateAsync(payment, CancellationToken.None))
        {
            foreach (var application in rejected)
                logger.LogError(
                    "Case Management refused to record that work item {WorkItemId} was paid by payment {PaymentId} "
                        + "for submission {SubmissionReference}; it will not be sent again and needs marking as paid by hand",
                    application.WorkItemId,
                    payment.PaymentId,
                    payment.SubmissionReference
                );
            return;
        }

        logger.LogWarning("Payment {PaymentId} changed while recording Case Management notifications", payment.PaymentId);
        if (rejected.Count > 0)
            await LogRefusalsLostToAnotherSaveAsync(payment, rejected);
    }

    // The save recording Case Management's refusals lost the version check: another check may have recorded them
    // (and logged the Error), or they will be sent again on the next pass.
    private async Task LogRefusalsLostToAnotherSaveAsync(PaymentRecord payment, List<PaymentApplication> rejected)
    {
        var stored = await store.GetAsync(payment.PaymentId, CancellationToken.None);
        foreach (var application in rejected)
        {
            var recorded = stored?.Applications.Exists(a =>
                a.Legacy.ItemId == application.Legacy.ItemId && a.CaseManagementRejectedAt is not null
            ) == true;
            if (recorded)
                logger.LogInformation(
                    "Case Management's refusal of work item {WorkItemId} for payment {PaymentId} was already recorded by another check",
                    application.WorkItemId,
                    payment.PaymentId
                );
            else
                logger.LogWarning(
                    "Case Management refused work item {WorkItemId} for payment {PaymentId}, but the refusal wasn't saved; it will be sent again",
                    application.WorkItemId,
                    payment.PaymentId
                );
        }
    }

    // Asks GOV.UK Pay about each open attempt in records (replacing it with the record as now saved) and tells Case
    // Management about any that is now paid. True when GOV.UK Pay could not be asked about one of them.
    public async Task<bool> RefreshOpenAsync(List<PaymentRecord> records, string source, CancellationToken ct)
    {
        var unknown = false;
        for (var i = 0; i < records.Count; i++)
        {
            if (!records[i].IsOpenInGovPay)
                continue;
            if (await RefreshAsync(records[i], source, ct) is { } current)
                records[i] = current;
            else
                unknown = true;
            await NotifyCaseManagementAsync(records[i]);
        }
        return unknown;
    }

    // RA-920: asks GOV.UK Pay to cancel an unfinished attempt, so the operator can start a new one or pay by bank
    // transfer instead (reason), then reads and records how it stands: cancelled (CancelledByService), or, when
    // GOV.UK Pay won't cancel it (400 P0501 or 409 P0502: the card is being authorised, or it has already finished),
    // however it stands now. Answers the record as now saved, or null when GOV.UK Pay could not be asked or answered
    // anything else (404, 429, 5xx). The request and its reason are saved on the attempt (CancelRequestedAt,
    // CancelReason) before GOV.UK Pay is asked, so whichever check records it cancelled (this one, or the follow-up, a
    // return or a recheck after a read here fails or loses the version check) logs it as the service's cancel, not as
    // a failure. Asked again for another reason (a cancel for a new payment GOV.UK Pay couldn't confirm, then bank
    // transfer), the latest reason is saved.
    public async Task<PaymentRecord?> CancelAsync(PaymentRecord payment, CancelReason reason, CancellationToken ct)
    {
        // Callers recheck first, which already answers unknown for one without either.
        if (payment.GovUkPay is not { Service: { } service, PaymentId: { } govUkPayId })
            return null;
        var requested =
            payment.GovUkPay.CancelRequestedAt is not null
            && (payment.GovUkPay.CancelReason ?? CancelReason.NewPayment) == reason;
        if (!requested)
        {
            payment.GovUkPay.CancelRequestedAt ??= Now;
            payment.GovUkPay.CancelReason = reason;
            if (!await store.UpdateAsync(payment, ct))
            {
                // Changed since it was read: one since finished is answered as it stands; one still open is unknown,
                // as nothing was asked of GOV.UK Pay.
                logger.LogWarning("Payment {PaymentId} changed before it could be cancelled", payment.PaymentId);
                var stored = await store.GetAsync(payment.PaymentId, ct);
                return stored is { Finished: true } ? stored : null;
            }
        }
        GovPayResponse response;
        try
        {
            response = await govPay.CancelPaymentAsync(service, govUkPayId, ct);
        }
        // RA-860: a service with no API key set can't be asked; the attempt is left as it stands.
        catch (GovPayNotConfiguredException ex)
        {
            logger.LogError(
                ex,
                "GOV.UK Pay ({GovUkPayService}) is not configured, so payment {PaymentId} could not be cancelled",
                service,
                payment.PaymentId
            );
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(
                ex,
                "GOV.UK Pay ({GovUkPayService}) could not be reached to cancel payment {PaymentId}",
                service,
                payment.PaymentId
            );
            return null;
        }
        if (!CancelAnswered(payment, service, response))
            return null;
        var current = await RefreshAsync(payment, PaymentHistorySources.Cancel, ct);
        if (current is not null)
            await NotifyCaseManagementAsync(current);
        return current;
    }

    // Whether GOV.UK Pay's answer to cancelling payment is worth reading how it stands after: cancelled, or refused
    // (400 or 409). Anything else (404, 429, 5xx) is logged and leaves it unknown.
    private bool CancelAnswered(PaymentRecord payment, string service, GovPayResponse response)
    {
        var refused = response.HttpStatus is StatusCodes.Status400BadRequest or StatusCodes.Status409Conflict;
        if (!response.IsSuccess && !refused)
        {
            logger.LogWarning(
                "GOV.UK Pay ({GovUkPayService}) answered HTTP {Status} cancelling payment {PaymentId}",
                service,
                response.HttpStatus,
                payment.PaymentId
            );
            return false;
        }
        // Read again whatever the code, but a refusal GOV.UK Pay doesn't document for this is worth looking into.
        if (refused && !IsExpectedCancelRefusal(response.HttpStatus, response.ErrorCode))
            logger.LogWarning(
                "GOV.UK Pay ({GovUkPayService}) answered HTTP {Status} {GovUkPayCode} cancelling payment {PaymentId}; reading how it stands",
                service,
                response.HttpStatus,
                response.ErrorCode,
                payment.PaymentId
            );
        return true;
    }

    // GOV.UK Pay's documented refusals to cancel: 400 P0501 (it can't be cancelled in its current state, such as while
    // the card is being authorised) and 409 P0502 (cancelling isn't possible, as it has already finished).
    private const string CancelWrongStateCode = "P0501";
    private const string CancelNotPossibleCode = "P0502";

    private static bool IsExpectedCancelRefusal(int status, string? code) =>
        code == (status == StatusCodes.Status409Conflict ? CancelNotPossibleCode : CancelWrongStateCode);

    // RA-720 (F29): follows up payments without the operator: closes attempts that never reached GOV.UK Pay, retries
    // Case Management for paid ones it hasn't been told about, and asks GOV.UK Pay how each open attempt ended (an
    // operator who paid and never came back is recorded as paid and Case Management told). Answers how many
    // GOV.UK Pay could not be asked about. Each of those is moved to the back of the follow-up list, still open, so
    // a payment GOV.UK Pay keeps answering with an error (a 404, say) is tried again later without holding up others.
    public async Task<int> FollowUpAsync(List<PaymentRecord> records, CancellationToken ct)
    {
        await ExpireOrphansAsync(records);
        foreach (var paid in records.Where(p => p.Paid))
            await NotifyCaseManagementAsync(paid);
        var open = records.Where(p => p.IsOpenInGovPay).ToList();
        var unknown = 0;
        foreach (var payment in open)
        {
            if (await RefreshAsync(payment, PaymentHistorySources.FollowUp, ct) is { } current)
                await NotifyCaseManagementAsync(current);
            else
            {
                unknown++;
                await store.DeferFollowUpAsync(payment.PaymentId, payment.Version, CancellationToken.None);
            }
        }
        return unknown;
    }

    // RA-720: every card payment outcome is logged with its fields, so it can be counted and alerted on: a success
    // (with how many attempts it took), each failure, and, as an error, money taken that wasn't applied. RA-860: each
    // names the GOV.UK Pay service, which is where a refund is made. RA-844: the Grafana dashboard and alerts match
    // the wording of these messages ("succeeded in GOV.UK Pay", "ended {Status}", "on attempt N",
    // "cancelled to start a new payment", "cancelled as the operator chose bank transfer"), so change
    // docs/monitoring.md and the Grafana queries with them. RA-920: an attempt the service cancelled so the operator
    // could start a new one, or pay by bank transfer instead (CancelRequestedAt, whichever check records it), is not a
    // failure, so it is not "ended" and the failure alerts don't fire for it; the dashboard still counts it as
    // cancelled. Cancelled any other way (in GOV.UK Pay's admin tool, say), it is "ended CancelledByService".
    private void LogOutcome(PaymentRecord payment)
    {
        if (!payment.Finished)
            return;
        var state = payment.GovUkPay?.State;
        var service = payment.GovUkPay?.Service ?? "not recorded";
        if (payment.Paid)
            logger.LogInformation(
                "Card payment {PaymentId} succeeded in GOV.UK Pay ({GovUkPayService}) "
                    + "for submission {SubmissionReference} on attempt {Attempt}",
                payment.PaymentId,
                service,
                payment.SubmissionReference,
                payment.Attempt
            );
        else if (PaymentRecords.MoneyTaken(payment))
            logger.LogError(
                "Card payment {PaymentId} in GOV.UK Pay ({GovUkPayService}) for submission {SubmissionReference} "
                    + "took the money but wasn't applied ({Status}); it needs a refund",
                payment.PaymentId,
                service,
                payment.SubmissionReference,
                payment.Status
            );
        else if (PaymentRecords.ServiceCancelReason(payment) is { } reason)
            LogServiceCancel(payment, service, reason);
        else
            logger.LogWarning(
                "Card payment {PaymentId} in GOV.UK Pay ({GovUkPayService}) for submission {SubmissionReference} "
                    + "ended {Status} on attempt {Attempt}: {GovUkPayCode} {GovUkPayMessage}",
                payment.PaymentId,
                service,
                payment.SubmissionReference,
                payment.Status,
                payment.Attempt,
                state?.Code,
                state?.Message
            );
    }

    private void LogServiceCancel(PaymentRecord payment, string service, CancelReason reason)
    {
        if (reason == CancelReason.BankTransfer)
            logger.LogInformation(
                "Card payment {PaymentId} in GOV.UK Pay ({GovUkPayService}) for submission {SubmissionReference} "
                    + "was cancelled as the operator chose bank transfer (attempt {Attempt})",
                payment.PaymentId,
                service,
                payment.SubmissionReference,
                payment.Attempt
            );
        else
            logger.LogInformation(
                "Card payment {PaymentId} in GOV.UK Pay ({GovUkPayService}) for submission {SubmissionReference} "
                    + "was cancelled to start a new payment (attempt {Attempt})",
                payment.PaymentId,
                service,
                payment.SubmissionReference,
                payment.Attempt
            );
    }

    internal static void Apply(PaymentRecord payment, GovPayResponse response, string source, DateTime now)
    {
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
            // The time GOV.UK Pay took it, not when we happened to ask: the site is valid from the date it was paid.
            payment.PaidAt ??= response.CapturedAt ?? now;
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

    public async Task FailAsync(
        PaymentRecord payment,
        GovPayResponse? response,
        string source = PaymentHistorySources.Create
    )
    {
        payment.Status = PaymentStatus.Error;
        payment.Finished = true;
        payment.History.Add(
            new PaymentHistoryEntry
            {
                At = Now,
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
        if (await store.UpdateAsync(payment, CancellationToken.None))
        {
            // RA-844: a card payment that couldn't be started, or never reached GOV.UK Pay, is a failed payment too,
            // so it is counted and alerted on with the rest ("ended Error").
            LogOutcome(payment);
            return;
        }
        // Losing the version check to a write that finished the payment (another instance closing the same orphan,
        // say) leaves nothing wrong; only a payment still open afterwards needs looking at.
        var stored = await store.GetAsync(payment.PaymentId, CancellationToken.None);
        if (stored?.Finished == true)
            logger.LogInformation(
                "Failed payment {PaymentId} was already finished ({Status}) by another check",
                payment.PaymentId,
                stored.Status
            );
        else
            logger.LogError("Failed payment {PaymentId} could not be marked as an error", payment.PaymentId);
    }

    public async Task<RequestPaymentView> RequestPaymentAsync(
        AccreditationChangeRequest request,
        bool cardAvailable,
        bool verify,
        CancellationToken ct
    )
    {
        var charged = PaymentRules.ChargedItems(request);
        var records = await PaymentsForAsync(charged, ct);
        await ExpireOrphansAsync(records);
        var unknown = verify && await RefreshOpenAsync(records, PaymentHistorySources.Recheck, ct);

        var items = charged
            .Select(s =>
            {
                var paidBy = PaymentRules.PaidBy(s, records);
                return new ItemPaymentView(
                    s.ItemId,
                    s.CaseManagementReference,
                    PaymentRecords.ItemLabel(s),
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
            card is null ? null : PaymentView.From(card),
            config.Value.CardLimitPence,
            cardAvailable
        );
    }

    public async Task<List<PaymentRecord>> PaymentsForAsync(IEnumerable<ChangeRequestItem> items, CancellationToken ct)
    {
        var itemIds = items.Select(i => i.ItemId).ToList();
        return itemIds.Count == 0 ? [] : await store.ListForItemsAsync(itemIds, ct);
    }
}
