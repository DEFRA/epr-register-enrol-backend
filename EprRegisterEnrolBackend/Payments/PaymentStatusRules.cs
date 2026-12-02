namespace EprRegisterEnrolBackend.Payments;

/// <summary>
/// RA-720: the three ways a payment's outcome is described, each for a different reader.
/// <list type="bullet">
/// <item><c>govUkPay.state</c> on the record is GOV.UK Pay's own state and code, kept verbatim so support can see
/// exactly what GOV.UK Pay said.</item>
/// <item><c>status</c> (<see cref="PaymentStatus"/>) is that state and code read as one value, the one our rules
/// and the Admin UI filter on. Bank transfers, which GOV.UK Pay never sees, are <c>Received</c>.</item>
/// <item><see cref="Canonical"/> is Digital Waste Tracking's coarser code (payment_succeeded, payment_failed,
/// payment_cancelled, payment_in_progress), so reporting across Defra's GOV.UK Pay services reads the same
/// whichever service took the payment (GOV.UK Pay architecture doc).</item>
/// </list>
/// What the operator sees (declined, cancelled, failed) comes from <c>status</c>, per the designs.
/// </summary>
public static class PaymentStatusRules
{
    private const string Failed = "failed";

    public static PaymentStatus FromGovUkPay(string? status, string? code) =>
        (status, code) switch
        {
            ("created", _) => PaymentStatus.Created,
            ("started" or "submitted" or "capturable", _) => PaymentStatus.InProgress,
            ("success", _) => PaymentStatus.Succeeded,
            (Failed, "P0010") => PaymentStatus.Declined,
            (Failed, "P0020") => PaymentStatus.Expired,
            (Failed, "P0030") => PaymentStatus.CancelledByUser,
            ("cancelled", _) => PaymentStatus.CancelledByService,
            ("error", _) => PaymentStatus.Error,
            (Failed, _) => PaymentStatus.Error,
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
