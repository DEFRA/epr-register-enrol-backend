namespace EprRegisterEnrolBackend.Payments;

/// <summary>RA-720: GOV.UK Pay's state mapped to our status, and our status to DWT's canonical code.</summary>
public static class PaymentStatusRules
{
    public static PaymentStatus FromGovUkPay(string? status, string? code) =>
        (status, code) switch
        {
            ("created", _) => PaymentStatus.Created,
            ("started" or "submitted" or "capturable", _) => PaymentStatus.InProgress,
            ("success", _) => PaymentStatus.Succeeded,
            ("failed", "P0010") => PaymentStatus.Declined,
            ("failed", "P0020") => PaymentStatus.Expired,
            ("failed", "P0030") => PaymentStatus.CancelledByUser,
            ("cancelled", _) => PaymentStatus.CancelledByService,
            ("error", _) => PaymentStatus.Error,
            ("failed", _) => PaymentStatus.Error,
            _ => PaymentStatus.Unknown,
        };

    public static bool IsFinished(PaymentStatus status) =>
        status is not (PaymentStatus.Created or PaymentStatus.InProgress or PaymentStatus.Unknown);

    public static bool IsPaid(PaymentStatus status) =>
        status is PaymentStatus.Succeeded or PaymentStatus.Received;

    public static string Canonical(PaymentStatus status) =>
        status switch
        {
            PaymentStatus.Succeeded or PaymentStatus.Received => "payment_succeeded",
            PaymentStatus.CancelledByUser or PaymentStatus.CancelledByService => "payment_cancelled",
            PaymentStatus.Declined or PaymentStatus.Expired or PaymentStatus.Error => "payment_failed",
            _ => "payment_in_progress",
        };
}
