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
public sealed class EphemeralMongoTestFactory : WebApplicationFactory<Program>
{
    private readonly MongoIntegrationFixture _fixture;
    private readonly string _databaseName;
    private readonly string? _environment;
    private readonly IReadOnlyDictionary<string, string?> _settings;
    private readonly bool _ownsDatabase;
    private bool _databaseDropped;

    // sharedDatabaseName: run this app over another factory's database, so two configurations (for example a feature
    // flag off and on) can serve the same data. Null gives the factory a database of its own, as before.
    public EphemeralMongoTestFactory(
        MongoIntegrationFixture fixture,
        string databaseNamePrefix,
        string? environment = null,
        IReadOnlyDictionary<string, string?>? settings = null,
        string? sharedDatabaseName = null
    )
    {
        _fixture = fixture;
        _databaseName =
            sharedDatabaseName ?? MongoIntegrationFixture.NewDatabaseName(databaseNamePrefix);
        _environment = environment;
        _settings = settings ?? new Dictionary<string, string?>();
        _ownsDatabase = sharedDatabaseName is null;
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
    }

    // Drop this factory's own database once the host has stopped, so it doesn't stay on the shared mongod for the rest
    // of the run. A database borrowed through sharedDatabaseName is left for the factory that made it. Dispose() also
    // comes through here.
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (_ownsDatabase && !_databaseDropped)
        {
            _databaseDropped = true;
            await new MongoClient(_fixture.ConnectionString).DropDatabaseAsync(_databaseName);
        }
    }
}
