using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Payments;

public interface IPaymentPersistence
{
    /// <summary>False when the one-payment-per-application or one-attempt-at-a-time rule refuses it.</summary>
    Task<bool> InsertAsync(PaymentRecord payment, CancellationToken ct = default);

    Task<PaymentRecord?> GetByReturnTokenHashAsync(string tokenHash, CancellationToken ct = default);

    Task<PaymentRecord?> GetAsync(string paymentId, CancellationToken ct = default);

    /// <summary>Every payment that includes any of the change request items, newest first.</summary>
    Task<List<PaymentRecord>> ListForItemsAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken ct = default);

    /// <summary>Replaces the payment if its version hasn't moved since the read; false otherwise.</summary>
    Task<bool> UpdateAsync(PaymentRecord payment, CancellationToken ct = default);

    /// <summary>
    /// RA-720 (F29): card payments the operator may never come back to finish: open attempts last changed before
    /// <paramref name="openBefore"/>, and paid ones with a work item Case Management hasn't been told about yet.
    /// Oldest change first, at most <paramref name="limit"/>.
    /// </summary>
    Task<List<PaymentRecord>> ListNeedingFollowUpAsync(DateTime openBefore, int limit, CancellationToken ct = default);

    /// <summary>
    /// RA-720 (F29): moves a payment the follow-up couldn't ask GOV.UK Pay about to the back of
    /// <see cref="ListNeedingFollowUpAsync"/> by setting its <c>UpdatedAt</c> to now, leaving everything else (the
    /// version too) as it is, so it is tried again later without holding up the others. Does nothing if the payment
    /// has changed since <paramref name="version"/> was read, as that change moved it already.
    /// </summary>
    Task DeferFollowUpAsync(string paymentId, long version, CancellationToken ct = default);

    /// <summary>RA-600: the admin search: a page of payments matching <paramref name="filter"/>, newest first.</summary>
    Task<(List<PaymentRecord> Items, long Total)> PageAsync(
        FilterDefinition<PaymentRecord> filter,
        long skip,
        int limit,
        TimeSpan? maxTime,
        CancellationToken ct = default
    );

    /// <summary>RA-600: one payment as stored, for the admin detail view.</summary>
    Task<BsonDocument?> GetStoredAsync(string paymentId, TimeSpan? maxTime, CancellationToken ct = default);
}

/// <summary>
/// RA-600: the <c>payments</c> collection. The collection is created if it does not exist, then its indexes are
/// made, when this is first built; <see cref="AccreditationApplication.Startup.MongoIndexInitializerService"/> builds it
/// at startup, so a deploy creates the collection before any payment is taken.
/// </summary>
public class PaymentPersistence : MongoService<PaymentRecord>, IPaymentPersistence
{
    public const string CollectionName = "payments";
    internal const string OnePaidPaymentPerItemIndex = "one_paid_payment_per_item";
    internal const string OneOpenAttemptPerItemIndex = "one_open_attempt_per_item";
    internal const string FollowUpIndex = "card_payments_oldest_change_first";

    private readonly TimeProvider _clock;

    public PaymentPersistence(
        IMongoDbClientFactory connectionFactory,
        ILoggerFactory loggerFactory,
        TimeProvider? clock = null
    )
        : base(connectionFactory, EnsureCollection(connectionFactory, loggerFactory), loggerFactory) =>
        _clock = clock ?? TimeProvider.System;

    private static FilterDefinitionBuilder<PaymentRecord> Filter => Builders<PaymentRecord>.Filter;

    // Runs before the base constructor makes the indexes: checks the collection exists and creates it if not.
    private static string EnsureCollection(IMongoDbClientFactory factory, ILoggerFactory loggerFactory)
    {
        var database = factory.GetCollection<BsonDocument>(CollectionName).Database;
        using var cursor = database.ListCollectionNames(
            new ListCollectionNamesOptions { Filter = new BsonDocument("name", CollectionName) }
        );
        if (cursor.Any())
            return CollectionName;

        try
        {
            database.CreateCollection(CollectionName);
            loggerFactory
                .CreateLogger<PaymentPersistence>()
                .LogInformation("Created the {Collection} collection", CollectionName);
        }
        catch (MongoCommandException ex) when (ex.CodeName == "NamespaceExists")
        {
            // Another instance created it first.
        }
        return CollectionName;
    }

