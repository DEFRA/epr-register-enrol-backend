using System.Diagnostics;
using System.Net;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Test.Auth;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EprRegisterEnrolBackend.Test.AccreditationApi;

// RA-802 AC6: a page of 100 exporters with realistic weight is served inside the service-client query timeout (5
// seconds by default) and does not become a 503 query_timeout. Kept apart from AccreditationApiEndpointTests so it can
// run alone (RunsAlone): timed alongside the rest of the suite on the shared mongod, it took 5.48 s (RA-939).
[Collection(nameof(RunsAlone))]
public sealed class AccreditationApiSearchTimingTests : IDisposable
{
    private const string ReExClientId = "epr-backend";
    private const string ReExSecret = "reex-integration-secret";

    private readonly EphemeralMongoTestFactory _factory;
    private readonly HttpClient _client;

    public AccreditationApiSearchTimingTests(MongoIntegrationFixture fixture)
    {
        _factory = new EphemeralMongoTestFactory(
            fixture,
            "accreditation_api_timing",
            Environments.Production,
            new Dictionary<string, string?>
            {
                ["ServiceClients:Clients:0:Name"] = "reex",
                ["ServiceClients:Clients:0:ClientId"] = ReExClientId,
                ["AUTH_SHARED_SECRET:REEX"] = ReExSecret,
                ["AUTH_SHARED_SECRET:MANAGEMENT_BE"] = "integration-management-be-secret",
                ["AUTH_SHARED_SECRET:FRONTEND"] = "integration-frontend-secret",
                ["CaseWorking:UseStub"] = "true",
            }
        );
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // 10 selected sites each, each with 3 interim sites (one withdrawn, so it carries a longer status history). The
    // 200 proves the database queries finished inside the server's limit, which turns an overrun into a 503. The
    // stopwatch also covers mapping and serialising the 2 MB page: about 0.6 s measured locally on 2026-11-24 (legacy
    // source, ephemeral Mongo), so 15 s still catches a real regression without failing on a busy machine.
    [Fact]
    public async Task Search_PageOf100HeavyExporters_IsServedWithinTheQueryTimeout()
    {
        var persistence = _factory.Services.GetRequiredService<IAccreditationApplicationPersistence>();
        for (var i = 0; i < 100; i++)
            (await persistence.CreateAsync(HeavyExporter(i))).Should().NotBeNull();

        var stopwatch = Stopwatch.StartNew();
        var response = await _client.SendAsync(
            ServiceClientSigner.Request(HttpMethod.Get, "/v1/accreditations?limit=100", ReExClientId, ReExSecret),
            Ct
        );
        var text = await response.Content.ReadAsStringAsync(Ct);
        stopwatch.Stop();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = JsonDocument.Parse(text).RootElement.GetProperty("items").EnumerateArray().ToList();
        items.Should().HaveCount(100);
        items.Should().OnlyContain(i => i.GetProperty("overseasSites").GetArrayLength() == 10);
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15));
    }

    private static AccreditationApplicationModel HeavyExporter(int index) =>
        new()
        {
            OrganisationId = "reex-object-id",
            OrgId = 500027,
            OrganisationName = "Egger (UK) Limited",
            Year = 2027,
            MaterialType = MaterialType.Aluminium,
            ApplicationStatus = ApplicationStatus.Approved,
            RegistrationReference = $"R27EX50002700{index:000}AL",
            AccreditationReference = $"A27EX50002700{index:000}AL",
            IsExporter = true,
            WasteProcessingType = "exporter",
            Nation = Nation.England,
            OverseasSites = new AccreditationApplicationOverseasSites
            {
                Sites = [.. Enumerable.Range(1, 10).Select(SiteWithInterimSites)],
            },
        };

    private static OverseasSiteModel SiteWithInterimSites(int id) =>
        new()
        {
            SiteId = id,
            OrsId = id.ToString("000"),
            SiteName = $"Site {id:000}",
            AddressLine1 = $"{id} Hafenstrasse",
            TownOrCity = "Hamburg",
            Country = "Germany",
            Selected = true,
            InterimSites =
            [
                Interim(id * 10 + 1, removed: false),
                Interim(id * 10 + 2, removed: false),
                Interim(id * 10 + 3, removed: true),
            ],
        };

    private static InterimSiteModel Interim(int id, bool removed) =>
        new()
        {
            SiteId = id,
            SiteNumber = id.ToString("000"),
            Country = "Germany",
            SiteName = $"Interim {id}",
            AddressLine1 = "Line 1",
            TownOrCity = "Town",
            ContactName = "n",
            ContactEmail = "e@example.com",
            ContactPhone = "1",
            RemovedAt = removed ? DateTime.UtcNow : null,
        };
}
