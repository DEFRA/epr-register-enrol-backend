using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.Payments;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.Payments;

/// <summary>RA-777, RA-721: what a submitted request still owes.</summary>
public class OutstandingPaymentRulesTests
{
    private static ChangeRequestSite Site(ChangeItemStatus status, int charge = 32800) =>
        new()
        {
            SiteId = 1,
            SiteName = "Site",
            Status = status,
            ChargePence = charge,
        };

    private static PaymentRecord Payment(
        ChangeRequestItem item,
        bool paid,
        bool finished = true,
        PaymentMethod method = PaymentMethod.GovUkPay
    ) =>
        new()
        {
            PaymentId = Guid.NewGuid().ToString(),
            OrganisationId = "50026",
            Purpose = "OrsChange",
            Regulator = new PaymentRegulator { Code = "EA", Nation = "GB-ENG" },
            Method = method,
            Paid = paid,
            Finished = finished,
            Applications =
            [
                new PaymentApplication
                {
                    Legacy = new PaymentLegacyLink { RequestId = "r1", ItemId = item.ItemId },
                    ChargePence = 32800,
                },
            ],
        };

    [Fact]
    public void Charges_submitted_items_with_a_charge_but_not_free_refused_withdrawn_or_draft_ones()
    {
        var submitted = Site(ChangeItemStatus.Submitted);
        var dulyMade = Site(ChangeItemStatus.DulyMade);
        var request = new AccreditationChangeRequest
        {
            OrganisationId = "50026",
            MaterialType = MaterialType.Plastic,
            Year = 2026,
            Sites =
            [
                submitted,
                dulyMade,
                Site(ChangeItemStatus.Submitted, charge: 0),
                Site(ChangeItemStatus.Rejected),
                Site(ChangeItemStatus.Withdrawn),
                Site(ChangeItemStatus.InProgress),
            ],
        };

        PaymentRules.ChargedItems(request).Should().Equal(submitted, dulyMade);
    }

    [Fact]
    public void An_item_is_paid_by_a_paid_payment_that_covers_it()
    {
        var item = Site(ChangeItemStatus.Submitted);
        var other = Site(ChangeItemStatus.Submitted);

        PaymentRules.IsItemPaid(item, [Payment(item, paid: false), Payment(other, paid: true)]).Should().BeFalse();
        PaymentRules.IsItemPaid(item, [Payment(item, paid: true, method: PaymentMethod.Offline)]).Should().BeTrue();
    }

    [Theory]
    [InlineData(ChangeItemStatus.DulyMade)]
    [InlineData(ChangeItemStatus.Approved)]
    public void An_item_duly_made_or_granted_is_paid_with_no_payment_record(ChangeItemStatus status) =>
        PaymentRules.IsItemPaid(Site(status), []).Should().BeTrue();

    private static PaymentEndpoints.ItemPaymentView Item(bool paid) =>
        new(Guid.NewGuid(), "IYC-ORS-2026-00001", "Site (001)", 32800, paid, paid ? "Offline" : null);

    [Fact]
    public void Works_out_the_request_state()
    {
        var item = Site(ChangeItemStatus.Submitted);
        var open = Payment(item, paid: false, finished: false);
        PaymentRules.State([], [], false).Should().Be("NotCharged");
        PaymentRules.State([Item(true), Item(true)], [], true).Should().Be("Paid");
        PaymentRules.State([Item(true), Item(false)], [], false).Should().Be("PayingByBankTransfer");
        PaymentRules.State([Item(false)], [open], true).Should().Be("Unknown");
        PaymentRules.State([Item(false)], [open], false).Should().Be("InProgress");
        PaymentRules.State([Item(false)], [Payment(item, paid: false)], false).Should().Be("Outstanding");
    }
}