    public async Task<bool> InsertAsync(PaymentRecord payment, CancellationToken ct = default)
    {
        try
        {
            await Collection.InsertOneAsync(payment, cancellationToken: ct);
            return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    public async Task<PaymentRecord?> GetByReturnTokenHashAsync(string tokenHash, CancellationToken ct = default) =>
        await Collection.Find(Filter.Eq(p => p.GovUkPay!.ReturnTokenHash, tokenHash)).FirstOrDefaultAsync(ct);

    public async Task<PaymentRecord?> GetAsync(string paymentId, CancellationToken ct = default) =>
        await Collection.Find(Filter.Eq(p => p.PaymentId, paymentId)).FirstOrDefaultAsync(ct);

    public Task<List<PaymentRecord>> ListForItemsAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken ct = default) =>
        Collection
            .Find(Filter.ElemMatch(p => p.Applications, a => itemIds.Contains(a.Legacy.ItemId)))
            .SortByDescending(p => p.CreatedAt)
            .ToListAsync(ct);

    public Task<List<PaymentRecord>> ListNeedingFollowUpAsync(
        DateTime openBefore,
        int limit,
        CancellationToken ct = default
    )
    {
        var card = Filter.Eq(p => p.Method, PaymentMethod.GovUkPay);
        var open = Filter.Eq(p => p.Finished, false) & Filter.Lt(p => p.UpdatedAt, openBefore);
        var notTold = Filter.Eq(p => p.Paid, true)
            & Filter.ElemMatch(
                p => p.Applications,
                a => a.WorkItemId != null && a.CaseManagementNotifiedAt == null && a.CaseManagementRejectedAt == null
            );
        return Collection.Find(card & (open | notTold)).SortBy(p => p.UpdatedAt).Limit(limit).ToListAsync(ct);
    }

    public Task DeferFollowUpAsync(string paymentId, long version, CancellationToken ct = default) =>
        Collection.UpdateOneAsync(
            Filter.Eq(p => p.PaymentId, paymentId) & Filter.Eq(p => p.Version, version),
            Builders<PaymentRecord>.Update.Set(p => p.UpdatedAt, _clock.GetUtcNow().UtcDateTime),
            cancellationToken: ct
        );

    public async Task<bool> UpdateAsync(PaymentRecord payment, CancellationToken ct = default)
    {
        var readVersion = payment.Version;
        payment.Version = readVersion + 1;
        payment.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        try
        {
            var result = await Collection.ReplaceOneAsync(
                Filter.Eq(p => p.PaymentId, payment.PaymentId) & Filter.Eq(p => p.Version, readVersion),
                payment,
                cancellationToken: ct
            );
            if (result.MatchedCount == 1)
                return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // Another payment for one of these applications succeeded first.
        }
        payment.Version = readVersion;
        return false;
    }

    public async Task<(List<PaymentRecord> Items, long Total)> PageAsync(
        FilterDefinition<PaymentRecord> filter,
        long skip,
        int limit,
        TimeSpan? maxTime,
        CancellationToken ct = default
    )
    {
        var total = await Collection.CountDocumentsAsync(filter, new CountOptions { MaxTime = maxTime }, ct);
        var items = await Collection
            .Find(filter, new FindOptions { MaxTime = maxTime })
            .SortByDescending(p => p.CreatedAt)
            .ThenByDescending(p => p.Id)
            .Skip((int)skip)
            .Limit(limit)
            .ToListAsync(ct);
        return (items, total);
    }

    public async Task<BsonDocument?> GetStoredAsync(string paymentId, TimeSpan? maxTime, CancellationToken ct = default) =>
        await Collection
            .Database.GetCollection<BsonDocument>(CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("paymentId", paymentId), new FindOptions { MaxTime = maxTime })
            .FirstOrDefaultAsync(ct);

    protected override List<CreateIndexModel<PaymentRecord>> DefineIndexes(
        IndexKeysDefinitionBuilder<PaymentRecord> builder
    ) =>
        [
            new(builder.Ascending(p => p.PaymentId), new CreateIndexOptions { Name = "by_payment_id", Unique = true }),
            // RA-600: the admin listing, newest first.
            new(
                builder.Descending(p => p.CreatedAt).Descending(p => p.Id),
                new CreateIndexOptions { Name = "by_newest_first" }
            ),
            new(
                builder.Ascending("govUkPay.paymentId"),
                new CreateIndexOptions<PaymentRecord>
                {
                    Name = "by_gov_uk_pay_payment_id",
                    Unique = true,
                    PartialFilterExpression = Filter.Type("govUkPay.paymentId", BsonType.String),
                }
            ),
            new(
                builder.Ascending("govUkPay.returnTokenHash"),
                new CreateIndexOptions<PaymentRecord>
                {
                    Name = "by_return_token_hash",
                    Unique = true,
                    PartialFilterExpression = Filter.Type("govUkPay.returnTokenHash", BsonType.String),
                }
            ),
            new(
                builder.Ascending(p => p.SubmissionReference).Descending(p => p.CreatedAt),
                new CreateIndexOptions { Name = "by_submission_newest_first" }
            ),
            new(builder.Ascending("applications.workItemId"), new CreateIndexOptions { Name = "by_work_item" }),
            // A request's payments, read on every status check: the two partial indexes below can't serve it.
            new(
                builder.Ascending("applications.legacy.itemId").Descending(p => p.CreatedAt),
                new CreateIndexOptions { Name = "by_item_newest_first" }
            ),
            new(builder.Ascending("applications.model.entityId"), new CreateIndexOptions { Name = "by_model_application" }),
            // RA-720 (F29): the follow-up's read (ListNeedingFollowUpAsync), which every instance runs every few
            // minutes. It walks card payments oldest change first and stops at the batch size, rather than scanning
            // the collection and sorting.
            new(
                builder.Ascending(p => p.UpdatedAt),
                new CreateIndexOptions<PaymentRecord>
                {
                    Name = FollowUpIndex,
                    PartialFilterExpression = Filter.Eq(p => p.Method, PaymentMethod.GovUkPay),
                }
            ),
            // RA-721 AC04 / RA-777 AC04: no application is paid twice, by any mix of GOV.UK Pay and offline. A unique
            // index on an array field is enforced across documents.
            new(
                builder.Ascending("applications.legacy.itemId"),
                new CreateIndexOptions<PaymentRecord>
                {
                    Name = OnePaidPaymentPerItemIndex,
                    Unique = true,
                    PartialFilterExpression = Filter.Eq(p => p.Paid, true),
                }
            ),
            // RA-777 AC05: no second attempt while one is still running for any of its applications. Keyed with
            // `finished` too, so its key pattern differs from the index above.
            new(
                builder.Ascending("applications.legacy.itemId").Ascending(p => p.Finished),
                new CreateIndexOptions<PaymentRecord>
                {
                    Name = OneOpenAttemptPerItemIndex,
                    Unique = true,
                    PartialFilterExpression = Filter.Eq(p => p.Finished, false),
                }
            ),
        ];
}
