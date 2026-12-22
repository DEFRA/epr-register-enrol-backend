using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel.Entities;

namespace EprRegisterEnrolBackend.Payments;

/// <summary>
/// RA-600: the parts of a payment record that card payments and bank transfers share, built in one place so the
/// two can't drift apart.
/// </summary>
internal static class PaymentRecords
{
    /// <summary>
    /// A charged item as a payment shows it. A site: its name, then its ORS id when it has one. RA-497: a tonnage band
    /// upgrade: the band it moves to.
    /// </summary>
    internal static string? ItemLabel(ChangeRequestItem item) =>
        item switch
        {
            ChangeRequestSite site => site.OrsId is null ? site.SiteName : $"{site.SiteName} ({site.OrsId})",
            TonnageBandUpgradeItem upgrade =>
                $"Upgrade tonnage ({TonnageUpgradeCharges.Label(upgrade.RequestedBand)})",
            _ => null,
        };

    /// <summary>RA-497: the ApplicationType a request's payment is for: a tonnage band upgrade's, or an ORS change's.</summary>
    internal static string PurposeOf(AccreditationChangeRequest request) =>
        request.TonnageBandUpgrade is null ? nameof(ApplicationType.OrsChange) : nameof(ApplicationType.TonnageChange);

    /// <summary>One charged item of the request, as an application the payment covers.</summary>
    internal static PaymentApplication ApplicationFor(AccreditationChangeRequest request, ChangeRequestItem item) =>
        new()
        {
            Legacy = new PaymentLegacyLink
            {
                RequestId = request.RequestId,
                ItemId = item.ItemId,
                RequestVersion = request.Version,
            },
            ApplicationReference = item.CaseManagementReference,
            WorkItemId = item.CaseManagementWorkItemId,
            Label = ItemLabel(item),
            ChargePence = item.ChargePence!.Value,
        };

    /// <summary>
    /// A new payment for the request's <paramref name="items"/>, charged their total, with the fields every payment
    /// has. The caller sets what is particular to the method (GOV.UK Pay or offline details, paid state).
    /// </summary>
    internal static PaymentRecord New(
        AccreditationChangeRequest request,
        IReadOnlyCollection<ChangeRequestItem> items,
        PaymentRegulator regulator,
        int attempt,
        NewPayment kind,
        DateTime now
    ) =>
        new()
        {
            PaymentId = Guid.NewGuid().ToString(),
            OrganisationId = request.OrganisationId,
            Purpose = PurposeOf(request),
            Regulator = regulator,
            SubmissionReference = request.SubmissionReference,
            Attempt = attempt,
            Applications = [.. items.Select(i => ApplicationFor(request, i))],
            AmountPence = items.Sum(i => i.ChargePence!.Value),
            PaymentReference = kind.PaymentReference,
            Method = kind.Method,
            Status = kind.Status,
            CreatedAt = now,
            UpdatedAt = now,
        };

    /// <summary>
    /// RA-600: GOV.UK Pay took the money but the payment isn't recorded as paid: the full charge wasn't taken, or a
    /// bank transfer already paid one of its applications. The operator must be told it was taken and will be
    /// refunded, never that nothing was taken.
    /// </summary>
    internal static bool MoneyTaken(PaymentRecord payment) =>
        !payment.Paid && payment.Method == PaymentMethod.GovUkPay && payment.GovUkPay?.State?.Status == "success";

    /// <summary>
    /// RA-920: why the service cancelled the attempt, when GOV.UK Pay has it cancelled (CancelledByService) and the
    /// service asked for that (CancelRequestedAt). A cancel saved before the reason was recorded was for a new payment.
    /// Null when the service didn't cancel it (cancelled in GOV.UK Pay's admin tool, say, or paid before the cancel).
    /// </summary>
    internal static CancelReason? ServiceCancelReason(PaymentRecord payment) =>
        payment.Status == PaymentStatus.CancelledByService && payment.GovUkPay?.CancelRequestedAt is not null
            ? payment.GovUkPay.CancelReason ?? CancelReason.NewPayment
            : null;
}

/// <summary>What a new payment starts as: how it is paid, its first status and the reference the operator quotes.</summary>
internal sealed record NewPayment(PaymentMethod Method, PaymentStatus Status, string? PaymentReference);
