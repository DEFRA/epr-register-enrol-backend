using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.Utils.Mongo;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel.Diagnostics;

/// <summary>
/// RA-929: nobody can read the production database, so this runs the <see cref="PreMigrationChecks"/> and the legacy
/// data survey once at startup, when <see cref="DomainModelConfig.PreMigrationChecksEnabled"/> is set, and logs
/// the results, one line per check, for someone to read before the phase 4 migration is turned on.
/// It only reads. Unlike <see cref="DomainModelDiagnosticsService"/> it never runs the transaction smoke test, which
/// writes throwaway data. It logs counts and ids only, never a value, and never stops the host: a failure is logged and
/// the other checks carry on.
/// </summary>
public class PreMigrationChecksService(
    IMongoDbClientFactory mongo,
    IOptions<DomainModelConfig> config,
    ILogger<PreMigrationChecksService> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield so host startup is never held up by anything below.
        await Task.Yield();
        await RunAsync(stoppingToken);
    }

    // About 10 KB a line (an id and its comma are 25 characters), as the README asks of a job's log lines.
    private const int IdsPerLine = 350;

    // Extracted so tests can await it deterministically.
    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        if (!config.Value.PreMigrationChecksEnabled)
        {
            return;
        }

        try
        {
            var applications = mongo.GetCollection<BsonDocument>(
                DomainModelCollections.LegacyApplications
            );

            // The survey has its own try, so one that fails does not stop the checks, and the same bounds as the checks.
            string? survey = null;
            try
            {
                var report = await LegacyDataSurvey.RunAsync(
                    applications,
                    cancellationToken,
                    PreMigrationChecks.QueryTimeout,
                    oneAtATime: true
                );
                survey = report.ToLogLine();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The exception type only, never its message: the log must hold no data. (S6667 asks for the exception.)
#pragma warning disable S6667
                logger.LogError("DomainModelPreMigration survey failed error={ErrorKind}", ex.GetType().Name);
#pragma warning restore S6667
            }

            var results = await PreMigrationChecks.RunAsync(applications, cancellationToken);

            // The summary first (README, logging from one-off jobs): the outcome is in the log even if the detail is not.
            logger.LogInformation(
                "DomainModelPreMigration complete checks={Checks} withFindings={WithFindings} failed={Failed}",
                results.Count,
                results.Count(r => r.ErrorKind is null && r.Count > 0),
                results.Count(r => r.ErrorKind is not null)
            );

            if (survey is not null)
            {
                logger.LogInformation("DomainModelPreMigration survey {Report}", survey);
            }

            foreach (var result in results)
            {
                Log(result);
            }
        }
        catch (OperationCanceledException)
        {
            // Host is shutting down.
        }
        catch (Exception ex)
        {
            // The exception type only, never its message: the log must hold no data. (S6667 asks for the exception.)
#pragma warning disable S6667
            logger.LogError("DomainModelPreMigration failed error={ErrorKind}", ex.GetType().Name);
#pragma warning restore S6667
        }
    }

    internal void Log(PreMigrationCheckResult result)
    {
        if (result.ErrorKind is not null)
        {
            logger.LogError(
                "DomainModelPreMigration check={Check} name=\"{Name}\" failed error={ErrorKind}",
                result.Check,
                result.Name,
                result.ErrorKind
            );
            return;
        }

        // A warning when there is something to look at, so it stands out from the clean checks.
        var level = result.Count > 0 ? LogLevel.Warning : LogLevel.Information;

        // Every id is logged, in lines of IdsPerLine so none is long enough to be cut off. A check with no ids still
        // logs one line.
        var lines = result.ApplicationIds.Chunk(IdsPerLine).Select(chunk => string.Join(",", chunk)).ToList();
        if (lines.Count == 0)
        {
            lines.Add("");
        }

        for (var i = 0; i < lines.Count; i++)
        {
            logger.Log(
                level,
                "DomainModelPreMigration check={Check} name=\"{Name}\" count={Count} idCount={IdCount} part={Part}/{Parts} ids={Ids}",
                result.Check,
                result.Name,
                result.Count,
                result.ApplicationIds.Count,
                i + 1,
                lines.Count,
                lines[i]
            );
        }
    }
}
