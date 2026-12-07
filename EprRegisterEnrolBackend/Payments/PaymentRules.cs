using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;

namespace EprRegisterEnrolBackend.Payments;

/// <summary>
/// RA-777, RA-721: what a submitted request still owes. Shared by the card payment, which charges only that, and by
/// the payment status the operator's pages show.
/// </summary>
public static class PaymentRules
{
    /// <summary>
    /// The request's charged items that still need paying for: a charge, and not refused, withdrawn (an item refused
    /// before it was paid for is never paid) or back in progress with the operator.
    /// </summary>
    public static List<ChangeRequestSite> ChargedItems(AccreditationChangeRequest request) =>
        request
            .Sites.Where(s =>
                s.ChargePence is > 0
                && s.Status is not (ChangeItemStatus.Rejected or ChangeItemStatus.Withdrawn or ChangeItemStatus.InProgress)
            )
            .ToList();

    /// <summary>The paid payment that covers the item, if any.</summary>
    public static PaymentRecord? PaidBy(ChangeRequestItem item, IEnumerable<PaymentRecord> payments) =>
        payments
            .Where(p => p.Paid && p.Applications.Exists(a => a.Legacy.ItemId == item.ItemId))
            .OrderBy(p => p.PaidAt ?? p.CreatedAt)
            .FirstOrDefault();

    /// <summary>
    /// Paid when a payment covers it, or once Case Management has duly made or granted it: duly making needs the
    /// payment, and items duly made before payments were recorded have no payment record.
    /// </summary>
    public static bool IsItemPaid(ChangeRequestItem item, IEnumerable<PaymentRecord> payments) =>
        item.Status is ChangeItemStatus.DulyMade or ChangeItemStatus.Approved || PaidBy(item, payments) is not null;

    /// <summary>
    /// RA-777: the request's payment state, for the operator's pages. Not a GOV.UK Pay status: it sums up every
    /// payment for the request's items, card and bank transfer, which no single payment record says. NotCharged,
    /// Paid, PayingByBankTransfer (the regulator has recorded a bank transfer for some items, so the rest are paid
    /// that way too: a request is never part card, part bank transfer), Unknown (an open card attempt GOV.UK Pay
    /// couldn't be asked about), InProgress (an open card attempt) or Outstanding.
    /// </summary>
    public static string State(
        IReadOnlyCollection<ItemPaymentView> items,
        IEnumerable<PaymentRecord> payments,
        bool unknown
    )
    {
        if (items.Count == 0)
            return "NotCharged";
        var paid = items.Count(i => i.Paid);
        if (paid == items.Count)
            return "Paid";
        if (paid > 0)
            return "PayingByBankTransfer";
        if (unknown)
            return "Unknown";
        return payments.Any(p => !p.Finished) ? "InProgress" : "Outstanding";
    }

    // RA-718: the regulators GOV.UK Pay takes card payments for, by nation. RA-860: each has its own GOV.UK Pay
    // service, named by the regulator's code.
    private static readonly Dictionary<Nation, (string Code, string Nation)> CardRegulators = new()
    {
        [Nation.England] = ("EA", "GB-ENG"),
        [Nation.Wales] = ("NRW", "GB-WLS"),
    };

    /// <summary>RA-860: the codes of the regulators GOV.UK Pay takes card payments for, one GOV.UK Pay service each.</summary>
    public static readonly IReadOnlyList<string> CardRegulatorCodes = [.. CardRegulators.Values.Select(r => r.Code)];

    /// <summary>RA-718: the regulator GOV.UK Pay takes card payments for, or null where it takes none.</summary>
    public static PaymentRegulator? RegulatorFor(Nation? nation) =>
        nation is { } n && CardRegulators.TryGetValue(n, out var regulator)
            ? new PaymentRegulator { Code = regulator.Code, Nation = regulator.Nation }
            : null;
}
