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
    ILogger<PaymentLifecycle> logger
)
{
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
        GovPayResponse response;
        try
        {
            response = await govPay.GetPaymentAsync(payment.GovUkPay!.PaymentId!, ct);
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
        if (await store.UpdateAsync(payment, CancellationToken.None))
            return payment;

        var stored = await store.GetAsync(payment.PaymentId, CancellationToken.None);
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
        var cutoff = DateTime.UtcNow - OrphanAfter;
        foreach (var orphan in records.Where(p => !p.Finished && p.GovUkPay?.PaymentId is null && p.CreatedAt < cutoff))
        {
            logger.LogWarning("Payment {PaymentId} was never given a GOV.UK Pay id; closing it", orphan.PaymentId);
            await FailAsync(orphan, null, PaymentHistorySources.Orphaned);
        }
    }

    // RA-720: once GOV.UK Pay has confirmed the payment, each work item it covers is marked as paid by card in Case
    // Management. Not cancellable (the operator may have gone) and never fails the caller: a work item not told yet
    // keeps a null CaseManagementNotifiedAt and is tried again on the next read.
    public async Task NotifyCaseManagementAsync(PaymentRecord payment)
    {
        if (!payment.Paid || payment.Method != PaymentMethod.GovUkPay || payment.GovUkPay?.PaymentId is not { } govUkPayId)
            return;
        var pending = payment.Applications.Where(a => a.WorkItemId is not null && a.CaseManagementNotifiedAt is null).ToList();
        if (pending.Count == 0)
            return;
        var paidAt = payment.PaidAt ?? DateTime.UtcNow;
        foreach (var application in pending)
        {
            var told = await caseWorking.RecordCardPaymentAsync(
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
        if (!await store.UpdateAsync(payment, CancellationToken.None))
            logger.LogWarning("Payment {PaymentId} changed while recording Case Management notifications", payment.PaymentId);
    }

    internal static void Apply(PaymentRecord payment, GovPayResponse response, string source)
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
        if (!await store.UpdateAsync(payment, CancellationToken.None))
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
        var unknown = false;
        await ExpireOrphansAsync(records);
        if (verify)
            for (var i = 0; i < records.Count; i++)
            {
                if (records[i].Finished || records[i].GovUkPay?.PaymentId is null)
                    continue;
                if (await RefreshAsync(records[i], PaymentHistorySources.Recheck, ct) is { } open)
                    records[i] = open;
                else
                    unknown = true;
                await NotifyCaseManagementAsync(records[i]);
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
