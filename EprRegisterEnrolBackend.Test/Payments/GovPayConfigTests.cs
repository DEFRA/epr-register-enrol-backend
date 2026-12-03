using EprRegisterEnrolBackend.Payments;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EprRegisterEnrolBackend.Test.Payments;

/// <summary>RA-718 AC04: the card limit is set in config, and the frontend uses the same one.</summary>
public class GovPayConfigTests
{
    private static GovPayConfig Resolve(string? cardLimitPence, string? followUpBatchSize = null)
    {
        var settings = new Dictionary<string, string?>();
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
}
