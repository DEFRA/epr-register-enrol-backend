using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AdminApi.ModelComparison;
using EprRegisterEnrolBackend.DomainModel.Cut;
using EprRegisterEnrolBackend.DomainModel.Diagnostics;
using EprRegisterEnrolBackend.DomainModel.DualWrite;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.ReadModel;
using EprRegisterEnrolBackend.DomainModel.Reconciliation;
using EprRegisterEnrolBackend.DomainModel.Seeding;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EprRegisterEnrolBackend.DomainModel;

public static class DomainModelServiceCollectionExtensions
{
    /// <summary>
    /// Registers the domain model (docs/analysis/register-enrol-domain-model-design.md) as far as the flags in
    /// <see cref="DomainModelConfig"/> allow. With every flag off, which is the default, it registers nothing that
    /// runs.
    /// </summary>
    public static IServiceCollection AddDomainModel(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        var section = configuration.GetSection(DomainModelConfig.SectionName);
        var config = section.Get<DomainModelConfig>() ?? new DomainModelConfig();
        const string NoCollections = "without it there are no collections to write to.";
        const string GoesStale = "without it a migrated application goes stale.";
        const string ReadsFrozenLegacy = "it reads legacy, which is frozen after the cut.";
        Require(
            config.DualWriteSeed,
            nameof(DomainModelConfig.DualWriteSeed),
            config.ExpandEnabled,
            nameof(DomainModelConfig.ExpandEnabled),
            NoCollections
        );
        Require(
            config.DualWrite,
            nameof(DomainModelConfig.DualWrite),
            config.ExpandEnabled,
            nameof(DomainModelConfig.ExpandEnabled),
            NoCollections
        );
        Require(
            config.MigrateEnabled,
            nameof(DomainModelConfig.MigrateEnabled),
            config.DualWrite,
            nameof(DomainModelConfig.DualWrite),
            GoesStale
        );
        Require(
            config.ReconcileEnabled,
            nameof(DomainModelConfig.ReconcileEnabled),
            config.DualWrite,
            nameof(DomainModelConfig.DualWrite),
            GoesStale
        );
        Require(
            config.MigrateEnabled,
            nameof(DomainModelConfig.MigrateEnabled),
            config.LegacyWrites,
            nameof(DomainModelConfig.LegacyWrites),
            ReadsFrozenLegacy
        );
        Require(
            config.ReconcileEnabled,
            nameof(DomainModelConfig.ReconcileEnabled),
            config.LegacyWrites,
            nameof(DomainModelConfig.LegacyWrites),
            ReadsFrozenLegacy
        );

        // RA-872: sending interim site renumberings to Case Management, and the final resend before phase 5.
        var renumberingSection = configuration.GetSection(InterimSiteRenumberingOptions.SectionName);
        var renumbering =
            renumberingSection.Get<InterimSiteRenumberingOptions>() ?? new InterimSiteRenumberingOptions();
        Require(
            renumbering.SendEnabled,
            "InterimSiteRenumbering:SendEnabled",
            config.DualWrite,
            nameof(DomainModelConfig.DualWrite),
            "the sender is part of dual-write, which records the renumberings it sends."
        );
        // After the cut the application persistence is the model's, which holds the new numbers: the old number would
        // match no site and every renumbering would be marked done without Case Management being told.
        Require(
            renumbering.SendEnabled,
            "InterimSiteRenumbering:SendEnabled",
            config.LegacyWrites,
            nameof(DomainModelConfig.LegacyWrites),
            "the sender finds the work items from the legacy applications, which hold the old numbers until the cut."
        );

        services.Configure<DomainModelConfig>(section);
        services.Configure<InterimSiteRenumberingOptions>(renumberingSection);
        services.AddHostedService<DomainModelDiagnosticsService>();
        services.AddHostedService<PreMigrationChecksService>();
        // Reads nothing unless DualWrite is on, so it is always there for the routes that consult it.
        services.TryAddSingleton<ModelAccreditations>();

        if (config.ExpandEnabled)
        {
            AddSchema(services);
        }

        AddSeedDualWrite(services, config.DualWriteSeed);
        AddDualWrite(services, config.DualWrite, renumbering.SendEnabled);
        AddMigration(services, config.MigrateEnabled);
        AddReconciliation(services, config.ReconcileEnabled);
        AddReadFromModel(services, config.ReadFromModel);
        AddCut(services, config.LegacyWrites);

        return services;
    }

