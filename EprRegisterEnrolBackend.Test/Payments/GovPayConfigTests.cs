using EprRegisterEnrolBackend.Payments;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EprRegisterEnrolBackend.Test.Payments;

/// <summary>
/// RA-718 AC04: the card limit is set in config, and the frontend uses the same one. RA-860: each agency's API key
/// comes from its own secret.
/// </summary>
public class GovPayConfigTests
{
    private static GovPayConfig Resolve(
        string? cardLimitPence,
        string? followUpBatchSize = null,
        Dictionary<string, string?>? secrets = null
    )
    {
        var settings = new Dictionary<string, string?>(secrets ?? []);
        if (cardLimitPence is not null)
            settings["GovPay:CardLimitPence"] = cardLimitPence;
        if (followUpBatchSize is not null)
            settings["GovPay:FollowUpBatchSize"] = followUpBatchSize;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection().AddLogging().AddPayments(configuration);
        return services.BuildServiceProvider().GetRequiredService<IOptions<GovPayConfig>>().Value;
    }

    [Fact]
    public void Takes_the_card_limit_from_config() => Resolve("30000").CardLimitPence.Should().Be(30000);

    [Fact]
    public void Defaults_to_5000_pounds() => Resolve(null).CardLimitPence.Should().Be(500_000);

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void Refuses_a_limit_below_a_penny(string cardLimitPence)
    {
        var act = () => Resolve(cardLimitPence);

        act.Should().Throw<OptionsValidationException>().WithMessage("*CardLimitPence*");
    }

    // RA-720 (F29): Mongo reads a limit of 0 as no limit.
    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void Refuses_a_follow_up_batch_size_below_one(string followUpBatchSize)
    {
        var act = () => Resolve(null, followUpBatchSize);

        act.Should().Throw<OptionsValidationException>().WithMessage("*FollowUpBatchSize*");
    }

    // RA-860: the secrets GOV_PAY__EA__API_KEY and GOV_PAY__NRW__API_KEY, as .NET reads them.
    [Fact]
    public void Takes_each_agencys_key_from_its_own_secret()
    {
        var config = Resolve(
            null,
            secrets: new() { ["GOV_PAY:EA:API_KEY"] = "ea-key", ["GOV_PAY:NRW:API_KEY"] = "nrw-key" }
        );

        config.ApiKeyFor("EA").Should().Be("ea-key");
        config.ApiKeyFor("NRW").Should().Be("nrw-key");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void Leaves_an_agency_without_a_key_when_its_secret_is_unset_or_blank(string? nrwSecret)
    {
        var config = Resolve(null, secrets: new() { ["GOV_PAY:EA:API_KEY"] = "ea-key", ["GOV_PAY:NRW:API_KEY"] = nrwSecret });

        config.ApiKeyFor("EA").Should().Be("ea-key");
        config.ApiKeyFor("NRW").Should().BeNull();
        config.TakesCardsFor(new PaymentRegulator { Code = "NRW", Nation = "GB-WLS" }).Should().BeFalse();
    }

    [Fact]
    public void No_longer_reads_the_single_key_from_before_RA_860()
    {
        var config = Resolve(null, secrets: new() { ["GOV_PAY:API_KEY"] = "old-key" });

        config.ApiKeys.Should().BeEmpty();
    }
}
