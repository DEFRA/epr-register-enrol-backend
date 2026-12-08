namespace EprRegisterEnrolBackend.Config;

/// <summary>
/// The year the service treats as the current accreditation year: the clock's year, unless
/// <c>FeatureFlags:CurrentYearOverride</c> (env <c>FeatureFlags__CurrentYearOverride</c>) is a later one.
/// </summary>
/// <remarks>
/// For testing only, and refused in CDP prod (<see cref="EnsureNotSetInProduction"/>): a test environment whose data is
/// all for next year sets it to that year to test in-year changes and re-accreditation now. Set it wherever the
/// frontend's <c>CURRENT_YEAR_OVERRIDE</c> is set, to the same year. It only moves the year forward, so once the real
/// year reaches it it does nothing and a forgotten override switches itself off. Real dates (grant dates, timestamps)
/// still follow the clock; only the year they are taken to fall in changes.
/// </remarks>
public static class CurrentYear
{
    public const string OverrideKey = "FeatureFlags:CurrentYearOverride";

    /// <summary>The accreditation year a real date falls in.</summary>
    public static int Of(DateTime date, IConfiguration configuration) => Of(date.Year, configuration);

    /// <summary>The current accreditation year by the clock.</summary>
    public static int Now(TimeProvider clock, IConfiguration configuration) =>
        Of(clock.GetUtcNow().Year, configuration);

    private static int Of(int realYear, IConfiguration configuration) =>
        Math.Max(realYear, configuration.GetValue<int>(OverrideKey));

    /// <summary>Startup guard: in prod the override would show operators the wrong accreditation year.</summary>
    public static void EnsureNotSetInProduction(IConfiguration configuration, string? cdpEnvironment)
    {
        if (
            configuration.GetValue<int>(OverrideKey) != 0
            && string.Equals(
                cdpEnvironment?.Trim(),
                TestOrganisationsConfig.ProductionCdpEnvironment,
                StringComparison.OrdinalIgnoreCase
            )
        )
            throw new InvalidOperationException(
                $"{OverrideKey} must not be set in the CDP prod environment: it makes the service treat another year "
                    + "as the current year."
            );
    }
}
