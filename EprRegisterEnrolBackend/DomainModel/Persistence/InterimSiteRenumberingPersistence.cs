using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel.Persistence;

/// <summary>
/// RA-872: the <c>interimSiteRenumberings</c> collection, the interim sites the migration renumbered that Case
/// Management has still to be told about (<see cref="InterimSiteRenumbering"/>).
/// </summary>
public class InterimSiteRenumberingPersistence(
    IMongoDbClientFactory connectionFactory,
    ILoggerFactory loggerFactory
)
    : DomainModelPersistence<InterimSiteRenumbering>(
        connectionFactory,
        DomainModelCollections.InterimSiteRenumberings,
        loggerFactory
    )
{
    /// <summary>Written in the migration's transaction, next to the conflicts that record the same renumberings.</summary>
    public async Task InsertManyAsync(
        IReadOnlyCollection<InterimSiteRenumbering> renumberings,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default
    )
    {
        if (renumberings.Count > 0)
        {
            await Collection.InsertManyAsync(session, renumberings, cancellationToken: cancellationToken);
        }
    }

    /// <summary>
    /// Records <paramref name="renumbering"/> unless one is already held for the same interim site, so the backfill
    /// can be repeated. True when it was recorded now.
    /// </summary>
    public async Task<bool> InsertIfAbsentAsync(
        InterimSiteRenumbering renumbering,
        CancellationToken cancellationToken = default
    )
    {
        var filter = Builders<InterimSiteRenumbering>.Filter;
        var result = await Collection.UpdateOneAsync(
            filter.Eq(r => r.RegistrationId, renumbering.RegistrationId)
                & filter.Eq(r => r.OverseasSiteId, renumbering.OverseasSiteId)
                & filter.Eq(r => r.OldSiteNumber, renumbering.OldSiteNumber),
            Builders<InterimSiteRenumbering>
                .Update.SetOnInsert(r => r.ReExRegistrationId, renumbering.ReExRegistrationId)
                .SetOnInsert(r => r.OrsId, renumbering.OrsId)
                .SetOnInsert(r => r.NewSiteNumber, renumbering.NewSiteNumber)
                .SetOnInsert(r => r.ApplicationIds, renumbering.ApplicationIds)
                .SetOnInsert(r => r.Status, renumbering.Status)
                .SetOnInsert(r => r.Attempts, renumbering.Attempts)
                .SetOnInsert(r => r.RecordedAt, renumbering.RecordedAt),
            new UpdateOptions { IsUpsert = true },
            cancellationToken
        );
        return result.UpsertedId is not null;
    }

    protected override List<CreateIndexModel<InterimSiteRenumbering>> DefineIndexes(
        IndexKeysDefinitionBuilder<InterimSiteRenumbering> builder
    ) =>
        [
            // One per interim site: the migration renumbers a legacy number on an ORS once, and the backfill repeats.
            new(
                builder
                    .Ascending(x => x.RegistrationId)
                    .Ascending(x => x.OverseasSiteId)
                    .Ascending(x => x.OldSiteNumber),
                new CreateIndexOptions { Name = "registrationId_overseasSiteId_oldSiteNumber", Unique = true }
            ),
            // The sender's queue and the phase 5 gate's counts.
            new(
                builder.Ascending(x => x.Status).Ascending(x => x.RecordedAt),
                new CreateIndexOptions { Name = "status_recordedAt" }
            ),
        ];
}
