using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.TestSupport;

/// <summary>
/// <see cref="WebApplicationFactory{Program}"/> for tests that build the full
/// host but never exercise Mongo behaviour (health endpoints, auth-gate
/// integration, config binding). Wires the app onto the assembly fixture's
/// ephemeral mongod so <c>MongoIndexInitializerService</c> — and any request
/// that resolves a Mongo-backed persistence — talks to a real server instead of
/// eating a ~30s server-selection timeout against the unreachable default
/// connection string.
/// </summary>
/// <remarks>
/// Every app creates the full schema (every collection and index) in its database, and all of them share one mongod,
/// so disposing the factory drops its database once the host has stopped. A database is dropped only when the last
/// factory using it (its owner and any opened over it with sharedDatabaseName) is disposed. A factory derived with
/// <c>WithWebHostBuilder</c> does not dispose this one, so a test that keeps only the derived factory leaves the
/// database behind: pass configureWebHost instead.
/// </remarks>
public sealed class EphemeralMongoTestFactory : WebApplicationFactory<Program>
{
    // Live factories per database this suite created, so a shared database outlives whichever user is disposed first.
    private static readonly Dictionary<string, int> s_users = new(StringComparer.Ordinal);

    private readonly MongoIntegrationFixture _fixture;
    private readonly string _databaseName;
    private readonly string? _environment;
    private readonly IReadOnlyDictionary<string, string?> _settings;
    private readonly Action<IWebHostBuilder>? _configureWebHost;
    private readonly bool _tracked;
    private int _released;

    // sharedDatabaseName: run this app over another factory's database, so two configurations (for example a feature
    // flag off and on) can serve the same data. Null gives the factory a database of its own, as before.
    // configureWebHost: further host configuration (extra services, say), applied last like WithWebHostBuilder's, but
    // the result is still this factory, so disposing it drops the database.
    public EphemeralMongoTestFactory(
        MongoIntegrationFixture fixture,
        string databaseNamePrefix,
        string? environment = null,
        IReadOnlyDictionary<string, string?>? settings = null,
        string? sharedDatabaseName = null,
        Action<IWebHostBuilder>? configureWebHost = null
    )
    {
        _fixture = fixture;
        _databaseName =
            sharedDatabaseName ?? MongoIntegrationFixture.NewDatabaseName(databaseNamePrefix);
        _environment = environment;
        _settings = settings ?? new Dictionary<string, string?>();
        _configureWebHost = configureWebHost;
        _tracked = Acquire(_databaseName, owner: sharedDatabaseName is null);
    }

    /// <summary>The database this app runs over; pass it as sharedDatabaseName to serve the same data.</summary>
    public string DatabaseName => _databaseName;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        if (_environment is not null)
        {
            builder.UseEnvironment(_environment);
        }

        builder.ConfigureAppConfiguration(
            (_, config) => config.AddInMemoryCollection(_settings));

        // Also as host settings: Program reads some flags (DomainModel:ExpandEnabled) while it registers
        // services, before the app configuration above is applied.
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureServices(services =>
            services.UseEphemeralMongoPersistence(_fixture, _databaseName));

        _configureWebHost?.Invoke(builder);
    }

    // The base stops the host (and any factory derived from this one) first, so nothing is still writing to the
    // database when it goes.
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (Release())
        {
            await DropAsync();
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Release())
        {
            using var client = new MongoClient(_fixture.ConnectionString);
            client.DropDatabase(_databaseName);
        }
    }

    // A sharedDatabaseName this suite did not create is not tracked, so it is never dropped from here.
    private static bool Acquire(string databaseName, bool owner)
    {
        lock (s_users)
        {
            if (owner)
            {
                s_users[databaseName] = 1;
                return true;
            }

            if (!s_users.TryGetValue(databaseName, out var users))
            {
                return false;
            }

            s_users[databaseName] = users + 1;
            return true;
        }
    }

    // True when this was the last live factory over the database, so it should be dropped. Runs once per factory.
    private bool Release()
    {
        if (!_tracked || Interlocked.Exchange(ref _released, 1) == 1)
        {
            return false;
        }

        lock (s_users)
        {
            var users = s_users[_databaseName] - 1;
            if (users > 0)
            {
                s_users[_databaseName] = users;
                return false;
            }

            s_users.Remove(_databaseName);
            return true;
        }
    }

    private async Task DropAsync()
    {
        using var client = new MongoClient(_fixture.ConnectionString);
        await client.DropDatabaseAsync(_databaseName);
    }
}
