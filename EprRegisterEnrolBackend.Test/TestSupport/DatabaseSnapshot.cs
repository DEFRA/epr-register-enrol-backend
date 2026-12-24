using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.Utils.Mongo;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.TestSupport;

/// <summary>
/// The documents an app's database holds once its startup work has run, so a test class that shares one host (and so
/// one database) across its tests can give every test the database as a fresh host would: <see cref="RestoreAsync"/>
/// empties every collection and puts the captured documents back. Collections and indexes are kept, so the restore
/// costs a few milliseconds where a host per test costs seconds.
/// </summary>
public sealed class DatabaseSnapshot
{
    // How long to wait for the startup counter seed (it never finishes if Mongo fails).
    private static readonly TimeSpan s_startupTimeout = TimeSpan.FromSeconds(30);

    private readonly IMongoDatabase _database;
    private readonly Dictionary<string, List<BsonDocument>> _documents;

    private DatabaseSnapshot(IMongoDatabase database, Dictionary<string, List<BsonDocument>> documents)
    {
        _database = database;
        _documents = documents;
    }

    /// <summary>
    /// Captures the database of <paramref name="factory"/>'s app (started if it isn't yet) once its startup counter
    /// seed, the startup work that writes documents, has finished; throws <see cref="TimeoutException"/> if it
    /// hasn't within 30 s.
    /// </summary>
    public static async Task<DatabaseSnapshot> CaptureAsync(
        WebApplicationFactory<Program> factory,
        string databaseName
    )
    {
        var status = factory.Services.GetRequiredService<IRegulatoryNumberBackfillStatus>();
        var deadline = DateTime.UtcNow + s_startupTimeout;
        while (!status.IsComplete)
        {
            if (DateTime.UtcNow >= deadline)
            {
                // Capturing now would let the seed's writes land mid-test or be wiped by a restore.
                throw new TimeoutException(
                    $"The app's startup counter seed had not finished after {s_startupTimeout.TotalSeconds} s, so its "
                        + "database can't be captured."
                );
            }

            await Task.Delay(10);
        }

        return await CaptureAsync(
            factory.Services.GetRequiredService<IMongoDbClientFactory>().GetClient().GetDatabase(databaseName)
        );
    }

    /// <summary>Captures the documents <paramref name="database"/> holds now.</summary>
    public static async Task<DatabaseSnapshot> CaptureAsync(IMongoDatabase database)
    {
        var documents = new Dictionary<string, List<BsonDocument>>(StringComparer.Ordinal);
        foreach (var name in await CollectionNamesAsync(database))
        {
            documents[name] = await database
                .GetCollection<BsonDocument>(name)
                .Find(FilterDefinition<BsonDocument>.Empty)
                .ToListAsync();
        }

        return new DatabaseSnapshot(database, documents);
    }

    /// <summary>Puts the database back to the captured documents, including collections created since.</summary>
    public async Task RestoreAsync()
    {
        foreach (var name in await CollectionNamesAsync(_database))
        {
            var collection = _database.GetCollection<BsonDocument>(name);
            await collection.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
            if (_documents.TryGetValue(name, out var documents) && documents.Count > 0)
            {
                await collection.InsertManyAsync(documents.Select(d => d.DeepClone().AsBsonDocument));
            }
        }
    }

    private static async Task<List<string>> CollectionNamesAsync(IMongoDatabase database)
    {
        var names = await database.ListCollectionNamesAsync(
            new ListCollectionNamesOptions { Filter = new BsonDocument("type", "collection") }
        );
        return (await names.ToListAsync()).Where(n => !n.StartsWith("system.", StringComparison.Ordinal)).ToList();
    }
}
