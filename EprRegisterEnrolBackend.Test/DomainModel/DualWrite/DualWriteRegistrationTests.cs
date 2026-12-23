using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.DualWrite;
using EprRegisterEnrolBackend.DomainModel.Migration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EprRegisterEnrolBackend.Test.DomainModel.DualWrite;

public class DualWriteRegistrationTests
{
    private static ServiceCollection Register(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddDomainModel(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        return services;
    }

    private static Type? UnitOfWork(ServiceCollection services) =>
        services.Single(d => d.ServiceType == typeof(IDualWriteUnitOfWork)).ImplementationType;

    [Fact]
    public void AddDomainModel_FlagOff_RegistersTheLegacyOnlyUnitOfWork()
    {
        var services = Register(new() { ["DomainModel:ExpandEnabled"] = "true" });

        Assert.Equal(typeof(LegacyOnlyUnitOfWork), UnitOfWork(services));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(DualWriteMetrics));
        Assert.Contains(
            services,
            d =>
                d.ServiceType == typeof(IModelInterimSiteNumbers)
                && d.ImplementationType == typeof(NoModelInterimSiteNumbers)
        );
        Assert.Contains(
            services,
            d =>
                d.ServiceType == typeof(IRegistrationNumberRules)
                && d.ImplementationType == typeof(LegacyRegistrationNumberRules)
        );
    }

    [Fact]
    public void AddDomainModel_FlagOnWithExpand_RegistersTheTransactionalUnitOfWork()
    {
        var services = Register(
            new() { ["DomainModel:ExpandEnabled"] = "true", ["DomainModel:DualWrite"] = "true" }
        );

        Assert.Equal(typeof(DualWriteUnitOfWork), UnitOfWork(services));
        Assert.Contains(services, d => d.ServiceType == typeof(DualWriteMetrics));
        Assert.Contains(
            services,
            d =>
                d.ServiceType == typeof(IApplicationGroupMigrator)
                && d.ImplementationType == typeof(ApplicationGroupMigrator)
        );
        Assert.Contains(
            services,
            d =>
                d.ServiceType == typeof(IApplicationModelSync)
                && d.ImplementationType == typeof(ApplicationModelSync)
        );
        Assert.Contains(
            services,
            d =>
                d.ServiceType == typeof(IModelInterimSiteNumbers)
                && d.ImplementationType == typeof(ModelInterimSiteNumbers)
        );
        Assert.Contains(
            services,
            d =>
                d.ServiceType == typeof(IRegistrationNumberRules)
                && d.ImplementationType == typeof(RegistrationNumberRules)
        );
    }

    // --- RA-872: sending interim site renumberings to Case Management is its own flag ----------------------------

    private static bool RegistersTheSender(ServiceCollection services) =>
        services.Any(d =>
            d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
            && d.ImplementationType == typeof(InterimSiteRenumberingSenderService)
        );

    private static bool RegistersTheReadinessCheck(ServiceCollection services) =>
        services
            .BuildServiceProvider()
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckServiceOptions>>()
            .Value.Registrations.Any(r => r.Name == "interim-site-renumbering");

    [Fact]
    public void AddDomainModel_DualWriteWithoutSendEnabled_RecordsRenumberingsButSendsNothing()
    {
        // Dual-write is on in every environment, prod included: deploying the sender must change nothing there.
        var services = Register(
            new() { ["DomainModel:ExpandEnabled"] = "true", ["DomainModel:DualWrite"] = "true" }
        );

        Assert.False(RegistersTheSender(services));
        Assert.False(RegistersTheReadinessCheck(services));
        Assert.Contains(services, d => d.ServiceType == typeof(EprRegisterEnrolBackend.DomainModel.Persistence.InterimSiteRenumberingPersistence));
    }

    [Fact]
    public void AddDomainModel_DualWriteWithSendEnabled_RegistersTheSenderAndItsReadinessCheck()
    {
        var services = Register(
            new()
            {
                ["DomainModel:ExpandEnabled"] = "true",
                ["DomainModel:DualWrite"] = "true",
                ["DomainModel:InterimSiteRenumbering:SendEnabled"] = "true",
            }
        );

        Assert.True(RegistersTheSender(services));
        Assert.True(RegistersTheReadinessCheck(services));
    }

