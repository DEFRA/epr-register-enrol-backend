using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel.Persistence;

/// <summary>The <c>migrationConflicts</c> collection: what the migration could not settle by rule (§6.1).</summary>
public class MigrationConflictPersistence(
    IMongoDbClientFactory connectionFactory,
    ILoggerFactory loggerFactory
)
    : DomainModelPersistence<MigrationConflict>(
        connectionFactory,
        DomainModelCollections.MigrationConflicts,
        loggerFactory
    )
{
    public async Task InsertManyAsync(
        IReadOnlyCollection<MigrationConflict> conflicts,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default
    )
    {
        if (conflicts.Count > 0)
        {
            await Collection.InsertManyAsync(
                session,
                conflicts,
                cancellationToken: cancellationToken
            );
        }
    }

    /// <summary>RA-872: every conflict of <paramref name="kind"/>, for a backfill that reads them all once.</summary>
    public Task<List<MigrationConflict>> ListByKindAsync(
        MigrationConflictKind kind,
        CancellationToken cancellationToken = default
    ) =>
        Collection
            .Find(Builders<MigrationConflict>.Filter.Eq(c => c.Kind, kind))
            .ToListAsync(cancellationToken);

    /// <summary>
    /// The conflicts recorded for the application, as their id and kind: the reconciler needs the kinds, and the admin
    /// comparison (RA-931) names each conflict too.
    /// </summary>
    public Task<List<MigrationConflictRef>> ForApplicationAsync(
        ObjectId applicationId,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default
    ) =>
        Collection
            .Find(
                session,
                Builders<MigrationConflict>.Filter.AnyEq(c => c.ApplicationIds, applicationId)
            )
            .SortBy(c => c.Id)
            .Project(c => new MigrationConflictRef(c.Id, c.Kind))
            .ToListAsync(cancellationToken);

    /// <summary>
    /// RA-931: every conflict that names the application, as the admin conflict search does: it lists the application or
    /// kept its values (<c>winnerApplicationId</c>). Separate from <see cref="ForApplicationAsync"/>, which decides what
    /// the reconciler accepts and so must not change.
    /// </summary>
    public Task<List<MigrationConflictRef>> NamingApplicationAsync(
        ObjectId applicationId,
        CancellationToken cancellationToken = default
    ) =>
        Collection
            .Find(
                Builders<MigrationConflict>.Filter.AnyEq(c => c.ApplicationIds, applicationId)
                    | Builders<MigrationConflict>.Filter.Eq(c => c.WinnerApplicationId, applicationId)
            )
            .SortBy(c => c.Id)
            .Project(c => new MigrationConflictRef(c.Id, c.Kind))
            .ToListAsync(cancellationToken);

    /// <summary>Whether a conflict of <paramref name="kind"/> is already recorded for the application.</summary>
    public Task<bool> ExistsAsync(
        MigrationConflictKind kind,
        ObjectId applicationId,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default
    ) =>
        Collection
            .Find(
                session,
                Builders<MigrationConflict>.Filter.Eq(c => c.Kind, kind)
                    & Builders<MigrationConflict>.Filter.AnyEq(c => c.ApplicationIds, applicationId)
            )
            .AnyAsync(cancellationToken);

    protected override List<CreateIndexModel<MigrationConflict>> DefineIndexes(
        IndexKeysDefinitionBuilder<MigrationConflict> builder
    ) =>
        [
            new(
                builder.Ascending(x => x.ReExRegistrationId),
                new CreateIndexOptions { Name = "reExRegistrationId" }
            ),
            new(
                builder.Ascending(x => x.ApplicationIds),
                new CreateIndexOptions { Name = "applicationIds" }
            ),
            // RA-823: the admin search's order, most recently recorded first, and the ids its q matches that the
            // indexes above don't hold, so no search sorts or scans every conflict.
            new(
                builder.Descending(x => x.RecordedAt).Descending(x => x.Id),
                new CreateIndexOptions { Name = "recordedAt_id" }
            ),
            new(
                builder.Ascending(x => x.RegistrationId),
                new CreateIndexOptions { Name = "registrationId" }
            ),
            new(
                builder.Ascending(x => x.WinnerApplicationId),
                new CreateIndexOptions { Name = "winnerApplicationId" }
            ),
            new(builder.Ascending(x => x.OrsId), new CreateIndexOptions { Name = "orsId" }),
        ];
}
