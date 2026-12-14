using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

/// <summary>
/// RA-497: a tonnage band upgrade is charged the difference between the two bands' fees plus an admin fee. The band
/// fees are the accreditation fee table's (£546, £2,184, £3,276, £3,965). These tests never change the configured
/// admin fee, which other tests running alongside read.
/// </summary>
public class TonnageUpgradeChargeTests
{
    private const int AdminFee = 10000;

    [Theory]
    [InlineData(PlannedTonnageBand.UpTo500, PlannedTonnageBand.UpTo5000, 163800, 173800)]
    [InlineData(PlannedTonnageBand.UpTo500, PlannedTonnageBand.UpTo10000, 273000, 283000)]
    [InlineData(PlannedTonnageBand.UpTo500, PlannedTonnageBand.Over10000, 341900, 351900)]
    [InlineData(PlannedTonnageBand.UpTo5000, PlannedTonnageBand.UpTo10000, 109200, 119200)]
    [InlineData(PlannedTonnageBand.UpTo5000, PlannedTonnageBand.Over10000, 178100, 188100)]
    [InlineData(PlannedTonnageBand.UpTo10000, PlannedTonnageBand.Over10000, 68900, 78900)]
    public void An_upgrade_is_charged_the_band_fee_difference_plus_the_admin_fee(
        PlannedTonnageBand from,
        PlannedTonnageBand to,
        int bandDifferencePence,
        int totalPence
    )
    {
        var charge = TonnageUpgradeCharges.Charge(from, to, AdminFee);

        charge.BandDifferencePence.Should().Be(bandDifferencePence);
        charge.AdminFeePence.Should().Be(AdminFee);
        charge.TotalPence.Should().Be(totalPence);
    }

    [Fact]
    public void The_admin_fee_is_the_one_given() =>
        TonnageUpgradeCharges.Charge(PlannedTonnageBand.UpTo500, PlannedTonnageBand.UpTo5000, 2500)
            .TotalPence.Should()
            .Be(163800 + 2500);

    [Theory]
    [InlineData(PlannedTonnageBand.UpTo500, PlannedTonnageBand.UpTo500)]
    [InlineData(PlannedTonnageBand.Over10000, PlannedTonnageBand.Over10000)]
    [InlineData(PlannedTonnageBand.UpTo5000, PlannedTonnageBand.UpTo500)]
    [InlineData(PlannedTonnageBand.Over10000, PlannedTonnageBand.UpTo10000)]
    public void Only_a_move_to_a_higher_band_is_charged(PlannedTonnageBand from, PlannedTonnageBand to)
    {
        TonnageUpgradeCharges.IsUpgrade(from, to).Should().BeFalse();

        var act = () => TonnageUpgradeCharges.Charge(from, to, AdminFee);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(PlannedTonnageBand.UpTo500, "Up to 500 tonnes")]
    [InlineData(PlannedTonnageBand.UpTo5000, "Up to 5,000 tonnes")]
    [InlineData(PlannedTonnageBand.UpTo10000, "Up to 10,000 tonnes")]
    [InlineData(PlannedTonnageBand.Over10000, "More than 10,000 tonnes")]
    public void Each_band_has_its_label(PlannedTonnageBand band, string label) =>
        TonnageUpgradeCharges.Label(band).Should().Be(label);

    [Fact]
    public void The_admin_fee_defaults_to_100_pounds() =>
        new InYearChargesConfig().TonnageUpgradeAdminFeePence.Should().Be(10000);

    [Fact]
    public void The_service_charges_the_default_admin_fee_unless_configured() =>
        TonnageUpgradeCharges.Charge(PlannedTonnageBand.UpTo500, PlannedTonnageBand.UpTo5000)
            .AdminFeePence.Should()
            .Be(TonnageUpgradeCharges.AdminFeePence);

    [Fact]
    public void A_negative_admin_fee_stops_the_service_starting()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?> { ["InYearCharges:TonnageUpgradeAdminFeePence"] = "-1" }
            )
            .Build();

        var act = () => new ServiceCollection().AddInYearCharges(configuration);

        act.Should().Throw<InvalidOperationException>().WithMessage("*TonnageUpgradeAdminFeePence*");
    }
}
