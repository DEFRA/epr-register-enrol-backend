namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-717: the in-year change charges, from the <c>InYearCharges</c> section of cdp-app-config, so a new price needs
/// a config change rather than a release. Only the in-year charge: the annual accreditation charge keeps
/// <see cref="AccreditationApplication.Services.AccreditationChargeCalculator"/>'s table, which the frontend mirrors.
/// </summary>
public class InYearChargesConfig
{
    public const string SectionName = "InYearCharges";

    /// <summary>RA-497: £100.00.</summary>
    public const int DefaultTonnageUpgradeAdminFeePence = 10000;

    /// <summary>The charge, in pence, for each overseas reprocessing site added to a granted accreditation.</summary>
    public int OverseasSitePence { get; set; } =
        AccreditationApplication.Services.AccreditationChargeCalculator.OverseasSiteFeePencePerSite;

    /// <summary>
    /// RA-497: the admin fee, in pence, added to a tonnage band upgrade's band fee difference
    /// (<see cref="TonnageUpgradeCharges"/>).
    /// </summary>
    public int TonnageUpgradeAdminFeePence { get; set; } = DefaultTonnageUpgradeAdminFeePence;
}

public static class InYearChargesServiceCollectionExtensions
{
    /// <summary>
    /// Reads the in-year charges and applies them to <see cref="ChangeRequestRules"/> and
    /// <see cref="TonnageUpgradeCharges"/>, whose static rules price a request. Read once at startup; an ORS price
    /// below a penny, or a negative admin fee, stops the service starting rather than charging the wrong amount.
    /// </summary>
    public static IServiceCollection AddInYearCharges(this IServiceCollection services, IConfiguration configuration)
    {
        var config = new InYearChargesConfig();
        configuration.GetSection(InYearChargesConfig.SectionName).Bind(config);
        if (config.OverseasSitePence < 1)
            throw new InvalidOperationException(
                $"{InYearChargesConfig.SectionName}:{nameof(InYearChargesConfig.OverseasSitePence)} must be at least 1"
            );
        if (config.TonnageUpgradeAdminFeePence < 0)
            throw new InvalidOperationException(
                $"{InYearChargesConfig.SectionName}:{nameof(InYearChargesConfig.TonnageUpgradeAdminFeePence)} must not be negative"
            );
        ChangeRequestRules.OverseasSiteChargePence = config.OverseasSitePence;
        TonnageUpgradeCharges.AdminFeePence = config.TonnageUpgradeAdminFeePence;
        services.AddSingleton(config);
        return services;
    }
}
