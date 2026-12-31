using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.Test.TestSupport;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.DomainModel;

/// <summary>
/// RA-941: a caller that gives up mid-transaction gets <see cref="OperationCanceledException"/>, nothing is committed,
/// and the transaction is aborted on the server at once. The driver aborts with the token it was given, so a cancelled
/// token used to leave the transaction (and its locks) open until mongod's transactionLifetimeLimitSeconds (60 s).
/// </summary>
public sealed class InsertRaceRetryTests(MongoIntegrationFixture fixture) : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _databaseName = MongoIntegrationFixture.NewDatabaseName("insert_race_retry");
    private TestMongoDbClientFactory? _factory;

    private TestMongoDbClientFactory Factory => _factory!;

    private IMongoCollection<BsonDocument> Items => Factory.GetCollection<BsonDocument>("items");

    public ValueTask InitializeAsync()
    {
        _factory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await Factory.GetClient().DropDatabaseAsync(_databaseName);

    [Fact]
    public async Task CancelledBetweenWrites_ThrowsCommitsNothingAndLeavesNoTransactionOpen()
    {
        using var cancel = new CancellationTokenSource();
        BsonValue? sessionId = null;

        var run = () =>
            InsertRaceRetry.RunInTransactionAsync(
                Factory,
                async (session, token) =>
                {
                    sessionId = session.ServerSession.Id["id"];
                    await Items.InsertOneAsync(session, new BsonDocument("_id", 1), cancellationToken: token);
                    await cancel.CancelAsync();
                    await Items.InsertOneAsync(session, new BsonDocument("_id", 2), cancellationToken: token);
                    return true;
                },
                _ => { },
                cancel.Token
            );

        await Assert.ThrowsAnyAsync<OperationCanceledException>(run);
        Assert.Equal(0, await Items.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: Ct));
        await AssertNoOpenTransactionAsync(sessionId!);
    }

    [Fact]
    public async Task CancelledAfterTheWork_ThrowsCommitsNothingAndLeavesNoTransactionOpen()
    {
        using var cancel = new CancellationTokenSource();
        BsonValue? sessionId = null;

        var run = () =>
            InsertRaceRetry.RunInTransactionAsync(
                Factory,
                async (session, token) =>
                {
                    sessionId = session.ServerSession.Id["id"];
                    await Items.InsertOneAsync(session, new BsonDocument("_id", 1), cancellationToken: token);
                    await cancel.CancelAsync();
                    return true;
                },
                _ => { },
                cancel.Token
            );

        await Assert.ThrowsAnyAsync<OperationCanceledException>(run);
        Assert.Equal(0, await Items.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: Ct));
        await AssertNoOpenTransactionAsync(sessionId!);
    }

    [Fact]
    public async Task NotCancelled_CommitsAndGivesTheWorkTheCallersToken()
    {
        using var cancel = new CancellationTokenSource();
        var workToken = CancellationToken.None;

        var result = await InsertRaceRetry.RunInTransactionAsync(
            Factory,
            async (session, token) =>
            {
                workToken = token;
                await Items.InsertOneAsync(session, new BsonDocument("_id", 1), cancellationToken: token);
                return "done";
            },
            _ => { },
            cancel.Token
        );

        Assert.Equal("done", result);
        Assert.Equal(cancel.Token, workToken);
        Assert.Equal(1, await Items.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: Ct));
    }

    // RA-941 is about a transaction left open for mongod's 60 s transactionLifetimeLimitSeconds. The abort is awaited, but
    // on a loaded machine $currentOp has been seen to list the session for a moment afterwards, which made a single look
    // flaky. Look again for up to a few seconds: still far short of 60 s, so a transaction the abort missed still fails.
    private static readonly TimeSpan s_abortSettles = TimeSpan.FromSeconds(5);

    private async Task AssertNoOpenTransactionAsync(BsonValue sessionId)
    {
        var deadline = DateTime.UtcNow + s_abortSettles;
        var open = await OpenTransactionsAsync(sessionId);
        while (open.Count > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
            open = await OpenTransactionsAsync(sessionId);
        }

        Assert.Empty(open);
    }

    // The server's view of the session: an open transaction shows in $currentOp, idle or not, until it ends.
    private async Task<List<BsonDocument>> OpenTransactionsAsync(BsonValue sessionId)
    {
        var admin = Factory.GetClient().GetDatabase("admin");
        var pipeline = new BsonDocument[]
        {
            new("$currentOp", new BsonDocument { { "allUsers", true }, { "idleSessions", true } }),
            new(
                "$match",
                new BsonDocument { { "lsid.id", sessionId }, { "transaction", new BsonDocument("$exists", true) } }
            ),
            // Only what is asked about: a whole entry can repeat a field name, which the driver cannot read.
            new("$project", new BsonDocument { { "lsid.id", 1 }, { "transaction.parameters.txnNumber", 1 } }),
        };
        using var cursor = await admin.AggregateAsync<BsonDocument>(pipeline, cancellationToken: Ct);
        return await cursor.ToListAsync(Ct);
    }
}
