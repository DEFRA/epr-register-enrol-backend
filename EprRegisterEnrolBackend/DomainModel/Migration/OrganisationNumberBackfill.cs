using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel.Migration;

/// <summary>Results of the organisation number backfill (RA-870).</summary>
public sealed record OrganisationNumberBackfillResult(int Filled, int Conflicts, int Failed);

/// <summary>
/// RA-870: an Organisation the model copied before it stored organisation numbers has none, and stays that way: the
/// migration skips applications already in the model, and dual-write fills the number only when one of the
/// organisation's applications is next written. This fills it from the legacy applications, which hold it as
/// <c>orgId</c>, so the accreditation API can find the organisation by it (phase 6). Only a missing number is filled,
/// so a rerun changes nothing and a number the model holds is never replaced. Nothing is written to legacy.
/// </summary>
/// <remarks>
/// An organisation is left alone, and counted as a conflict, when its legacy applications disagree on the number or
/// another organisation already holds it. Both are data errors to look at, never to work around.
/// </remarks>
public sealed class OrganisationNumberBackfill(
    IMongoDbClientFactory clientFactory,
    ILogger<OrganisationNumberBackfill> logger
)
{
    private const int BatchSize = 500;

    private sealed record Missing(ObjectId Id, string ReExOrganisationId);

    private enum Outcome
    {
        Skipped,
        Filled,
        Conflict,
        Failed,
    }

    public async Task<OrganisationNumberBackfillResult> RunAsync(CancellationToken cancellationToken)
    {
        var organisations = clientFactory.GetCollection<OrganisationEntity>(
            DomainModelCollections.Organisations
        );
        var outcomes = new List<Outcome>();

        var missing = await organisations
            .Find(Builders<OrganisationEntity>.Filter.Eq(x => x.OrganisationNumber, null))
            .Project(x => new Missing(x.Id, x.ReExOrganisationId))
            .ToListAsync(cancellationToken);

        foreach (var batch in missing.Chunk(BatchSize))
        {
            var numbers = await LegacyNumbersAsync(batch, cancellationToken);
            foreach (var organisation in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                numbers.TryGetValue(organisation.ReExOrganisationId, out var held);
                outcomes.Add(await BackfillAsync(organisations, organisation, held, cancellationToken));
            }
        }

        var result = new OrganisationNumberBackfillResult(
            outcomes.Count(o => o == Outcome.Filled),
            outcomes.Count(o => o == Outcome.Conflict),
            outcomes.Count(o => o == Outcome.Failed)
        );
        logger.LogInformation(
            "OrganisationNumberBackfill complete. Missing: {Missing}, Filled: {Filled}, Conflicts: {Conflicts}, Failed: {Failed}",
            missing.Count,
            result.Filled,
            result.Conflicts,
            result.Failed
        );
        return result;
    }

    private async Task<Outcome> BackfillAsync(
        IMongoCollection<OrganisationEntity> organisations,
        Missing organisation,
        HashSet<int>? held,
        CancellationToken cancellationToken
    )
    {
        if (held is null)
        {
            return Outcome.Skipped;
        }

        if (held.Count > 1)
        {
            logger.LogError(
                "OrganisationNumberBackfill conflict: organisation {OrganisationId} has legacy applications with {Count} different numbers",
                organisation.Id,
                held.Count
            );
            return Outcome.Conflict;
        }

        try
        {
            return await FillAsync(organisations, organisation.Id, held.Single(), cancellationToken)
                ? Outcome.Filled
                : Outcome.Skipped;
        }
        catch (MongoException ex) when (MongoErrors.IsDuplicateKey(ex))
        {
            logger.LogError(
                "OrganisationNumberBackfill conflict: organisation {OrganisationId} has a number another organisation holds",
                organisation.Id
            );
            return Outcome.Conflict;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // One bad document must not stop the rest. Ids and the error kind only: no personal data.
            logger.LogError(
                "OrganisationNumberBackfill failed: organisation {OrganisationId}, error {Error}",
                organisation.Id,
                MongoErrors.Describe(ex)
            );
            return Outcome.Failed;
        }
    }

    // The distinct numbers the legacy applications of each ReEx organisation hold.
    private async Task<Dictionary<string, HashSet<int>>> LegacyNumbersAsync(
        Missing[] batch,
        CancellationToken cancellationToken
    )
    {
        var filter = Builders<BsonDocument>.Filter;
        var documents = await clientFactory
            .GetCollection<BsonDocument>(DomainModelCollections.LegacyApplications)
            .Find(
                filter.In("organisationId", batch.Select(m => m.ReExOrganisationId))
                    & filter.Type("orgId", BsonType.Int32)
            )
            .Project(Builders<BsonDocument>.Projection.Include("organisationId").Include("orgId"))
            .ToListAsync(cancellationToken);

        var numbers = new Dictionary<string, HashSet<int>>();
        foreach (var document in documents)
        {
            var reExOrganisationId = document["organisationId"].AsString;
            if (!numbers.TryGetValue(reExOrganisationId, out var held))
            {
                numbers[reExOrganisationId] = held = [];
            }

            held.Add(document["orgId"].AsInt32);
        }

        return numbers;
    }

    // Guarded on the number still being missing, so a write that lands meanwhile is not overwritten.
    private static async Task<bool> FillAsync(
        IMongoCollection<OrganisationEntity> organisations,
        ObjectId id,
        int organisationNumber,
        CancellationToken cancellationToken
    )
    {
        var result = await organisations.UpdateOneAsync(
            Builders<OrganisationEntity>.Filter.Eq(x => x.Id, id)
                & Builders<OrganisationEntity>.Filter.Eq(x => x.OrganisationNumber, null),
            Builders<OrganisationEntity>.Update.Set(x => x.OrganisationNumber, organisationNumber),
            cancellationToken: cancellationToken
        );
        return result.ModifiedCount > 0;
    }
}

/// <summary>
/// RA-870: runs the organisation number backfill in the background at startup. A failed run does not stop the
/// backend: it is safe to repeat and runs again at the next startup.
/// </summary>
public sealed class OrganisationNumberBackfillService(
    IServiceProvider services,
    ILogger<OrganisationNumberBackfillService> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield so host startup is never held up.
        await Task.Yield();
        try
        {
            await services.GetRequiredService<OrganisationNumberBackfill>().RunAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(
                "OrganisationNumberBackfill stopped: error {Error}",
                MongoErrors.Describe(ex)
            );
        }
    }
}
