using EphemeralMongo;
using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.TestSupport;

/// <summary>
/// Assembly fixture that boots a single ephemeral <c>mongod</c> instance for
/// the whole test assembly. Tests take a fresh per-test database name from
/// <see cref="NewDatabaseName"/> so collections / indexes from one test do not
/// leak into another, while the (slow) mongod boot is paid once.
///
/// The backend's existing MongoService tests substitute
/// <see cref="IMongoCollection{T}"/> wholesale; this fixture exists so the
/// index-reconciliation path (which only exercises meaningfully against a real
/// server) can be tested the way production actually runs it.
/// </summary>
public sealed class MongoIntegrationFixture : IAsyncLifetime
{
    private IMongoRunner? _runner;

    static MongoIntegrationFixture()
    {
        // Match production startup ordering — the same convention registration
        // Program.cs triggers before any IMongoClient is constructed.
        // Idempotent, so safe even if the fixture is instantiated more than once.
        MongoDbClientFactory.EnsureConventionRegistered();
    }

    public string ConnectionString =>
        _runner?.ConnectionString
        ?? throw new InvalidOperationException("Mongo runner has not started yet.");

    public async ValueTask InitializeAsync()
    {
        _runner = await MongoRunner.RunAsync(new MongoRunnerOptions
        {
            // Single-node replica set is the closest match to the CDP
            // production topology and unlocks transactions / change streams
            // should a future test need them.
            UseSingleNodeReplicaSet = true,
            // WiredTiger's cache defaults to 50% of (RAM - 1 GB): about 7.5 GB
            // on a 16 GB CI runner, which the test hosts and the Docker build
            // share. The suite's mongod has been dying mid-run in CI, most
            // likely OOM-killed, so the cache is capped.
            //
            // mongod keeps a dropped table's files for
            // minSnapshotHistoryWindowInSeconds (default 300), so the databases
            // tests drop on Dispose pile up as .wt files. 0 frees them at once.
            AdditionalArguments =
            [
                "--wiredTigerCacheSizeGB",
                "1",
                "--setParameter",
                "minSnapshotHistoryWindowInSeconds=0",
            ],
        });
    }

    public ValueTask DisposeAsync()
    {
        _runner?.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// A unique database name so each test gets a clean slate without paying
    /// for a fresh mongod.
    /// </summary>
    public static string NewDatabaseName(string prefix = "test") =>
        $"{prefix}_{Guid.NewGuid():N}";
}

/// <summary>
/// Minimal <see cref="IMongoDbClientFactory"/> pointing at the fixture's
/// ephemeral <c>mongod</c>, so tests can drive the production persistence
/// constructors without standing up the full DI / Options pipeline.
/// </summary>
public sealed class TestMongoDbClientFactory : IMongoDbClientFactory
{
    private readonly MongoClient _client;
    private readonly IMongoDatabase _database;

    public TestMongoDbClientFactory(string connectionString, string databaseName)
        : this(MongoClientSettings.FromConnectionString(connectionString), databaseName) { }

    private TestMongoDbClientFactory(MongoClientSettings settings, string databaseName)
    {
        _client = new MongoClient(settings);
        _database = _client.GetDatabase(databaseName);
    }

    /// <summary>
    /// A factory whose client records every command it sends to <paramref name="commands"/>, so a test can see what a
    /// query asked the server for (a time limit, say) without needing the server to act on it.
    /// </summary>
    public static TestMongoDbClientFactory WatchingCommands(
        string connectionString,
        string databaseName,
        List<MongoDB.Bson.BsonDocument> commands
    )
    {
        var settings = MongoClientSettings.FromConnectionString(connectionString);
        settings.ClusterConfigurator = cluster =>
            cluster.Subscribe<MongoDB.Driver.Core.Events.CommandStartedEvent>(e =>
            {
                lock (commands)
                {
                    commands.Add(e.Command.DeepClone().AsBsonDocument);
                }
            });
        return new TestMongoDbClientFactory(settings, databaseName);
    }

    /// <summary>
    /// A factory whose client sends reads to secondaries where there are any, as a CDP connection string may ask
    /// for. The driver refuses a read inside a transaction unless the transaction reads from the primary, so this
    /// is what shows a transaction has pinned it.
    /// </summary>
    public static TestMongoDbClientFactory ReadingFromSecondaries(
        string connectionString,
        string databaseName
    ) =>
        new(
            new MongoUrlBuilder(connectionString)
            {
                ReadPreference = ReadPreference.SecondaryPreferred,
            }.ToString(),
            databaseName
        );

    public IMongoClient GetClient() => _client;

    public IMongoCollection<T> GetCollection<T>(string collection) =>
        _database.GetCollection<T>(collection);
}
