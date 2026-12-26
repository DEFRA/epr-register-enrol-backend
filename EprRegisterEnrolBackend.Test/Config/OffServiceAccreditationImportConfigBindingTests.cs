using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace EprRegisterEnrolBackend.Test.Config;

// RA-930: the off-service import must ship switched off with nothing to import, and the
// Migrations__Ra930OffServiceImport__* keys cdp-app-config sets, the accreditations list included, must reach it.
public class OffServiceAccreditationImportConfigBindingTests(MongoIntegrationFixture fixture)
{
    [Fact]
    public async Task Defaults_are_off_with_nothing_to_import_and_the_migration_is_registered()
    {
        await using var factory = new EphemeralMongoTestFactory(fixture, "ra930_cfg", "Development");
        using var scope = factory.Services.CreateScope();

        var options = scope
            .ServiceProvider.GetRequiredService<IOptions<OffServiceAccreditationImportOptions>>()
            .Value;

        options.Enabled.Should().BeFalse();
        options.Apply.Should().BeFalse();
        options.SpotCheckConfirmedBy.Should().BeNullOrEmpty();
        options.Accreditations.Should().BeEmpty();
        scope
            .ServiceProvider.GetServices<IHostedService>()
            .Should()
            .ContainSingle(s => s is OffServiceAccreditationImportMigration);
    }

    [Fact]
    public async Task Section_keys_bind_including_each_accreditation()
    {
        const string Prefix = "Migrations:Ra930OffServiceImport:";
        await using var factory = new EphemeralMongoTestFactory(
            fixture,
            "ra930_cfg",
            "Development",
            new Dictionary<string, string?>
            {
                [Prefix + "Enabled"] = "true",
                [Prefix + "Apply"] = "true",
                [Prefix + "SpotCheckConfirmedBy"] = "A Reviewer",
                [Prefix + "Accreditations:0:ReExOrganisationId"] = "65f0c0ffee0000000000aa01",
                [Prefix + "Accreditations:0:OrganisationNumber"] = "500930",
                [Prefix + "Accreditations:0:RegistrationNumber"] = "R27EX5009300001PL",
                [Prefix + "Accreditations:0:AccreditationNumber"] = "A27EX5009300001PL",
                [Prefix + "Accreditations:0:Material"] = "Plastic",
                [Prefix + "Accreditations:1:AccreditationNumber"] = "A27ER5009310001GL",
            }
        );
        using var scope = factory.Services.CreateScope();

        var options = scope
            .ServiceProvider.GetRequiredService<IOptions<OffServiceAccreditationImportOptions>>()
            .Value;

        options.Enabled.Should().BeTrue();
        options.Apply.Should().BeTrue();
        options.SpotCheckConfirmedBy.Should().Be("A Reviewer");
        options.Accreditations.Should().HaveCount(2);
        var first = options.Accreditations[0];
        first.ReExOrganisationId.Should().Be("65f0c0ffee0000000000aa01");
        first.OrganisationNumber.Should().Be(500930);
        first.RegistrationNumber.Should().Be("R27EX5009300001PL");
        first.AccreditationNumber.Should().Be("A27EX5009300001PL");
        first.Material.Should().Be("Plastic");
        options.Accreditations[1].AccreditationNumber.Should().Be("A27ER5009310001GL");
    }
}
