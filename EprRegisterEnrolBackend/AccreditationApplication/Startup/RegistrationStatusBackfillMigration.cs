using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.TestData;
using EprRegisterEnrolBackend.Utils.Mongo;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AccreditationApplication.Startup;

// RA-816: bound from Migrations:Ra816RegistrationStatusBackfill. Every setting defaults off.
public sealed class RegistrationStatusBackfillOptions
{
    public const string SectionName = "Migrations:Ra816RegistrationStatusBackfill";

    // Off: the migration does nothing at all (not even a read).
    public bool Enabled { get; set; }

    // Off (with Enabled on): dry run - logs what it would change, writes nothing.
    public bool Apply { get; set; }

    // Who spot-checked this environment's dry run. Required before Apply takes effect.
    // It is a person's name, so it is never logged.
    public string? SpotCheckConfirmedBy { get; set; }
}

// RA-816: TEMPORARY one-off - remove once every environment has been applied. Before RA-806 the seed wrote every
// registration as Created, whatever ReEx said. This re-reads the status of each current Created version from ReEx and,
// on Apply, writes a new version where ReEx disagrees. Each write is guarded on the version read. A registration whose
// status cannot be read or recognised is logged and skipped, never given a made-up status. A re-run is safe: a
// corrected registration is no longer Created. Accreditations and accreditationApplications are not touched.
//
// Candidates are read once, at startup. ApplicationGroupMigrator (the domain model migration and dual write) creates
// registrations without a status, so as Created: any it creates after that read are missed, though the run logs
// "finished". Apply again after the phase 4 migration completes, and don't remove this before then.
//
// Every instance runs this at once. The version guard keeps the data safe, but with Apply on expect "changed since it
// was read" errors and counts split across the instances' summaries.
//
// Never Apply where the stub ReEx adapter answers: it reports approved for any organisation with no fixture.
public sealed class RegistrationStatusBackfillMigration(
    IServiceProvider serviceProvider,
    IOptions<RegistrationStatusBackfillOptions> options,
    ILogger<RegistrationStatusBackfillMigration> logger
) : BackgroundService
{
    private const string DryRunMode = "DRY RUN";
    private const string ApplyMode = "APPLY";

    private static readonly TimeSpan ScanTimeout = TimeSpan.FromMinutes(2);

    // Lets a test move a registration on between the read and the guarded write.
    internal Func<RegistrationEntity, Task>? BeforeWriteForTest { get; set; }

    internal sealed record RunSummary(
        int Candidates = 0,
        int Unchanged = 0,
        int ToApproved = 0,
        int ToRejected = 0,
        int ToCancelled = 0,
        int ReExErrors = 0,
        int UnknownStatus = 0,
        int VersionConflicts = 0,
        int WriteFailed = 0,
        int SkippedMissingKey = 0,
        int SkippedTestData = 0
    )
    {
        // Changed on Apply; would change on a dry run.
        public int Changed => ToApproved + ToRejected + ToCancelled;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield so host startup is never held up by anything below.
        await Task.Yield();

        // Read once, here: a setting that fails to bind throws on this read, and must not stop the host.
        RegistrationStatusBackfillOptions settings;
        try
        {
            settings = options.Value;
        }
        catch (Exception ex)
        {
            // The type only: the message could echo the bad value.
            logger.LogError(
                "RA-816 {Mode:l}: the settings could not be read, so nothing was done: error={Error}",
                DryRunMode,
                ex.GetType().Name
            );
            return;
        }

        try
        {
            await RunAsync(settings, stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(
                "RA-816 {Mode:l}: registration status backfill failed: error={Error}",
                ModeOf(settings),
                ex.GetType().Name
            );
        }
    }

    // Apply takes effect only with a named reviewer.
    private static bool Applies(RegistrationStatusBackfillOptions settings) =>
        settings.Apply && !string.IsNullOrWhiteSpace(settings.SpotCheckConfirmedBy);

    private static string ModeOf(RegistrationStatusBackfillOptions settings) =>
        Applies(settings) ? ApplyMode : DryRunMode;

    // Extracted so tests can await the run deterministically.
    internal Task<RunSummary> RunAsync(CancellationToken cancellationToken) =>
        RunAsync(options.Value, cancellationToken);

    private async Task<RunSummary> RunAsync(
        RegistrationStatusBackfillOptions settings,
        CancellationToken cancellationToken
    )
    {
        if (!settings.Enabled)
            return new RunSummary();

        var apply = Applies(settings);
        var mode = ModeOf(settings);
        if (settings.Apply && !apply)
            logger.LogError(
                "RA-816 {Mode:l}: Apply is set without SpotCheckConfirmedBy, so this is a dry run",
                mode
            );

        var store = serviceProvider.GetRequiredService<RegistrationVersionStore>();
        var reEx = serviceProvider.GetRequiredService<IReExApiAdapter>();

        var registrations = await store.Versions.FindAllCurrentAsync(
            Builders<RegistrationEntity>.Filter.Eq(x => x.Status, RegistrationStatus.Created),
            cancellationToken: cancellationToken,
            maxTime: ScanTimeout
        );
        logger.LogInformation(
            "RA-816 {Mode:l}: starting: candidates={Candidates}",
            mode,
            registrations.Count
        );
        var reExOrganisationIds = await ReExOrganisationIdsAsync(registrations, cancellationToken);

        var summary = new RunSummary(Candidates: registrations.Count);
        try
        {
            foreach (var registration in registrations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                summary = await BackfillAsync(
                    store,
                    reEx,
                    registration,
                    reExOrganisationIds.GetValueOrDefault(registration.OrganisationId),
                    apply,
                    summary,
                    cancellationToken
                );
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogSummary(LogLevel.Warning, mode, "cancelled part-way", summary);
            throw;
        }

        LogSummary(LogLevel.Information, mode, "finished", summary);
        return summary;
    }

    private async Task<Dictionary<ObjectId, string>> ReExOrganisationIdsAsync(
        List<RegistrationEntity> registrations,
        CancellationToken cancellationToken
    )
    {
        var organisations = await serviceProvider
            .GetRequiredService<IMongoDbClientFactory>()
            .GetCollection<OrganisationEntity>(DomainModelCollections.Organisations)
            .Find(
                Builders<OrganisationEntity>.Filter.In(
                    x => x.Id,
                    registrations.Select(r => r.OrganisationId).Distinct()
                ),
                new FindOptions { MaxTime = ScanTimeout }
            )
            .ToListAsync(cancellationToken);
        return organisations.ToDictionary(o => o.Id, o => o.ReExOrganisationId);
    }

    private async Task<RunSummary> BackfillAsync(
        RegistrationVersionStore store,
        IReExApiAdapter reEx,
        RegistrationEntity registration,
        string? reExOrganisationId,
        bool apply,
        RunSummary summary,
        CancellationToken cancellationToken
    )
    {
        var mode = apply ? ApplyMode : DryRunMode;
        var id = registration.EntityId;
        var number = registration.RegistrationNumber;

        if (
            string.IsNullOrWhiteSpace(reExOrganisationId)
            || string.IsNullOrWhiteSpace(registration.ReExRegistrationId)
        )
        {
            logger.LogError(
                "RA-816 {Mode:l}: skipped, no ReEx organisation or registration id: id={Id} registrationNumber={Number}",
                mode,
                id,
                number
            );
            return summary with { SkippedMissingKey = summary.SkippedMissingKey + 1 };
        }

        // The RA-646 accreditation API fixtures (organisations 99xxxx) have made-up ReEx ids that ReEx answers with
        // 404, so a lookup could only ever log an Error. They are not real registrations: leave them as they are.
        if (AccreditationApiTestData.IsTestDataRegistration(registration.ReExRegistrationId))
        {
            logger.LogInformation(
                "RA-816 {Mode:l}: skipped, RA-646 test data has no ReEx registration: id={Id} registrationNumber={Number}",
                mode,
                id,
                number
            );
            return summary with { SkippedTestData = summary.SkippedTestData + 1 };
        }

        RegistrationStatus status;
        try
        {
            var raw = await reEx.GetRawRegistrationStatusAsync(
                reExOrganisationId,
                registration.ReExRegistrationId,
                cancellationToken
            );
            if (!raw.IsSuccess)
            {
                logger.LogError(
                    "RA-816 {Mode:l}: skipped, ReEx lookup failed: id={Id} registrationNumber={Number} kind={Kind} statusCode={StatusCode}",
                    mode,
                    id,
                    number,
                    raw.Error?.Kind,
                    raw.StatusCode
                );
                return summary with { ReExErrors = summary.ReExErrors + 1 };
            }

            var mapped = ReExRegistrationStatusMapper.Map(
                raw.Value,
                reExOrganisationId,
                registration.ReExRegistrationId,
                logger
            );
            if (!mapped.IsSuccess)
            {
                logger.LogError(
                    "RA-816 {Mode:l}: skipped, ReEx status missing or unrecognised: id={Id} registrationNumber={Number}",
                    mode,
                    id,
                    number
                );
                return summary with { UnknownStatus = summary.UnknownStatus + 1 };
            }

            status = mapped.Value;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(
                "RA-816 {Mode:l}: skipped, ReEx lookup threw: id={Id} registrationNumber={Number} error={Error}",
                mode,
                id,
                number,
                ex.GetType().Name
            );
            return summary with { ReExErrors = summary.ReExErrors + 1 };
        }

        if (status == RegistrationStatus.Created)
        {
            logger.LogInformation(
                "RA-816 {Mode:l}: id={Id} registrationNumber={Number} version={Version} unchanged",
                mode,
                id,
                number,
                registration.Version
            );
            return summary with { Unchanged = summary.Unchanged + 1 };
        }

        logger.LogInformation(
            "RA-816 {Mode:l}: id={Id} registrationNumber={Number} version={Version} Created -> {Status}",
            mode,
            id,
            number,
            registration.Version,
            status
        );

        if (apply)
        {
            try
            {
                if (BeforeWriteForTest is not null)
                    await BeforeWriteForTest(registration);

                var readVersion = registration.Version;
                registration.Status = status;
                await store.Versions.UpdateAsync(
                    registration,
                    readVersion,
                    new ChangeInfo
                    {
                        Reason = ChangeReason.ReExRefresh,
                        Details = new Dictionary<string, string>
                        {
                            ["from"] = nameof(RegistrationStatus.Created),
                            ["to"] = status.ToString(),
                            ["reason"] = "RA-816",
                        },
                    },
                    cancellationToken: cancellationToken
                );
            }
            catch (VersionConflictException)
            {
                logger.LogError(
                    "RA-816 {Mode:l}: skipped, the registration changed since it was read: id={Id} registrationNumber={Number}",
                    mode,
                    id,
                    number
                );
                return summary with { VersionConflicts = summary.VersionConflicts + 1 };
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(
                    "RA-816 {Mode:l}: write failed: id={Id} registrationNumber={Number} error={Error}",
                    mode,
                    id,
                    number,
                    ex.GetType().Name
                );
                return summary with { WriteFailed = summary.WriteFailed + 1 };
            }
        }

        return status switch
        {
            RegistrationStatus.Approved => summary with { ToApproved = summary.ToApproved + 1 },
            RegistrationStatus.Rejected => summary with { ToRejected = summary.ToRejected + 1 },
            _ => summary with { ToCancelled = summary.ToCancelled + 1 },
        };
    }

    private void LogSummary(LogLevel level, string mode, string state, RunSummary s) =>
        logger.Log(
            level,
            "RA-816 {Mode:l}: {State:l}: candidates={Candidates} unchanged={Unchanged} {ChangedLabel:l}={Changed} to-approved={ToApproved} to-rejected={ToRejected} to-cancelled={ToCancelled} reex-error={ReExErrors} unknown-status={UnknownStatus} version-conflict={VersionConflicts} write-failed={WriteFailed} skipped-missing-key={SkippedMissingKey} skipped-test-data={SkippedTestData}",
            mode,
            state,
            s.Candidates,
            s.Unchanged,
            mode == ApplyMode ? "changed" : "would-change",
            s.Changed,
            s.ToApproved,
            s.ToRejected,
            s.ToCancelled,
            s.ReExErrors,
            s.UnknownStatus,
            s.VersionConflicts,
            s.WriteFailed,
            s.SkippedMissingKey,
            s.SkippedTestData
        );
}
