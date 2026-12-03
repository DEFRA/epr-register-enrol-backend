namespace EprRegisterEnrolBackend.AccreditationChanges;

/// <summary>
/// RA-717: the in-year change charges, from the <c>InYearCharges</c> section of cdp-app-config, so a new price needs
/// a config change rather than a release. Only the in-year charge: the annual accreditation charge keeps
/// <see cref="AccreditationApplication.Services.AccreditationChargeCalculator"/>'s table, which the frontend mirrors.
/// </summary>
public class InYearChargesConfig
{
    public const string SectionName = "InYearCharges";

    /// <summary>The charge, in pence, for each overseas reprocessing site added to a granted accreditation.</summary>
    public int OverseasSitePence { get; set; } =
        AccreditationApplication.Services.AccreditationChargeCalculator.OverseasSiteFeePencePerSite;
}

public static class InYearChargesServiceCollectionExtensions
{
    /// <summary>
    /// Reads the in-year charges and applies them to <see cref="ChangeRequestRules"/>, whose static rules price a
    /// request. Read once at startup; a price below a penny stops the service starting rather than charging nothing.
    /// </summary>
    public static IServiceCollection AddInYearCharges(this IServiceCollection services, IConfiguration configuration)
    {
        var config = new InYearChargesConfig();
        configuration.GetSection(InYearChargesConfig.SectionName).Bind(config);
        if (config.OverseasSitePence < 1)
            throw new InvalidOperationException(
                $"{InYearChargesConfig.SectionName}:{nameof(InYearChargesConfig.OverseasSitePence)} must be at least 1"
            );
        ChangeRequestRules.OverseasSiteChargePence = config.OverseasSitePence;
        services.AddSingleton(config);
        return services;
    }
}
