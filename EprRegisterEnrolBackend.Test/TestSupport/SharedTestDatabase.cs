namespace EprRegisterEnrolBackend.Test.TestSupport;

/// <summary>
/// One database for a whole test class that drives the persistence classes straight against Mongo, emptied before
/// each test with <see cref="ResetAsync"/>. A database per test made every test create its collections and indexes
/// again (the persistence constructors build them synchronously) and drop them after; emptying keeps both, so a test
/// costs milliseconds of setup where it cost seconds. A class's tests run one at a time, so emptying is safe.
/// </summary>
public sealed class SharedTestDatabase : IAsyncLifetime
{
    private DatabaseSnapshot? _empty;

    public SharedTestDatabase(MongoIntegrationFixture mongo)
    {
        ConnectionString = mongo.ConnectionString;
        Factory = new TestMongoDbClientFactory(ConnectionString, Name);
    }

    public string Name { get; } = MongoIntegrationFixture.NewDatabaseName("shared");

    public string ConnectionString { get; }

    public TestMongoDbClientFactory Factory { get; }

    public async ValueTask InitializeAsync() =>
        _empty = await DatabaseSnapshot.CaptureAsync(Factory.GetClient().GetDatabase(Name));

    /// <summary>Empties every collection, keeping it and its indexes.</summary>
    public Task ResetAsync() => _empty!.RestoreAsync();

    public async ValueTask DisposeAsync() => await Factory.GetClient().DropDatabaseAsync(Name);
}
