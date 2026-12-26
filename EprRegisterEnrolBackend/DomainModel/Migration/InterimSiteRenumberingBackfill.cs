using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel.Migration;

/// <summary>Results of the interim site renumbering backfill (RA-872).</summary>
/// <param name="Recorded">Renumberings recorded by this run.</param>
/// <param name="AlreadyRecorded">Conflicts whose renumbering was already held, by the migration or an earlier run.</param>
/// <param name="Unresolved">Conflicts naming an interim site the model does not hold as renumbered; logged for a person.</param>
public sealed record InterimSiteRenumberingBackfillResult(int Recorded, int AlreadyRecorded, int Unresolved);

/// <summary>
/// RA-872: the migration renumbered interim sites before it recorded them for Case Management (25 on test). Each such
/// renumbering is recorded from its <c>InterimSiteRenumbered</c> conflict: the ORS is the registration's one with the
/// conflict's ORS ID (or, with none, the one without an ORS ID) that holds an interim site renumbered from the
/// conflict's number, and that site's current number is the new one. A renumbering already held is left as it is, so
/// the backfill can be repeated and never undoes the sender's progress.
/// </summary>
public sealed class InterimSiteRenumberingBackfill(
    ApplicationGroupStores stores,
    TimeProvider clock,
    ILogger<InterimSiteRenumberingBackfill> logger
)
{
    public async Task<InterimSiteRenumberingBackfillResult> RunAsync(CancellationToken cancellationToken)
    {
        var recorded = 0;
        var alreadyRecorded = 0;
        var unresolved = 0;
        var sitesByRegistration = new Dictionary<ObjectId, List<OverseasSiteEntity>>();

        foreach (
            var conflict in await stores.Conflicts.ListByKindAsync(
                MigrationConflictKind.InterimSiteRenumbered,
                cancellationToken
            )
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            var renumbering = conflict is { RegistrationId: { } registrationId, SiteNumber: { } oldNumber }
                ? Resolve(conflict, oldNumber, await SitesAsync(registrationId, sitesByRegistration, cancellationToken))
                : null;
            if (renumbering is null)
            {
                // Ids and numbers only: no personal data. A person settles it by hand.
                unresolved++;
                logger.LogError(
                    "InterimSiteRenumberingBackfill could not find the renumbered interim site: conflict {ConflictId}, ORS {OrsId}, number {SiteNumber}",
                    conflict.Id,
                    conflict.OrsId,
                    conflict.SiteNumber
                );
                continue;
            }

            if (await stores.Renumberings.InsertIfAbsentAsync(renumbering, cancellationToken))
            {
                recorded++;
            }
            else
            {
                alreadyRecorded++;
            }
        }

        logger.LogInformation(
            "InterimSiteRenumberingBackfill complete. Recorded: {Recorded}, Already recorded: {AlreadyRecorded}, Unresolved: {Unresolved}",
            recorded,
            alreadyRecorded,
            unresolved
        );
        return new InterimSiteRenumberingBackfillResult(recorded, alreadyRecorded, unresolved);
    }

    private async Task<List<OverseasSiteEntity>> SitesAsync(
        ObjectId registrationId,
        Dictionary<ObjectId, List<OverseasSiteEntity>> cache,
        CancellationToken cancellationToken
    )
    {
        if (!cache.TryGetValue(registrationId, out var sites))
        {
            sites = await stores.OverseasSites.Versions.FindAllCurrentAsync(
                Builders<OverseasSiteEntity>.Filter.Eq(s => s.RegistrationId, registrationId),
                cancellationToken: cancellationToken
            );
            cache[registrationId] = sites;
        }
        return sites;
    }

    // The renumbering the conflict describes, or null when not exactly one ORS holds a site renumbered from its number.
    private InterimSiteRenumbering? Resolve(
        MigrationConflict conflict,
        string oldNumber,
        List<OverseasSiteEntity> sites
    )
    {
        var matches = sites
            .Where(s => s.OrsId == conflict.OrsId)
            .Select(s => (Site: s, Interim: s.InterimSites.Find(i => i.PreviousSiteNumbers.Contains(oldNumber))))
            .Where(m => m.Interim is not null)
            .ToList();
        if (matches is not [var (site, interim)])
        {
            return null;
        }

        return new InterimSiteRenumbering
        {
            Id = ObjectId.GenerateNewId(),
            ReExRegistrationId = conflict.ReExRegistrationId,
            RegistrationId = site.RegistrationId,
            OverseasSiteId = site.EntityId,
            OrsId = site.OrsId,
            OldSiteNumber = oldNumber,
            NewSiteNumber = interim!.SiteNumber,
            ApplicationIds = conflict.ApplicationIds,
            RecordedAt = clock.GetUtcNow().UtcDateTime,
        };
    }
}

/// <summary>
/// RA-872: runs the renumbering backfill in the background at startup. A failed run does not stop the backend: it is
/// safe to repeat and runs again at the next startup.
/// </summary>
public sealed class InterimSiteRenumberingBackfillService(
    IServiceProvider services,
    ILogger<InterimSiteRenumberingBackfillService> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield so host startup is never held up.
        await Task.Yield();
        try
        {
            await services.GetRequiredService<InterimSiteRenumberingBackfill>().RunAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError("InterimSiteRenumberingBackfill stopped: error {Error}", MongoErrors.Describe(ex));
        }
    }
}