    // Phase 1, "Expand": empty versioned collections and their indexes, built at startup by
    // MongoIndexInitializerService, which also records the schema check readiness reports. Nothing reads or
    // writes them yet.
    private static void AddSchema(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<OrganisationPersistence>();
        services.AddSingleton<IDomainModelCollection>(sp =>
            sp.GetRequiredService<OrganisationPersistence>()
        );
        AddVersioned<RegistrationEntity, RegistrationPersistence>(services);
        AddVersioned<OverseasSiteEntity, OverseasSitePersistence>(services);
        AddVersioned<ApplicationEntity, ApplicationVersionPersistence>(services);
        AddVersioned<AccreditationEntity, AccreditationPersistence>(services);
        services.AddSingleton<MigrationConflictPersistence>();
        services.AddSingleton<IDomainModelCollection>(sp =>
            sp.GetRequiredService<MigrationConflictPersistence>()
        );
        // RA-872: written by the migration next to the conflicts, whichever phase runs it.
        services.AddSingleton<InterimSiteRenumberingPersistence>();
        services.AddSingleton<IDomainModelCollection>(sp =>
            sp.GetRequiredService<InterimSiteRenumberingPersistence>()
        );

        services.AddSingleton<IDomainModelSchemaStatus, DomainModelSchemaStatus>();
        services
            .AddHealthChecks()
            .AddCheck<DomainModelSchemaHealthCheck>("domain-model-schema", tags: ["ready"]);

        // RA-931: the admin API's comparison of an application with the model reads only what this phase creates, so
        // it is there wherever the collections are, production included, whatever the later phases' flags. It only
        // reads. The reconciler shares the comparer, so AddReconciliation adds the same parts with TryAdd.
        services.TryAddSingleton<ApplicationGroupStores>();
        services.TryAddSingleton<ApplicationReadModel>();
        services.TryAddSingleton<ApplicationComparer>();
        services.TryAddSingleton<ModelComparisonService>();
    }

    // Phase 2, "Seed dual-write". Seed always takes an ISeedDualWriter; with the flag off it is a no-op.
    private static void AddSeedDualWrite(IServiceCollection services, bool enabled)
    {
        if (!enabled)
        {
            services.AddSingleton<ISeedDualWriter, NoOpSeedDualWriter>();
            return;
        }

        services.AddSingleton<SeedModelStores>();
        services.AddSingleton<SeedDualWriteMetrics>();
        // The seed writes the initial Application version through the migrator, RA-705.
        services.TryAddSingleton<ApplicationGroupStores>();
        services.TryAddSingleton<IApplicationGroupMigrator, ApplicationGroupMigrator>();
        services.AddSingleton<ISeedDualWriter, SeedDualWriter>();
    }

    // Phase 3, "Full dual-write". Every write path takes an IDualWriteUnitOfWork; with the flag off it runs
    // the legacy write alone, exactly as before.
    private static void AddDualWrite(IServiceCollection services, bool enabled, bool sendRenumberings)
    {
        if (!enabled)
        {
            services.AddSingleton<IDualWriteUnitOfWork, LegacyOnlyUnitOfWork>();
            services.AddSingleton<IModelInterimSiteNumbers, NoModelInterimSiteNumbers>();
            services.AddSingleton<IRegistrationNumberRules, LegacyRegistrationNumberRules>();
            return;
        }

        services.AddSingleton<DualWriteMetrics>();
        services.TryAddSingleton<ApplicationGroupStores>();
        services.TryAddSingleton<IApplicationGroupMigrator, ApplicationGroupMigrator>();
        services.AddSingleton<IApplicationModelSync, ApplicationModelSync>();
        services.AddSingleton<IModelInterimSiteNumbers, ModelInterimSiteNumbers>();
        services.AddSingleton<IRegistrationNumberRules, RegistrationNumberRules>();
        services.AddSingleton<IDualWriteUnitOfWork, DualWriteUnitOfWork>();
        // RA-872: from here on the migrator can renumber interim sites, and records each one. Case Management is told
        // about them only once DomainModel:InterimSiteRenumbering:SendEnabled is on.
        if (!sendRenumberings)
        {
            return;
        }
        services.AddSingleton<InterimSiteRenumberingSender>();
        services.AddSingleton<InterimSiteRenumberingHealth>();
        services.AddHostedService<InterimSiteRenumberingSenderService>();
        // Degraded, never Unhealthy, while Case Management has still to be told; must be Healthy before phase 5.
        services
            .AddHealthChecks()
            .AddCheck<InterimSiteRenumberingHealthCheck>("interim-site-renumbering", tags: ["ready"]);
    }

