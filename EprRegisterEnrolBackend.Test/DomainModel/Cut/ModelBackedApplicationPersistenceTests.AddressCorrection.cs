using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.DomainModel.Cut;

/// <summary>
/// RA-883's address correction over the model-backed persistence: the lookup it plans from, and a run after the cut.
/// </summary>
public sealed partial class ModelBackedApplicationPersistenceTests
{
    private const string OldAddress = "71-75 Shelton Street, Covent Garden, LONDON, London, WC2H 9JQ";
    private const string NewAddress = "40 Ada Lewis House, 1 Dalmeny Avenue, London, N7 0LD";

    [Theory]
    [InlineData(500001)]
    [InlineData(500027)]
    [InlineData(599999)]
    public async Task GetByOrgId_FindsTheSameApplicationsInIdOrderInEveryYear(int orgId)
    {
        await LookupDataAsync();

        var legacy = await _legacy.GetByOrgIdAsync(orgId, Ct);
        var model = await _model.GetByOrgIdAsync(orgId, Ct);

        if (orgId == 500001)
        {
            Assert.NotEmpty(legacy);
        }

        Assert.Equal(Ids(legacy), Ids(model));
    }

    [Fact]
    public async Task AddressCorrection_AfterTheCut_CorrectsTheOrganisationOnlyAndAddsNoVersion()
    {
        var application = NewApplication();
        application.OrgId = 500038;
        application.CompanyRegisteredAddress = OldAddress;
        application.CompanyRegisterAddressPostcode = "WC2H 9JQ";
        var migrated = await MigratedAsync(application);
        var versionBefore = (await CurrentVersionAsync(migrated))!.Version;
        var services = new ServiceCollection()
            .AddSingleton<IAccreditationApplicationPersistence>(_model)
            .AddSingleton(_stores.Organisations)
            .AddSingleton(Options.Create(new DomainModelConfig { LegacyWrites = false }))
            .BuildServiceProvider();
        var log = new CapturingLogger<OrganisationAddressCorrectionMigration>();
        var options = Options.Create(
            new OrganisationAddressCorrectionOptions
            {
                Enabled = true,
                Apply = true,
                SpotCheckConfirmedBy = "A Reviewer",
            }
        );

        var result = await new OrganisationAddressCorrectionMigration(services, options, log).RunAsync(Ct);

        Assert.Equal(OrganisationAddressCorrectionMigration.RunResult.Applied, result);
        Assert.DoesNotContain(log.Entries, e => e.LogLevel == LogLevel.Error);
        var organisation = (await _stores.Organisations.FindByOrganisationNumberAsync(500038, null, Ct))!;
        Assert.Equal(NewAddress, organisation.FormattedRegisteredAddress);
        Assert.Equal("N7 0LD", organisation.RegisteredAddress!.Postcode);
        var model = (await ReadThroughModelAsync(migrated.Id!.Value))!;
        Assert.Equal(NewAddress, model.CompanyRegisteredAddress);
        Assert.Equal(versionBefore, (await CurrentVersionAsync(migrated))!.Version);
        Assert.Single(log.Entries, e => e.Message.Contains("APPLIED"));
    }

    [Fact]
    public async Task AddressCorrection_AfterTheCut_WithNoOrganisationAbortsWritingNothing()
    {
        var application = NewApplication();
        application.OrgId = 500038;
        application.CompanyRegisteredAddress = OldAddress;
        application.CompanyRegisterAddressPostcode = "WC2H 9JQ";
        var migrated = await MigratedAsync(application);
        var services = new ServiceCollection()
            .AddSingleton<IAccreditationApplicationPersistence>(_model)
            .AddSingleton(Options.Create(new DomainModelConfig { LegacyWrites = false }))
            .BuildServiceProvider();
        var log = new CapturingLogger<OrganisationAddressCorrectionMigration>();
        var options = Options.Create(
            new OrganisationAddressCorrectionOptions
            {
                Enabled = true,
                Apply = true,
                SpotCheckConfirmedBy = "A Reviewer",
            }
        );
        var versionBefore = (await CurrentVersionAsync(migrated))!.Version;

        var result = await new OrganisationAddressCorrectionMigration(services, options, log).RunAsync(Ct);

        Assert.Equal(OrganisationAddressCorrectionMigration.RunResult.Aborted, result);
        Assert.Contains(log.Entries, e => e.LogLevel == LogLevel.Error && e.Message.Contains("legacy writes are off"));
        Assert.Equal(versionBefore, (await CurrentVersionAsync(migrated))!.Version);
    }
}
