using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace EprRegisterEnrolBackend.Test.Config;

// RA-785: the correction must ship switched off, and the Migrations__AccreditationNumberCorrection__* keys that
// cdp-app-config sets must reach it.
public class AccreditationNumberCorrectionConfigBindingTests(MongoIntegrationFixture fixture)
{
    [Fact]
    public async Task Defaults_are_off_and_the_migration_is_registered()
    {
        await using var factory = new EphemeralMongoTestFactory(fixture, "ra785_cfg", "Development");
        using var scope = factory.Services.CreateScope();

        var options = scope
            .ServiceProvider.GetRequiredService<IOptions<AccreditationNumberCorrectionOptions>>()
            .Value;

        options.Mode.Should().Be("Off");
        options.Ticket.Should().BeNullOrEmpty();
        options.OldNumber.Should().BeNullOrEmpty();
        options.NewNumber.Should().BeNullOrEmpty();
        options.SpotCheckConfirmedBy.Should().BeNullOrEmpty();
        scope
            .ServiceProvider.GetServices<IHostedService>()
            .Should()
            .ContainSingle(s => s is AccreditationNumberCorrectionMigration);
    }

    [Fact]
    public async Task Section_keys_bind()
    {
        await using var factory = new EphemeralMongoTestFactory(
            fixture,
            "ra785_cfg",
            "Development",
            new Dictionary<string, string?>
            {
                ["Migrations:AccreditationNumberCorrection:Mode"] = "Apply",
                ["Migrations:AccreditationNumberCorrection:Ticket"] = "RA-785",
                ["Migrations:AccreditationNumberCorrection:OldNumber"] = "A27ER9999990001PL",
                ["Migrations:AccreditationNumberCorrection:NewNumber"] = "A27ER9999990456PL",
                ["Migrations:AccreditationNumberCorrection:SpotCheckConfirmedBy"] = "A Reviewer",
            }
        );
        using var scope = factory.Services.CreateScope();

        var options = scope
            .ServiceProvider.GetRequiredService<IOptions<AccreditationNumberCorrectionOptions>>()
            .Value;

        options.Mode.Should().Be("Apply");
        options.Ticket.Should().Be("RA-785");
        options.OldNumber.Should().Be("A27ER9999990001PL");
        options.NewNumber.Should().Be("A27ER9999990456PL");
        options.SpotCheckConfirmedBy.Should().Be("A Reviewer");
    }
}
