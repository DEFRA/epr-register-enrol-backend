using System.Text.Json.Nodes;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.Payments;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.Payments;

public class PaymentRulesTests
{
    [Theory]
    [InlineData("created", null, PaymentStatus.Created)]
    [InlineData("started", null, PaymentStatus.InProgress)]
    [InlineData("submitted", null, PaymentStatus.InProgress)]
    [InlineData("capturable", null, PaymentStatus.InProgress)]
    [InlineData("success", null, PaymentStatus.Succeeded)]
    [InlineData("failed", "P0010", PaymentStatus.Declined)]
    [InlineData("failed", "P0020", PaymentStatus.Expired)]
    [InlineData("failed", "P0030", PaymentStatus.CancelledByUser)]
    [InlineData("cancelled", "P0040", PaymentStatus.CancelledByService)]
    [InlineData("error", "P0050", PaymentStatus.Error)]
    [InlineData("something-new", null, PaymentStatus.Unknown)]
    public void Maps_gov_uk_pay_state_to_our_status(string status, string? code, PaymentStatus expected) =>
        PaymentStatusRules.FromGovUkPay(status, code).Should().Be(expected);

    [Theory]
    [InlineData(PaymentStatus.Succeeded, "payment_succeeded")]
    [InlineData(PaymentStatus.Received, "payment_succeeded")]
    [InlineData(PaymentStatus.Declined, "payment_failed")]
    [InlineData(PaymentStatus.CancelledByUser, "payment_cancelled")]
    [InlineData(PaymentStatus.InProgress, "payment_in_progress")]
    public void Works_out_the_canonical_code(PaymentStatus status, string expected) =>
        PaymentStatusRules.Canonical(status).Should().Be(expected);

    [Fact]
    public void Only_succeeded_and_received_are_paid()
    {
        Enum.GetValues<PaymentStatus>()
            .Where(PaymentStatusRules.IsPaid)
            .Should()
            .BeEquivalentTo([PaymentStatus.Succeeded, PaymentStatus.Received]);
    }

    [Fact]
    public void Redaction_removes_personal_and_card_data_and_secrets_but_keeps_the_rest()
    {
        var body = JsonNode
            .Parse(
                """
                {
                  "amount": 98400,
                  "reference": "PR/PK/EXP-A001234",
                  "email": "someone@example.com",
                  "return_url": "http://localhost:3000/accreditation/manage-overseas-sites/abc/payment/return/SECRET-TOKEN",
                  "state": { "status": "success", "finished": true },
                  "card_details": {
                    "card_brand": "Visa",
                    "card_type": "debit",
                    "expiry_date": "12/29",
                    "cardholder_name": "A Person",
                    "last_digits_card_number": "1111",
                    "first_digits_card_number": "444433",
                    "billing_address": { "line1": "1 Street" },
                    "some_new_field": "x"
                  },
                  "_links": {
                    "self": { "href": "https://publicapi.payments.service.gov.uk/v1/payments/abc" },
                    "next_url": { "href": "https://card.payments.service.gov.uk/secure/xyz" },
                    "next_url_post": { "href": "https://card.payments.service.gov.uk/secure" }
                  }
                }
                """
            )!
            .AsObject();

        var redacted = GovPayRedaction.Redact(body).ToJsonString();

        redacted.Should().NotContainAny("someone@example.com", "SECRET-TOKEN", "A Person", "1111", "444433", "1 Street", "secure", "12/29");
        redacted.Should().NotContain("some_new_field");
        redacted.Should().ContainAll("98400", "PR/PK/EXP-A001234", "Visa", "debit", "success", "/payment/return/[redacted]");
        body.ToJsonString().Should().Contain("someone@example.com", "the original must not be changed");
    }

    [Theory]
    [InlineData(Nation.England, "EA")]
    [InlineData(Nation.Wales, "NRW")]
    public void Gov_uk_pay_is_for_ea_and_nrw(Nation nation, string code) =>
        PaymentRules.RegulatorFor(nation)!.Code.Should().Be(code);

    [Theory]
    [InlineData(Nation.Scotland)]
    [InlineData(Nation.NorthernIreland)]
    [InlineData(null)]
    public void Gov_uk_pay_is_not_offered_elsewhere(Nation? nation) =>
        PaymentRules.RegulatorFor(nation).Should().BeNull();

    // RA-860: the codes whose keys are read and warned about are the regulators that take cards, from the same table.
    [Fact]
    public void Card_regulator_codes_are_those_regulator_for_answers() =>
        PaymentRules.CardRegulatorCodes.Should()
            .BeEquivalentTo(Enum.GetValues<Nation>().Select(n => PaymentRules.RegulatorFor(n)?.Code).OfType<string>());

    [Fact]
    public void Return_tokens_are_stored_only_as_a_hash()
    {
        var hash = PaymentEndpoints.Hash("token");
        hash.Should().StartWith("sha256:").And.NotContain("token");
        PaymentEndpoints.Hash("token").Should().Be(hash);
    }
}
