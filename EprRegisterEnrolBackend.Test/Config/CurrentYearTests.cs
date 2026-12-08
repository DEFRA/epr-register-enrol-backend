using EprRegisterEnrolBackend.Config;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace EprRegisterEnrolBackend.Test.Config;

public class CurrentYearTests
{
    private static IConfiguration Settings(string? overrideYear) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [FeatureFlags.CurrentYearOverrideKey] = overrideYear })
            .Build();

    private static FakeTimeProvider ClockAt(int year, int month = 12, int day = 8) =>
        new(new DateTimeOffset(year, month, day, 12, 0, 0, TimeSpan.Zero));

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    public void WithoutAnOverride_IsTheClocksYear(string? overrideYear)
    {
        CurrentYear.Now(ClockAt(2026), Settings(overrideYear)).Should().Be(2026);
        CurrentYear.Of(new DateTime(2026, 5, 20, 0, 0, 0, DateTimeKind.Utc), ClockAt(2026), Settings(overrideYear)).Should().Be(2026);
    }

    [Fact]
    public void WithAnOverrideAheadOfTheClock_IsTheOverride()
    {
        CurrentYear.Now(ClockAt(2026), Settings("2027")).Should().Be(2027);
        CurrentYear.Of(new DateTime(2026, 5, 20, 0, 0, 0, DateTimeKind.Utc), ClockAt(2026), Settings("2027")).Should().Be(2027);
    }

    [Theory]
    [InlineData(2027, 2027)]
    [InlineData(2028, 2028)]
    public void OnceTheClockReachesTheOverride_IsTheClocksYear(int clockYear, int expected)
    {
        CurrentYear.Now(ClockAt(clockYear, 1, 1), Settings("2027")).Should().Be(expected);
    }

    // A change decided in 2027 but effective on a late-2026 date belongs to 2026 once the override is behind the clock.
    [Fact]
    public void OnceTheClockReachesTheOverride_ADateIsItsOwnYear()
    {
        CurrentYear
            .Of(new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc), ClockAt(2027, 1, 5), Settings("2027"))
            .Should()
            .Be(2026);
    }

    [Theory]
    [InlineData("prod")]
    [InlineData(" PROD ")]
    public void EnsureNotSetInProduction_RefusesAnOverrideInProd(string cdpEnvironment)
    {
        var act = () => CurrentYear.EnsureNotSetInProduction(Settings("2027"), cdpEnvironment);

        act.Should().Throw<InvalidOperationException>().WithMessage("FeatureFlags:CurrentYearOverride*");
    }

    [Theory]
    [InlineData("2027", "test")]
    [InlineData("2027", null)]
    [InlineData(null, "prod")]
    [InlineData("0", "prod")]
    public void EnsureNotSetInProduction_AllowsEverythingElse(string? overrideYear, string? cdpEnvironment)
    {
        var act = () => CurrentYear.EnsureNotSetInProduction(Settings(overrideYear), cdpEnvironment);

        act.Should().NotThrow();
    }
}
