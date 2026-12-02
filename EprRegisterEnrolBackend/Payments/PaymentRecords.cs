using EprRegisterEnrolBackend.AccreditationChanges;

namespace EprRegisterEnrolBackend.Payments;

/// <summary>
/// RA-600: the parts of a payment record that card payments and bank transfers share, built in one place so the
/// two can't drift apart.
/// </summary>
internal static class PaymentRecords
{
    /// <summary>A charged site as a payment shows it: its name, then its ORS id when it has one.</summary>
    internal static string? SiteLabel(ChangeRequestSite site) =>
        site.OrsId is null ? site.SiteName : $"{site.SiteName} ({site.OrsId})";

    /// <summary>One charged site of the request, as an application the payment covers.</summary>
    internal static PaymentApplication ApplicationFor(AccreditationChangeRequest request, ChangeRequestSite site) =>
        new()
        {
            Legacy = new PaymentLegacyLink
            {
                RequestId = request.RequestId,
                ItemId = site.ItemId,
                RequestVersion = request.Version,
            },
            ApplicationReference = site.CaseManagementReference,
            WorkItemId = site.CaseManagementWorkItemId,
            Label = SiteLabel(site),
            ChargePence = site.ChargePence!.Value,
        };

    /// <summary>
    /// A new payment for the request's <paramref name="sites"/>, charged their total, with the fields every payment
    /// has. The caller sets what is particular to the method (GOV.UK Pay or offline details, paid state).
    /// </summary>
    internal static PaymentRecord New(
        AccreditationChangeRequest request,
        IReadOnlyCollection<ChangeRequestSite> sites,
        PaymentRegulator regulator,
        int attempt,
        string? paymentReference,
        PaymentMethod method,
        PaymentStatus status,
        DateTime now
    ) =>
        new()
        {
            PaymentId = Guid.NewGuid().ToString(),
            OrganisationId = request.OrganisationId,
            Purpose = "OrsChange",
            Regulator = regulator,
            SubmissionReference = request.SubmissionReference,
            Attempt = attempt,
            Applications = [.. sites.Select(s => ApplicationFor(request, s))],
            AmountPence = sites.Sum(s => s.ChargePence!.Value),
            PaymentReference = paymentReference,
            Method = method,
            Status = status,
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
}
