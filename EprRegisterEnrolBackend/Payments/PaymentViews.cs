namespace EprRegisterEnrolBackend.Payments;

// RA-600: what the payment endpoints answer with.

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
    string? RequestId,
    bool MoneyTaken,
    // RA-920: GOV.UK Pay's "cancelled" is CancelledByService however it was cancelled; only the service's own cancel,
    // made to start a new payment, sets CancelRequestedAt. True only for that one.
    bool CancelledForNewPayment
)
{
    public static PaymentView From(PaymentRecord p) =>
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
            p.Applications.FirstOrDefault()?.Legacy.RequestId,
            PaymentRecords.MoneyTaken(p),
            p.Status == PaymentStatus.CancelledByService && p.GovUkPay?.CancelRequestedAt is not null
        );
}

public sealed record PaymentApplicationView(
    string? Label,
    string? ApplicationReference,
    int ChargePence,
    Guid ItemId
);

/// <summary>
/// RA-777: where a submitted request's charge stands. <c>State</c> is one of NotCharged, Outstanding,
/// InProgress, PayingByBankTransfer, Paid or Unknown (an open card attempt GOV.UK Pay couldn't be asked about).
/// <c>CardLimitPence</c> is the configured card limit and <c>CardAvailable</c> whether the regulator takes card
/// payments through GOV.UK Pay, so the frontend offers card by the same rules this service enforces.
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
    int CardLimitPence,
    bool CardAvailable
);

public sealed record ItemPaymentView(
    Guid ItemId,
    string? ApplicationReference,
    string? Label,
    int ChargePence,
    bool Paid,
    string? PaidBy
);
