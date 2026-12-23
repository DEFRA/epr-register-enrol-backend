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

    /// <summary>
    /// The pending renumberings least recently tried first (never tried before any tried), then the oldest, at most
    /// <paramref name="limit"/>, for the sender. A row that keeps failing goes to the back, so it cannot starve the rest.
    /// </summary>
    public Task<List<InterimSiteRenumbering>> ListPendingAsync(int limit, CancellationToken cancellationToken = default) =>
        Collection
            .Find(Builders<InterimSiteRenumbering>.Filter.Eq(r => r.Status, InterimSiteRenumberingStatus.Pending))
            .SortBy(r => r.LastAttemptAt)
            .ThenBy(r => r.RecordedAt)
            .Limit(limit)
            .ToListAsync(cancellationToken);

    /// <summary>
    /// Records one send of a pending renumbering: its new status, why it did not settle (null when it did), one more
    /// attempt, and when it was done. Only while it is still pending, so a second sender's result never replaces a
    /// first's.
    /// </summary>
    public Task RecordSendAsync(
        InterimSiteRenumbering renumbering,
        InterimSiteRenumberingStatus status,
        string? lastError,
        DateTime now,
        CancellationToken cancellationToken = default
    )
    {
        var filter = Builders<InterimSiteRenumbering>.Filter;
        var update = Builders<InterimSiteRenumbering>
            .Update.Set(r => r.Status, status)
            .Set(r => r.LastError, lastError)
            .Set(r => r.LastAttemptAt, now)
            .Inc(r => r.Attempts, 1);
        if (status == InterimSiteRenumberingStatus.Done)
        {
            update = update.Set(r => r.DoneAt, now);
        }
        return Collection.UpdateOneAsync(
            filter.Eq(r => r.Id, renumbering.Id) & filter.Eq(r => r.Status, InterimSiteRenumberingStatus.Pending),
            update,
            cancellationToken: cancellationToken
        );
    }

    /// <summary>RA-872's final resend: every renumbering done before <paramref name="cutoff"/> back to pending.</summary>
    public async Task<long> RequeueDoneBeforeAsync(DateTime cutoff, CancellationToken cancellationToken = default)
    {
        var filter = Builders<InterimSiteRenumbering>.Filter;
        var result = await Collection.UpdateManyAsync(
            filter.Eq(r => r.Status, InterimSiteRenumberingStatus.Done) & filter.Lt(r => r.DoneAt, cutoff),
            Builders<InterimSiteRenumbering>.Update.Set(r => r.Status, InterimSiteRenumberingStatus.Pending),
            cancellationToken: cancellationToken
        );
        return result.ModifiedCount;
    }

    /// <summary>How many are still pending, and how many need attention.</summary>
    public async Task<(long Pending, long NeedsAttention)> CountUnsettledAsync(
        CancellationToken cancellationToken = default
    )
    {
        var filter = Builders<InterimSiteRenumbering>.Filter;
        var pending = await Collection.CountDocumentsAsync(
            filter.Eq(r => r.Status, InterimSiteRenumberingStatus.Pending),
            cancellationToken: cancellationToken
        );
        var needsAttention = await Collection.CountDocumentsAsync(
            filter.Eq(r => r.Status, InterimSiteRenumberingStatus.NeedsAttention),
            cancellationToken: cancellationToken
        );
        return (pending, needsAttention);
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
                builder.Ascending(x => x.Status).Ascending(x => x.LastAttemptAt).Ascending(x => x.RecordedAt),
                new CreateIndexOptions { Name = "status_lastAttemptAt_recordedAt" }
            ),
        ];
}
