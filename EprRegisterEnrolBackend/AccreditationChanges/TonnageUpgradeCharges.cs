using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;

namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-497: what a tonnage band upgrade costs, in its two parts the operator is shown: the difference between the two
/// bands' fees and the admin fee.
/// </summary>
public sealed record TonnageUpgradeCharge(int BandDifferencePence, int AdminFeePence)
{
    public int TotalPence => BandDifferencePence + AdminFeePence;
}

/// <summary>
/// RA-497: the tonnage band upgrade charge: TonnageFee(to) − TonnageFee(from) + the admin fee. The band fees are
/// <see cref="AccreditationChargeCalculator.TonnageFeesPounds"/>, the annual accreditation fee table; the admin fee
/// is <see cref="InYearChargesConfig.TonnageUpgradeAdminFeePence"/>.
/// </summary>
public static class TonnageUpgradeCharges
{
    /// <summary>The admin fee, from <see cref="InYearChargesConfig"/> at startup; its default until then (and in tests).</summary>
    public static int AdminFeePence { get; set; } = InYearChargesConfig.DefaultTonnageUpgradeAdminFeePence;

    /// <summary>Whether <paramref name="to"/> is a higher band than <paramref name="from"/>: the only move charged.</summary>
    public static bool IsUpgrade(PlannedTonnageBand from, PlannedTonnageBand to) => FeePence(to) > FeePence(from);

    /// <summary>The charge at the configured admin fee.</summary>
    public static TonnageUpgradeCharge Charge(PlannedTonnageBand from, PlannedTonnageBand to) =>
        Charge(from, to, AdminFeePence);

    public static TonnageUpgradeCharge Charge(PlannedTonnageBand from, PlannedTonnageBand to, int adminFeePence)
    {
        if (!IsUpgrade(from, to))
            throw new ArgumentOutOfRangeException(nameof(to), to, $"{to} is not a higher tonnage band than {from}.");
        return new TonnageUpgradeCharge(FeePence(to) - FeePence(from), adminFeePence);
    }

    /// <summary>The band as the operator and the regulator see it, such as "Up to 5,000 tonnes".</summary>
    public static string Label(PlannedTonnageBand band) =>
        band switch
        {
            PlannedTonnageBand.UpTo500 => "Up to 500 tonnes",
            PlannedTonnageBand.UpTo5000 => "Up to 5,000 tonnes",
            PlannedTonnageBand.UpTo10000 => "Up to 10,000 tonnes",
            PlannedTonnageBand.Over10000 => "More than 10,000 tonnes",
            _ => throw new ArgumentOutOfRangeException(nameof(band), band, null),
        };

    private static int FeePence(PlannedTonnageBand band) =>
        AccreditationChargeCalculator.TonnageFeesPounds[band] * 100;
}
