using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.OrsIdAlignment;

/// <summary>
/// RA-867: one applied ORS ID alignment, kept under the request id Re/Ex sent so a resend is recognised and answered
/// with the same result, and as a record of who applied what and when.
/// </summary>
public sealed class OrsIdAlignmentRecord
{
    [BsonId]
    public required string RequestId { get; init; }

    public required string RegistrationNumber { get; init; }

    /// <summary>A hash of the request body, so a different body under the same request id is refused.</summary>
    public required string BodyHash { get; init; }

    /// <summary>The response body sent when it was applied, as JSON.</summary>
    public required string ResultJson { get; init; }

    public required DateTime AppliedAt { get; init; }

    public string? AppliedBy { get; init; }
}

/// <summary>RA-867: the <c>orsIdAlignments</c> collection, one document per applied request.</summary>
public sealed class OrsIdAlignmentRecordStore(IMongoDbClientFactory connectionFactory, ILoggerFactory loggerFactory)
    : MongoService<OrsIdAlignmentRecord>(connectionFactory, CollectionName, loggerFactory)
{
    public const string CollectionName = "orsIdAlignments";

    public async Task<OrsIdAlignmentRecord?> GetAsync(
        string requestId,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        var filter = Builders<OrsIdAlignmentRecord>.Filter.Eq(r => r.RequestId, requestId);
        var find = session is null ? Collection.Find(filter) : Collection.Find(session, filter);
        return await find.FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Keeps the record in <paramref name="session"/>'s transaction, so it exists only if the alignment committed. A
    /// second record under the same request id is a duplicate key: two resends racing, of which one wins.
    /// </summary>
    public Task InsertAsync(
        OrsIdAlignmentRecord record,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    ) =>
        session is null
            ? Collection.InsertOneAsync(record, cancellationToken: cancellationToken)
            : Collection.InsertOneAsync(session, record, cancellationToken: cancellationToken);

    // The request id is the _id, which Mongo indexes already.
    protected override List<CreateIndexModel<OrsIdAlignmentRecord>> DefineIndexes(
        IndexKeysDefinitionBuilder<OrsIdAlignmentRecord> builder
    ) => [];
}
