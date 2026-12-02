using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace EprRegisterEnrolBackend.Test.TestSupport;

/// <summary>
/// Every host-based test gets a database with the full schema on the one shared mongod; left behind, they pile up
/// until mongod runs out of resources and drops its connections (CI's Docker build sandbox). The factory drops its
/// database when disposed, but never one another live factory is still using.
/// </summary>
public sealed class EphemeralMongoTestFactoryTests(MongoIntegrationFixture fixture) : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly MongoClient _client = new(fixture.ConnectionString);

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task DisposeAsync_DropsTheDatabaseItOwns()
    {
        var factory = await StartedAsync();

        await factory.DisposeAsync();

        (await ExistsAsync(factory.DatabaseName)).Should().BeFalse();
    }

    [Fact]
    public async Task Dispose_DropsTheDatabaseItOwns()
    {
        var factory = await StartedAsync();

        factory.Dispose();

        (await ExistsAsync(factory.DatabaseName)).Should().BeFalse();
    }

    [Fact]
    public async Task DisposingASharingFactory_LeavesTheDatabaseToItsOwner()
    {
        await using var owner = await StartedAsync();
        var sharing = await StartedAsync(owner.DatabaseName);

        await sharing.DisposeAsync();

        (await ExistsAsync(owner.DatabaseName)).Should().BeTrue();
    }

    [Fact]
    public async Task DisposingTheOwnerFirst_LeavesTheDatabaseUntilTheLastSharingFactoryGoes()
    {
        var owner = await StartedAsync();
        var sharing = await StartedAsync(owner.DatabaseName);

        await owner.DisposeAsync();
        (await ExistsAsync(owner.DatabaseName)).Should().BeTrue();

        await sharing.DisposeAsync();
        (await ExistsAsync(owner.DatabaseName)).Should().BeFalse();
    }

    [Fact]
    public async Task DisposingTwice_DoesNotReleaseTheDatabaseTwice()
    {
        var owner = await StartedAsync();
        var sharing = await StartedAsync(owner.DatabaseName);
        var other = await StartedAsync(owner.DatabaseName);

        await sharing.DisposeAsync();
        sharing.Dispose();
        await sharing.DisposeAsync();

        (await ExistsAsync(owner.DatabaseName)).Should().BeTrue();

        await other.DisposeAsync();
        await owner.DisposeAsync();
        (await ExistsAsync(owner.DatabaseName)).Should().BeFalse();
    }

    [Fact]
    public async Task ASharedDatabaseTheSuiteDidNotCreate_IsNeverDropped()
    {
        var databaseName = MongoIntegrationFixture.NewDatabaseName("factory_foreign");
        await Probe(databaseName).InsertOneAsync(new BsonDocument("probe", 1), cancellationToken: Ct);
        try
        {
            var sharing = await StartedAsync(databaseName);

            await sharing.DisposeAsync();

            (await ExistsAsync(databaseName)).Should().BeTrue();
        }
        finally
        {
            await _client.DropDatabaseAsync(databaseName, Ct);
        }
    }

    // A built host over the database, with a document in it so the database exists whatever the host has done yet.
    private async Task<EphemeralMongoTestFactory> StartedAsync(string? sharedDatabaseName = null)
    {
        var factory = new EphemeralMongoTestFactory(
            fixture,
            "factory_drop",
            sharedDatabaseName: sharedDatabaseName
        );
        _ = factory.Services;
        await Probe(factory.DatabaseName)
            .InsertOneAsync(new BsonDocument("probe", 1), cancellationToken: Ct);
        return factory;
    }

    private IMongoCollection<BsonDocument> Probe(string databaseName) =>
        _client.GetDatabase(databaseName).GetCollection<BsonDocument>("factory_probe");

    private async Task<bool> ExistsAsync(string databaseName)
    {
        var names = await (await _client.ListDatabaseNamesAsync(Ct)).ToListAsync(Ct);
        return names.Contains(databaseName);
    }
}
