using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DevSeed;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EprRegisterEnrolBackend.Test.DevSeed;

// RA-765: the manage page and the apply page find a registration by its number, and starting an application refreshes
// that registration from ReEx. Driven through the real host, dev seed, stub ReEx and dual-write, so a refresh that
// changes what the dev seed wrote fails here rather than as a 404 on those pages.
//
// One host and one dev seed for the whole class (see Fixture): each row applies for a different registration, so the
// rows share the seeded data without touching each other's, and run one at a time as one class's tests do.
[Collection(nameof(RunsAlone))]
public sealed class DevExporterApplyJourneyTests(DevExporterApplyJourneyTests.Fixture fixture)
    : IClassFixture<DevExporterApplyJourneyTests.Fixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Every registration the dev seed accredits, with the year, as an offset from the clock's, to apply for.
    public static TheoryData<int, bool, int> Registrations()
    {
        var registrations = new TheoryData<int, bool, int>();
        foreach (var org in DevExporterOrg.All)
        {
            if (org.Applications.Count > 0)
                registrations.Add(org.OrgId, false, SeedableYearOffset(org));
            if (org.Reprocessor is not null)
                registrations.Add(org.OrgId, true, 1);
        }
        return registrations;
    }

    // The first year from this one with no live application, as a live one is returned rather than seeded. It is the
    // year the banner offers, except that 50027 has applied for both, so is offered none.
    private static int SeedableYearOffset(DevExporterOrg org) =>
        Enumerable
            .Range(0, 3)
            .First(offset =>
                org.Applications.All(a =>
                    a.YearOffset != offset || a.Status is ApplicationStatus.Rejected or ApplicationStatus.Withdrawn
                )
            );

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task StartingAnApplication_KeepsTheRegistrationFoundByItsNumber(
        int orgId,
        bool reprocessor,
        int yearOffset
    )
    {
        var org = DevExporterOrg.Find(orgId)!;
        var thisYear = DateTime.UtcNow.Year;
        var number = reprocessor
            ? org.Reprocessor!.RegistrationNumberFor(thisYear)
            : org.RegistrationNumberFor(thisYear);
        var registrationId = reprocessor ? org.Reprocessor!.RegistrationId : org.RegistrationId;
        var material = reprocessor ? org.Reprocessor!.Material : DevExporterOrg.Material;
        var process = reprocessor ? org.Reprocessor!.GlassRecyclingProcess : null;
        var client = fixture.Client;

        var before = await StatusByNumber(client, orgId, number);
        using var seeded = await client.PostAsJsonAsync(
            $"/api/v1/accreditation-applications/{orgId}/{registrationId}/{material}/seed",
            new { year = thisYear + yearOffset },
            Ct
        );
        var after = await StatusByNumber(client, orgId, number);

        seeded.StatusCode.Should().Be(HttpStatusCode.Created, await seeded.Content.ReadAsStringAsync(Ct));
        before.GetProperty("registrationId").GetString().Should().Be(registrationId.ToString());
        GlassProcess(before).Should().Be(process is null ? null : "glass_re_melt");
        after.GetRawText().Should().Be(before.GetRawText());
        // Without a refresh the number could not have changed, and this would prove nothing.
        var registration = await fixture
            .Services.GetRequiredService<RegistrationVersionStore>()
            .FindCurrentByReExRegistrationIdAsync(registrationId.ToString(), Ct);
        registration!.Version.Should().BeGreaterThan(1);
    }

    // The host, its database and its dev seed, started once for the class. The seed writes every dedicated exporter
    // one after another, about a second's work on an idle mongod but 40 to 90 seconds while the rest of the suite
    // shares it. A host and seed per row ran it 29 times over, adding to that load, and its 30 second wait ran out on
    // the early rows of a full run. Even once per class, the seed passed five minutes in a full run on a busy machine
    // (RA-939), so the class runs alone (RunsAlone) and seeds against a quiet mongod.
    public sealed class Fixture(MongoIntegrationFixture mongo) : IAsyncLifetime
    {
        // Far longer than the seed takes on a quiet mongod, so only a seed that is stuck fails here.
        private static readonly TimeSpan SeedTimeout = TimeSpan.FromMinutes(5);

        private EphemeralMongoTestFactory? _factory;

        public HttpClient Client { get; private set; } = null!;

        public IServiceProvider Services => _factory!.Services;

        public async ValueTask InitializeAsync()
        {
            _factory = new EphemeralMongoTestFactory(
                mongo,
                "dev_exporter_apply",
                Environments.Development,
                new Dictionary<string, string?>
                {
                    [DevExporterAccreditationSeedService.ConfigKey] = "true",
                    [FeatureFlags.InYearChangesEnabledKey] = "true",
                    ["DomainModel:ExpandEnabled"] = "true",
                    ["DomainModel:DualWriteSeed"] = "true",
                }
            );
            Client = _factory.CreateClient();
            // The host starts without waiting for its dev seed.
            await _factory
                .Services.GetServices<IHostedService>()
                .OfType<DevExporterAccreditationSeedService>()
                .Single()
                .ExecuteTask!.WaitAsync(SeedTimeout, TestContext.Current.CancellationToken);
        }

        // Disposing the factory stops the host, then drops its database.
        public async ValueTask DisposeAsync()
        {
            Client?.Dispose();
            if (_factory is not null)
                await _factory.DisposeAsync();
        }
    }

    private static async Task<JsonElement> StatusByNumber(HttpClient client, int orgId, string number)
    {
        using var response = await client.GetAsync(
            $"/api/v1/registrations/by-number/{number}/status?organisationId={orgId}",
            Ct
        );
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"registration {number} should be found");
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static string? GlassProcess(JsonElement status) =>
        status.TryGetProperty("glassRecyclingProcess", out var process) ? process.GetString() : null;
}
