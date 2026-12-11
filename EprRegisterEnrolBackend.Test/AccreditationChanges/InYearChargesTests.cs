using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

/// <summary>
/// RA-717: the in-year charge comes from config, and a submitted request keeps the charge it was submitted with.
/// These tests never change the configured price, which other tests running alongside read.
/// </summary>
public class InYearChargesTests
{
    private static AccreditationChangeRequest Request(ChangeRequestStatus status, params int?[] charges) =>
        new()
        {
            OrganisationId = "50026",
            MaterialType = MaterialType.Plastic,
            Year = 2026,
            Status = status,
            Sites =
            [
                .. charges.Select(
                    (charge, i) =>
                        new ChangeRequestSite
                        {
                            SiteId = i + 1,
                            SiteName = $"Site {i + 1}",
                            ChargePence = charge,
                        }
                ),
            ],
        };

    [Fact]
    public void A_submitted_request_keeps_the_charge_it_was_submitted_with()
    {
        var charge = ChangeRequestRules.ChargeFor(Request(ChangeRequestStatus.Submitted, 30000, 30000));

        charge.Should().Be(new ChargeView(2, 30000, 60000));
    }

    [Fact]
    public void A_draft_is_charged_at_the_configured_price()
    {
        var charge = ChangeRequestRules.ChargeFor(Request(ChangeRequestStatus.InProgress, 30000, null));

        charge.Should().Be(ChangeRequestRules.Charge(2));
        charge.ChargePerSitePence.Should().Be(ChangeRequestRules.OverseasSiteChargePence);
    }

    [Fact]
    public void A_submitted_request_with_no_stored_charge_is_worked_out()
    {
        var charge = ChangeRequestRules.ChargeFor(Request(ChangeRequestStatus.Submitted, [null]));

        charge.Should().Be(ChangeRequestRules.Charge(1));
    }

    [Fact]
    public void A_submitted_item_shows_the_charge_it_was_submitted_with()
    {
        var view = ChangeRequestRules.ToView(Request(ChangeRequestStatus.Submitted, 30000), []);

        view.Sites.Single().ChargePence.Should().Be(30000);
    }

    [Fact]
    public void A_draft_item_shows_the_configured_price()
    {
        var view = ChangeRequestRules.ToView(Request(ChangeRequestStatus.InProgress, 30000), []);

        view.Sites.Single().ChargePence.Should().Be(ChangeRequestRules.OverseasSiteChargePence);
    }

    [Fact]
    public void A_submitted_item_with_no_stored_charge_shows_the_configured_price()
    {
        var view = ChangeRequestRules.ToView(Request(ChangeRequestStatus.Submitted, [null]), []);

        view.Sites.Single().ChargePence.Should().Be(ChangeRequestRules.OverseasSiteChargePence);
    }

    [Fact]
    public void An_item_that_isnt_charged_shows_no_charge()
    {
        var request = Request(ChangeRequestStatus.InProgress, [null]);
        request.Sites =
        [
            new ChangeRequestSite
            {
                ChangeType = AccreditationChangeRequest.UpdateOverseasSiteChangeType,
                SiteId = 1,
                SiteName = "Site 1",
            },
        ];

        var view = ChangeRequestRules.ToView(request, []);

        view.Sites.Single().ChargePence.Should().Be(0);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-100")]
    public void A_price_below_a_penny_stops_the_service_starting(string pence)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["InYearCharges:OverseasSitePence"] = pence })
            .Build();

        var act = () => new ServiceCollection().AddInYearCharges(configuration);

        act.Should().Throw<InvalidOperationException>().WithMessage("*OverseasSitePence*");
    }

    [Fact]
    public void Defaults_to_the_long_standing_328_pounds() => new InYearChargesConfig().OverseasSitePence.Should().Be(32800);
}
