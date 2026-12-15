using EprRegisterEnrolBackend.DomainModel.Cut;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel.DualWrite;

/// <summary>
/// <c>DomainModel:DualWrite</c> on: the work runs in one transaction, and any failure rolls it all back, is
/// logged once and counted, and answers 500. See <see cref="IDualWriteUnitOfWork"/>. Before the work, the
/// application's registration group is migrated in the same transaction if it is not already (§6.2
/// ensure-migrated), and after it the model is brought in line with what the work wrote (B8c), so no write path has to
/// remember either. With LegacyWrites off (RA-706) the work's writes are staged and the cut's flush brings every staged application into the model before the commit, instead of the sync of this one application.
/// </summary>
public sealed class DualWriteUnitOfWork(
    IMongoDbClientFactory clientFactory,
    IApplicationGroupMigrator migrator,
    IApplicationModelSync sync,
    DualWriteMetrics metrics,
    ILogger<DualWriteUnitOfWork> logger,
    CutFlush? cutFlush = null
) : IDualWriteUnitOfWork
{
    public async Task<IResult> RunAsync(
        string operation,
        string applicationId,
        Func<IClientSessionHandle?, CancellationToken, Task<IResult>> work,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            return await RunWithRetryAsync(operation, applicationId, work, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DualWriteAbortedException ex)
        {
            // The work chose to refuse: everything is rolled back and the caller gets the work's own answer. Not a
            // fault, so not counted; the message is not logged, as it can name ids.
            logger.LogInformation(
                "Dual-write {Operation} was aborted by its work and rolled back: application {ApplicationId}",
                operation,
                applicationId
            );
            return ex.Result;
        }
        catch (DomainRuleViolationException ex)
        {
            // A rule, not a fault: every retry fails the same way, so the caller is told which rule, not asked to
            // try again. The rule is a fixed code; the message, which can name ids, is not logged.
            metrics.RecordFailure(operation);
            logger.LogWarning(
                "Dual-write {Operation} broke the rule {Rule} and was rolled back: application {ApplicationId}",
                operation,
                ex.Rule,
                applicationId
            );
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "The change breaks a rule of the domain model.",
                extensions: new Dictionary<string, object?> { ["rule"] = ex.Rule.ToString() }
            );
        }
        catch (Exception ex)
        {
            metrics.RecordFailure(operation);
            // Ids, the error kind and the method that threw only; the exception is not logged (see MongoErrors.Kind).
            logger.LogError(
                "Dual-write {Operation} failed and was rolled back: application {ApplicationId}, error {Error}",
                operation,
                applicationId,
                MongoErrors.Describe(ex)
            );
            return Results.Problem(
                statusCode: StatusCodes.Status500InternalServerError,
                title: "The change could not be saved."
            );
        }
    }

    private async Task<IResult> RunWithRetryAsync(
        string operation,
        string applicationId,
        Func<IClientSessionHandle?, CancellationToken, Task<IResult>> work,
        CancellationToken cancellationToken
    )
    {
        // Set by each attempt, so only the attempt that committed is logged.
        IReadOnlyList<MigrationConflict> conflicts = [];
        var committed = await InsertRaceRetry.RunInTransactionAsync(
            clientFactory,
            async (session, token) =>
            {
                cutFlush?.Begin(session);

                // An id that is not an ObjectId matches no application; the work answers its own 404.
                if (!ObjectId.TryParse(applicationId, out var id))
                {
                    var answered = await work(session, token);
                    if (cutFlush is not null)
                    {
                        conflicts = await cutFlush.FlushAsync(session, token);
                    }
                    return answered;
                }

                var migration = await migrator.EnsureMigratedAsync(id, session, token);
                conflicts = migration.Conflicts;
                var result = await work(session, token);
                if (cutFlush is null)
                {
                    await sync.SyncAsync(id, session, token);
                }
                else
                {
                    conflicts = [.. conflicts, .. await cutFlush.FlushAsync(session, token)];
                }
                return result;
            },
            attempt =>
                logger.LogWarning(
                    "Dual-write {Operation} lost an insert race and will retry: application {ApplicationId}, attempt {Attempt}",
                    operation,
                    applicationId,
                    attempt
                ),
            cancellationToken
        );
        // An application's conflicts can come from both the ensure-migrated step and the cut's flush.
        logger.LogRecorded(conflicts.DistinctBy(c => c.Id));
        return committed;
    }
}