    [Fact]
    public void AddDomainModel_SendEnabledWithoutDualWrite_RefusesToStart()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            Register(
                new()
                {
                    ["DomainModel:ExpandEnabled"] = "true",
                    ["DomainModel:InterimSiteRenumbering:SendEnabled"] = "true",
                }
            )
        );

        Assert.Contains("InterimSiteRenumbering:SendEnabled needs DomainModel:DualWrite", ex.Message);
    }

    [Fact]
    public void AddDomainModel_SendEnabledAfterTheCut_RefusesToStart()
    {
        // After the cut the applications are read from the model, which holds the new numbers, so the sender would
        // find no work item and mark every renumbering done without telling Case Management.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            Register(
                new()
                {
                    ["DomainModel:ExpandEnabled"] = "true",
                    ["DomainModel:DualWrite"] = "true",
                    ["DomainModel:LegacyWrites"] = "false",
                    ["DomainModel:InterimSiteRenumbering:SendEnabled"] = "true",
                }
            )
        );

        Assert.Contains("InterimSiteRenumbering:SendEnabled needs DomainModel:LegacyWrites", ex.Message);
    }

    [Fact]
    public void AddDomainModel_FlagOnWithoutExpand_RefusesToStart()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            Register(new() { ["DomainModel:DualWrite"] = "true" })
        );

        Assert.Contains("DomainModel:DualWrite needs DomainModel:ExpandEnabled", ex.Message);
    }

    [Fact]
    public void AddDomainModel_MigrateWithoutDualWrite_RefusesToStart()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            Register(
                new()
                {
                    ["DomainModel:ExpandEnabled"] = "true",
                    ["DomainModel:MigrateEnabled"] = "true",
                }
            )
        );

        Assert.Contains("DomainModel:MigrateEnabled needs DomainModel:DualWrite", ex.Message);
    }

    [Fact]
    public void AddDomainModel_ReconcileWithoutDualWrite_RefusesToStart()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            Register(
                new()
                {
                    ["DomainModel:ExpandEnabled"] = "true",
                    ["DomainModel:ReconcileEnabled"] = "true",
                }
            )
        );

        Assert.Contains("DomainModel:ReconcileEnabled needs DomainModel:DualWrite", ex.Message);
    }

    [Fact]
    public void AddDomainModel_MigrateOff_RegistersNoMigration()
    {
        var services = Register(
            new() { ["DomainModel:ExpandEnabled"] = "true", ["DomainModel:DualWrite"] = "true" }
        );

        Assert.DoesNotContain(
            services,
            d => d.ImplementationType == typeof(DomainModelMigrationService)
        );
        Assert.DoesNotContain(
            services,
            d => d.ImplementationType == typeof(ApplicationCreatedAtBackfillService)
        );
        Assert.DoesNotContain(
            services,
            d => d.ImplementationType == typeof(InterimSiteStatusHistoryBackfillService)
        );
        Assert.DoesNotContain(
            services,
            d => d.ImplementationType == typeof(OrganisationNumberBackfillService)
        );
    }

    [Fact]
    public void AddDomainModel_MigrateOn_RegistersTheBackgroundMigration()
    {
        var services = Register(
            new()
            {
                ["DomainModel:ExpandEnabled"] = "true",
                ["DomainModel:DualWrite"] = "true",
                ["DomainModel:MigrateEnabled"] = "true",
            }
        );

        Assert.Contains(services, d => d.ImplementationType == typeof(DomainModelMigrationService));
        // RA-706: the migration also fills createdAt on Application versions written before the model held it.
        Assert.Contains(
            services,
            d => d.ImplementationType == typeof(ApplicationCreatedAtBackfillService)
        );
        Assert.Contains(
            services,
            d => d.ImplementationType == typeof(InterimSiteStatusHistoryBackfillService)
        );
        // RA-870: and fills organisation numbers on Organisations copied before the model held them.
        Assert.Contains(
            services,
            d => d.ImplementationType == typeof(OrganisationNumberBackfillService)
        );
    }
}
