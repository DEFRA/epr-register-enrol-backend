using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel.Migration;

/// <summary>Results of the per-application withdrawal-cause backfill (RA-869).</summary>
public sealed record WithdrawalCauseBackfillResult(int Filled, int Conflicts, int Failed);

/// <summary>
/// RA-869: Application versions written before the model held the per-application interim-site withdrawal cause get
/// it from the legacy application, as a new version. The migration skips applications already in the model
/// (<see cref="ApplicationGroupMigrator"/> returns <c>NothingToDo</c>), so it cannot do this; without the backfill an
/// interim site withdrawn with its ORS before this deploy keeps <see cref="InterimWithdrawalCause.None"/>, and a
/// model-backed re-add or reconciliation would be wrong for it. Only a still-default cause is filled, so a rerun
/// changes nothing and a cause the model already holds is never replaced. The same idempotent, background shape as
/// <see cref="InterimSiteStatusHistoryBackfill"/>.
/// </summary>
public sealed class WithdrawalCauseBackfill(
    IVersionedPersistence<ApplicationEntity> applications,
    IAccreditationApplicationPersistence legacy,
    IMongoDbClientFactory clientFactory,
    ILogger<WithdrawalCauseBackfill> logger
)
{
    private const int MaxAttempts = 3;

    public async Task<WithdrawalCauseBackfillResult> RunAsync(CancellationToken cancellationToken)
    {
        var filled = 0;
        var conflicts = 0;
        var failed = 0;

        foreach (var id in await LegacyIdsWithOrsWithdrawalAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await FillWithRetryAsync(id, cancellationToken))
                {
                    filled++;
                }
            }
            catch (VersionConflictException)
            {
                // Written meanwhile on every attempt; the next startup picks it up.
                conflicts++;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // One bad document must not stop the rest. Ids and the error kind only: no personal data.
                failed++;
                logger.LogError(
                    ex,
                    "WithdrawalCauseBackfill failed: application {ApplicationId}, error {Error}",
                    id,
                    MongoErrors.Describe(ex)
                );
            }
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "WithdrawalCauseBackfill complete. Filled: {Filled}, Conflicts: {Conflicts}, Failed: {Failed}",
                filled,
                conflicts,
                failed
            );
        }

        return new WithdrawalCauseBackfillResult(filled, conflicts, failed);
    }

    // The legacy applications where some ORS's own withdrawal took interim sites: only these carry a WithParentOrs
    // grouping the model must hold, so only these need filling.
    private async Task<List<ObjectId>> LegacyIdsWithOrsWithdrawalAsync(
        CancellationToken cancellationToken
    )
    {
        var filter = Builders<BsonDocument>.Filter;
        var documents = await clientFactory
            .GetCollection<BsonDocument>(DomainModelCollections.LegacyApplications)
            .Find(
                filter.Type("_id", BsonType.ObjectId)
                    & filter.Exists("overseasSites.sites.withdrawnInterimSiteIds.0")
            )
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .ToListAsync(cancellationToken);
        return documents.ConvertAll(d => d["_id"].AsObjectId);
    }

    private async Task<bool> FillWithRetryAsync(ObjectId id, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt < MaxAttempts; attempt++)
        {
            try
            {
                return await FillAsync(id, cancellationToken);
            }
            catch (VersionConflictException)
            {
                // Try again on the newer version.
            }
        }

        return await FillAsync(id, cancellationToken);
    }

    private async Task<bool> FillAsync(ObjectId id, CancellationToken cancellationToken)
    {
        var application = await applications.Versions.GetCurrentAsync(
            id,
            cancellationToken: cancellationToken
        );
        // Not in the model yet: the migration copies the cause with everything else.
        if (application?.Details is not AccreditationDetails details)
        {
            return false;
        }

        var source = await legacy.GetByIdAsync(application.ReExOrganisationId, id.ToString());
        if (source?.OverseasSites is not { } sites || !Fill(details, sites))
        {
            return false;
        }

        await applications.UpdateAsync<AccreditationDetails>(
            application,
            application.Version,
            new ChangeInfo { Reason = ChangeReason.WithdrawalCauseBackfilled },
            cancellationToken: cancellationToken
        );
        return true;
    }

    private static bool Fill(
        AccreditationDetails details,
        AccreditationApplicationOverseasSites legacySites
    )
    {
        var changed = false;
        foreach (var entry in details.ApplicationOverseasSites)
        {
            var site = legacySites.Sites.Find(s => s.SiteId == entry.SiteId);
            if (site is null)
            {
                continue;
            }

            foreach (var interim in entry.InterimSites)
            {
                // Fill only a still-default cause, so a rerun changes nothing and a classified one is never replaced.
                if (interim.WithdrawalCause != InterimWithdrawalCause.None)
                {
                    continue;
                }

                var legacyInterim = InterimSiteSync
                    .All(site)
                    .FirstOrDefault(i => i.SiteId == interim.LegacySiteId);
                if (legacyInterim is null)
                {
                    continue;
                }

                var cause = LegacySiteMapper.WithdrawalCause(site, legacyInterim);
                if (cause != InterimWithdrawalCause.None)
                {
                    interim.WithdrawalCause = cause;
                    changed = true;
                }
            }
        }

        return changed;
    }
}

/// <summary>
/// RA-869: runs the withdrawal-cause backfill in the background at startup. A failed run does not stop the backend:
/// it is safe to repeat and runs again at the next startup.
/// </summary>
public sealed class WithdrawalCauseBackfillService(
    IServiceProvider services,
    ILogger<WithdrawalCauseBackfillService> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield so host startup is never held up.
        await Task.Yield();
        try
        {
            await services.GetRequiredService<WithdrawalCauseBackfill>().RunAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(
                ex,
                "WithdrawalCauseBackfill stopped: error {Error}",
                MongoErrors.Describe(ex)
            );
        }
    }
}
