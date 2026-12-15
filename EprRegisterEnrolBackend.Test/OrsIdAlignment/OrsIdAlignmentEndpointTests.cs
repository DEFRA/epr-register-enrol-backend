using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Test.Auth;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EprRegisterEnrolBackend.Test.OrsIdAlignment;

// RA-867: PUT /admin/registrations/{registrationNumber}/overseas-sites/ors-ids: only Re/Ex's client, for a named user.
// The alignment itself is tested in OrsIdAlignmentServiceTests; this checks the route, who may call it, and the wiring.
public sealed class OrsIdAlignmentEndpointTests : IDisposable
{
    private const string Number = "R27ER5000270036PL";
    private const string Path = $"/admin/registrations/{Number}/overseas-sites/ors-ids";
    private const string ReExClientId = "epr-ReEx-Client";
    private const string ReExSecret = "reex-integration-secret";
    private const string AdminClientId = "epr-register-enrol-admin";
    private const string AdminSecret = "admin-integration-secret";

    private readonly EphemeralMongoTestFactory _factory;
    private readonly HttpClient _client;

    public OrsIdAlignmentEndpointTests(MongoIntegrationFixture fixture)
    {
        _factory = new EphemeralMongoTestFactory(
            fixture,
            "ors_id_endpoint",
            Environments.Production,
            new Dictionary<string, string?>
            {
                ["ServiceClients:Clients:0:Name"] = "reex",
                ["ServiceClients:Clients:0:ClientId"] = ReExClientId,
                ["ServiceClients:Clients:1:Name"] = "admin",
                ["ServiceClients:Clients:1:ClientId"] = AdminClientId,
                ["AUTH_SHARED_SECRET:REEX"] = ReExSecret,
                ["AUTH_SHARED_SECRET:ADMIN"] = AdminSecret,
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

    private static object Body(string from = "007", string? to = "003") =>
        new
        {
            requestId = Guid.NewGuid().ToString(),
            pairs = new[] { new { from, to } },
            reason = "Admin data correction",
        };

    private Task<HttpResponseMessage> PutAsync(
        string url,
        object body,
        string clientId = ReExClientId,
        string secret = ReExSecret,
        string? userId = "alice-1",
        string? userName = "Alice Example"
    )
    {
        var request = ServiceClientSigner.Request(HttpMethod.Put, url, clientId, secret, userId: userId, userName: userName);
        request.Content = JsonContent.Create(body);
        return _client.SendAsync(request, Ct);
    }

    private async Task SeedAsync()
    {
        var applications = _factory.Services.GetRequiredService<IAccreditationApplicationPersistence>();
        await applications.CreateAsync(
            new AccreditationApplicationModel
            {
                OrganisationId = "org-1",
                RegistrationId = "reg-1",
                MaterialType = MaterialType.Plastic,
                Year = 2027,
                RegistrationReference = Number,
                OverseasSites = new AccreditationApplicationOverseasSites
                {
                    Sites = [new OverseasSiteModel { SiteId = 7, OrsId = "007", SiteName = "Rotterdam" }],
                },
            }
        );
    }

    private static async Task<IEnumerable<string?>> ErrorCodesAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct))
            .GetProperty("errors")
            .EnumerateArray()
            .Select(e => e.GetProperty("code").GetString());

    [Fact]
    public async Task ReEx_CanDryRunAnAlignment()
    {
        await SeedAsync();

        var response = await PutAsync($"{Path}?dryRun=true", Body());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("dryRun").GetBoolean().Should().BeTrue();
        body.GetProperty("pairs")[0].GetProperty("to").GetString().Should().Be("003");
    }

    [Fact]
    public async Task ReEx_GetsTheServicesAnswer_ForAnUnknownRegistration()
    {
        var response = await PutAsync($"{Path}?dryRun=true", Body());

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodesAsync(response)).Should().Equal("registration_not_found");
    }

    // The domain model is off in this host, so a real (not dry) run cannot change legacy and the model together.
    [Fact]
    public async Task ARealRun_IsUnavailable_WhileTheDomainModelIsNotWrittenToo()
    {
        await SeedAsync();

        var response = await PutAsync(Path, Body());

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ErrorCodesAsync(response)).Should().Equal("alignment_unavailable");
    }

    [Fact]
    public async Task ARequestWithNoUser_IsUnauthorised()
    {
        var response = await PutAsync($"{Path}?dryRun=true", Body(), userId: null, userName: null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await ErrorCodesAsync(response)).Should().Equal("user_required");
    }

    [Fact]
    public async Task TheAdminClient_IsForbidden()
    {
        var response = await PutAsync($"{Path}?dryRun=true", Body(), AdminClientId, AdminSecret);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AnUnsignedRequest_IsUnauthorised()
    {
        var response = await _client.PutAsJsonAsync($"{Path}?dryRun=true", Body(), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ReEx_StillCannotReadTheRestOfTheAdminApi()
    {
        var response = await _client.SendAsync(
            ServiceClientSigner.Request(HttpMethod.Get, "/admin/accreditation-applications", ReExClientId, ReExSecret),
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
