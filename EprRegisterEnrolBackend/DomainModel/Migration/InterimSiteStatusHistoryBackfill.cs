using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Entities.Sections;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel.Migration;

/// <summary>Results of the interim site status history backfill (RA-868).</summary>
public sealed record StatusHistoryBackfillResult(int Filled, int Conflicts, int Failed);

/// <summary>
/// RA-868: Application versions written before the model held interim sites' status history get it from the legacy
/// application, as a new version. The migration skips applications already in the model, so it cannot do this.
/// Only an empty history is filled, so a rerun changes nothing and a history the model holds is never replaced.
/// </summary>
public sealed class InterimSiteStatusHistoryBackfill(
    IVersionedPersistence<ApplicationEntity> applications,
    IAccreditationApplicationPersistence legacy,
    IMongoDbClientFactory clientFactory,
    ILogger<InterimSiteStatusHistoryBackfill> logger
)
{
    private const int MaxAttempts = 3;

    // Where a legacy document can hold a history: its sites and its saved site versions, each of which holds
    // the interim site list and the older single interim site.
    private static readonly string[] s_historyPaths =
    [
        "overseasSites.sites.interimSites.statusHistory.0",
        "overseasSites.sites.interimSite.statusHistory.0",
        "overseasSites.versions.sites.interimSites.statusHistory.0",
        "overseasSites.versions.sites.interimSite.statusHistory.0",
    ];

    public async Task<StatusHistoryBackfillResult> RunAsync(CancellationToken cancellationToken)
    {
        var filled = 0;
        var conflicts = 0;
        var failed = 0;

        foreach (var id in await LegacyIdsWithHistoryAsync(cancellationToken))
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
                    "InterimSiteStatusHistoryBackfill failed: application {ApplicationId}, error {Error}",
                    id,
                    MongoErrors.Describe(ex)
                );
            }
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "InterimSiteStatusHistoryBackfill complete. Filled: {Filled}, Conflicts: {Conflicts}, Failed: {Failed}",
                filled,
                conflicts,
                failed
            );
        }

        return new StatusHistoryBackfillResult(filled, conflicts, failed);
    }

    private async Task<List<ObjectId>> LegacyIdsWithHistoryAsync(CancellationToken cancellationToken)
    {
        var filter = Builders<BsonDocument>.Filter;
        var documents = await clientFactory
            .GetCollection<BsonDocument>(DomainModelCollections.LegacyApplications)
            .Find(
                filter.Type("_id", BsonType.ObjectId)
                    & filter.Or(s_historyPaths.Select(path => filter.Exists(path)))
            )
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .ToListAsync(cancellationToken);
        return documents.ConvertAll(d => d["_id"].AsObjectId);
    }

    // Whoever wrote the version meanwhile need not have added the history (the created-at backfill does not), so it is
    // read again. FillAsync does nothing when the history is already there.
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
        // Not in the model yet: the migration copies the history with everything else.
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
            new ChangeInfo { Reason = ChangeReason.InterimSiteStatusHistoryBackfilled },
            cancellationToken: cancellationToken
        );
        return true;
    }

    private static bool Fill(AccreditationDetails details, AccreditationApplicationOverseasSites legacySites)
    {
        var changed = false;
        foreach (var entry in details.ApplicationOverseasSites)
        {
            var site = legacySites.Sites.Find(s => s.SiteId == entry.SiteId);
            foreach (var interim in entry.InterimSites)
            {
                changed |= Fill(interim.StatusHistory, site, interim.LegacySiteId);
            }
        }

        foreach (var snapshot in details.OverseasSitesSection?.Versions ?? [])
        {
            var legacySnapshot = legacySites.Versions.Find(v => v.VersionedAt == snapshot.VersionedAt);
            foreach (var submitted in snapshot.Sites)
            {
                var site = legacySnapshot?.Sites.Find(s => s.SiteId == submitted.SiteId);
                foreach (var interim in InterimSites(submitted))
                {
                    changed |= Fill(interim.StatusHistory, site, interim.SiteId);
                }
            }
        }

        return changed;
    }

    private static bool Fill(List<InterimSiteStatusEntry> history, OverseasSiteModel? site, int interimSiteId)
    {
        if (history.Count > 0 || site is null)
        {
            return false;
        }

        var interim = site
            .InterimSites.Append(site.InterimSite)
            .FirstOrDefault(i => i?.SiteId == interimSiteId && i.StatusHistory.Count > 0);
        if (interim is null)
        {
            return false;
        }

        history.AddRange(LegacyApplicationMapper.ToStatusHistory(interim));
        return true;
    }

    private static IEnumerable<SubmittedInterimSite> InterimSites(SubmittedOverseasSite site) =>
        site.InterimSite is null ? site.InterimSites : site.InterimSites.Append(site.InterimSite);
}

/// <summary>
/// RA-868: runs the status history backfill in the background at startup. A failed run does not stop the backend:
/// it is safe to repeat and runs again at the next startup.
/// </summary>
public sealed class InterimSiteStatusHistoryBackfillService(
    IServiceProvider services,
    ILogger<InterimSiteStatusHistoryBackfillService> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield so host startup is never held up.
        await Task.Yield();
        try
        {
            await services.GetRequiredService<InterimSiteStatusHistoryBackfill>().RunAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(
                "InterimSiteStatusHistoryBackfill stopped: error {Error}",
                MongoErrors.Describe(ex)
            );
        }
    }
}