    // Phase 4: the background migration, and the readiness signal that shows a group it could not migrate.
    private static void AddMigration(IServiceCollection services, bool enabled)
    {
        if (!enabled)
        {
            return;
        }

        services.AddSingleton<DomainModelMigrationPersistence>();
        services.AddSingleton<IDomainModelMigrationStatus, DomainModelMigrationStatus>();
        services
            .AddHealthChecks()
            .AddCheck<DomainModelMigrationHealthCheck>("domain-model-migration", tags: ["ready"]);
        services.AddHostedService<DomainModelMigrationService>();
        // RA-706: backfill application.createdAt from legacy documents
        services.AddSingleton<ApplicationCreatedAtBackfill>();
        services.AddHostedService<ApplicationCreatedAtBackfillService>();
        // RA-868: backfill interim sites' status history from legacy documents
        services.AddSingleton<InterimSiteStatusHistoryBackfill>();
        services.AddHostedService<InterimSiteStatusHistoryBackfillService>();
        // RA-869: backfill the per-application interim-site withdrawal cause from legacy documents
        services.AddSingleton<WithdrawalCauseBackfill>();
        services.AddHostedService<WithdrawalCauseBackfillService>();
        // RA-870: backfill organisation numbers from legacy applications
        services.AddSingleton<OrganisationNumberBackfill>();
        services.AddHostedService<OrganisationNumberBackfillService>();
        // RA-872: record for Case Management the interim sites renumbered before the migration recorded them
        services.TryAddSingleton<ApplicationGroupStores>();
        services.AddSingleton<InterimSiteRenumberingBackfill>();
        services.AddHostedService<InterimSiteRenumberingBackfillService>();
    }

    // Phase 4: the projection the reads will switch to, and the report comparing it with the legacy documents.
    private static void AddReconciliation(IServiceCollection services, bool enabled)
    {
        if (!enabled)
        {
            return;
        }

        services.TryAddSingleton<ApplicationGroupStores>();
        services.TryAddSingleton<ApplicationReadModel>();
        services.TryAddSingleton<ApplicationComparer>();
        services.AddSingleton<ApplicationReconciler>();
        services.AddHostedService<DomainModelReconciliationService>();
    }

    // Phase 5, "Switch reads": switches the IApplicationReader implementation based on the configuration.
    private static void AddReadFromModel(IServiceCollection services, bool enabled)
    {
        if (!enabled)
        {
            services.AddSingleton<IApplicationReader, LegacyApplicationReader>();
            return;
        }

        services.TryAddSingleton<ApplicationGroupStores>();
        services.TryAddSingleton<ApplicationReadModel>();
        services.AddSingleton<IApplicationReader, ModelApplicationReader>();
    }

    // Phase 6, "Cut": replaces legacy persistence with model-backed persistence and registers the flush mechanism.
    // The cut serves every application read and write from the model; the unit of work picks up CutFlush through its optional constructor parameter.
    private static void AddCut(IServiceCollection services, bool legacyWrites)
    {
        if (legacyWrites)
        {
            return;
        }

        services.TryAddSingleton<ApplicationGroupStores>();
        services.TryAddSingleton<ApplicationReadModel>();
        services.AddSingleton<CutStagingPersistence>();
        services.AddSingleton<CutFlush>();
        services.AddSingleton<Func<CutFlush>>(sp => () => sp.GetRequiredService<CutFlush>());

        services.Replace(
            ServiceDescriptor.Singleton<
                IAccreditationApplicationPersistence,
                ModelBackedApplicationPersistence
            >()
        );
        // The persistence now projects from the model itself; write responses are read back from it after the commit.
        services.Replace(
            ServiceDescriptor.Singleton<IApplicationReader, CutApplicationReader>()
        );
    }

    // A flag that is on needs its prerequisite on too.
    private static void Require(bool flag, string name, bool prerequisite, string prerequisiteName, string reason)
    {
        if (flag && !prerequisite)
        {
            throw new InvalidOperationException(
                $"DomainModel:{name} needs DomainModel:{prerequisiteName}: {reason}"
            );
        }
    }

    private static void AddVersioned<TEntity, TPersistence>(IServiceCollection services)
        where TEntity : VersionedEntityBase
        where TPersistence : class, IVersionedPersistence<TEntity>
    {
        services.AddSingleton<IVersionedPersistence<TEntity>, TPersistence>();
        services.AddSingleton<IDomainModelCollection>(sp =>
            sp.GetRequiredService<IVersionedPersistence<TEntity>>()
        );
    }
}
