using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.OrsIdAlignment;
using EprRegisterEnrolBackend.Test.Auth;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.OrsIdAlignment;

// RA-867: a real (not dry) alignment through the real route, signed as Re/Ex, with the domain model on and Case
// Management answering through a stand-in. OrsIdAlignmentServiceTests covers the alignment's rules; this proves the
// outcomes arrive over HTTP: 200 when applied, 502 when Case Management refuses (and nothing changed), and that the
// client is recognised by its configured name, not a fixed id.
public sealed class OrsIdAlignmentRealRunEndpointTests : IDisposable
{
    private const string Number = "R27ER5000270036PL";
    private const string Path = $"/admin/registrations/{Number}/overseas-sites/ors-ids";

    // Neither the id the docs name nor its case: the policy goes by the configured name.
    private const string ReExClientId = "reex-client-of-this-environment";
    private const string ReExSecret = "reex-integration-secret";
    private static readonly Guid WorkItemId = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a27");

    private readonly EphemeralMongoTestFactory _factory;
    private readonly HttpClient _client;
    private readonly ICaseWorkingApiAdapter _caseWorking = Substitute.For<ICaseWorkingApiAdapter>();

    public OrsIdAlignmentRealRunEndpointTests(MongoIntegrationFixture fixture)
    {
        _factory = new EphemeralMongoTestFactory(
            fixture,
            "ors_id_real_run",
            Environments.Production,
            new Dictionary<string, string?>
            {
                ["ServiceClients:Clients:0:Name"] = "ReEx",
                ["ServiceClients:Clients:0:ClientId"] = ReExClientId,
                ["AUTH_SHARED_SECRET:REEX"] = ReExSecret,
                ["AUTH_SHARED_SECRET:MANAGEMENT_BE"] = "integration-management-be-secret",
                ["AUTH_SHARED_SECRET:FRONTEND"] = "integration-frontend-secret",
                ["DomainModel:ExpandEnabled"] = "true",
                ["DomainModel:DualWrite"] = "true",
                ["DomainModel:DualWriteSeed"] = "true",
            },
            configureWebHost: builder =>
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<ICaseWorkingApiAdapter>();
                    services.AddSingleton(_caseWorking);
                })
        );
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void CaseManagementAnswers(bool applied) =>
        _caseWorking
            .CorrectOrsIdsAsync(default!, default!, default, default)
            .ReturnsForAnyArgs(call =>
                new CaseManagementOrsIdResult(
                    applied,
                    applied ? [.. call.Arg<CaseManagementOrsIdCorrection>().WorkItems.Select(w => w.WorkItemId)] : [],
                    applied ? null : "Case Management answered 409."
                )
            );

    private async Task SeedAsync()
    {
        var applications = _factory.Services.GetRequiredService<IAccreditationApplicationPersistence>();
        await applications.CreateAsync(
            new AccreditationApplicationModel
            {
                OrganisationId = "6512a0f0c0ffee0000000001",
                RegistrationId = "6512a0f0c0ffee0000000002",
                OrgId = 999999,
                OrganisationName = "Test Exporter Ltd",
                Nation = Nation.England,
                Year = 2027,
                MaterialType = MaterialType.Plastic,
                ApplicationStatus = ApplicationStatus.Approved,
                ApplicationReference = "AP2027",
                RegistrationReference = Number,
                CaseManagementWorkItemId = WorkItemId,
                OverseasSites = new AccreditationApplicationOverseasSites
                {
                    Sites = [new OverseasSiteModel { SiteId = 7, OrsId = "007", SiteName = "Rotterdam", Country = "Netherlands" }],
                },
            }
        );
    }

    private Task<HttpResponseMessage> PutAsync(string url, string? requestId = null, string from = "007", string to = "003")
    {
        var request = ServiceClientSigner.Request(HttpMethod.Put, url, ReExClientId, ReExSecret, userId: "alice-1", userName: "Alice Example");
        request.Content = JsonContent.Create(
            new
            {
                requestId = requestId ?? Guid.NewGuid().ToString(),
                pairs = new[] { new { from, to } },
                reason = "Admin data correction",
            }
        );
        return _client.SendAsync(request, Ct);
    }

    private static async Task<IEnumerable<string?>> ErrorCodesAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct))
            .GetProperty("errors")
            .EnumerateArray()
            .Select(e => e.GetProperty("code").GetString());

    private async Task<string?> LegacyOrsIdAsync()
    {
        var applications = _factory.Services.GetRequiredService<IAccreditationApplicationPersistence>();
        return (await applications.GetByRegistrationReferenceAsync(Number, null, Ct)).Single().OverseasSites!.Sites.Single().OrsId;
    }

    [Fact]
    public async Task ReEx_IsRecognisedByItsConfiguredName_AndCanDryRun()
    {
        await SeedAsync();

        var response = await PutAsync($"{Path}?dryRun=true");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await _caseWorking.DidNotReceiveWithAnyArgs().CorrectOrsIdsAsync(default!, default!, default, Ct);
        (await LegacyOrsIdAsync()).Should().Be("007");
    }

    [Fact]
    public async Task ARealRun_CorrectsTheOrsId_AndAsksCaseManagementToCorrectItsCopy()
    {
        await SeedAsync();
        CaseManagementAnswers(applied: true);

        var response = await PutAsync(Path);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("changed").GetBoolean().Should().BeTrue();
        body.GetProperty("dryRun").GetBoolean().Should().BeFalse();
        (await LegacyOrsIdAsync()).Should().Be("003");
        await _caseWorking.Received(1).CorrectOrsIdsAsync(
            Arg.Is<CaseManagementOrsIdCorrection>(c =>
                c.WorkItems.Single().WorkItemId == WorkItemId && c.RequestId != null && c.ReversalOf == null
            ),
            "alice-1",
            "Alice Example",
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public async Task ARealRun_IsBadGateway_AndChangesNothing_WhenCaseManagementRefuses()
    {
        await SeedAsync();
        CaseManagementAnswers(applied: false);

        var response = await PutAsync(Path);

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await ErrorCodesAsync(response)).Should().Equal("case_management_update_failed");
        (await LegacyOrsIdAsync()).Should().Be("007");
        // Put back: the same correction reversed, naming the request it undoes.
        await _caseWorking.Received(1).CorrectOrsIdsAsync(
            Arg.Is<CaseManagementOrsIdCorrection>(c => c.ReversalOf != null && c.WorkItems.Single().Sites.Single().ToOrsId == "007"),
            "alice-1",
            "Alice Example",
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public async Task ARealRun_IsConflict_AndChangesNothing_ForAFromNoOrsHolds()
    {
        await SeedAsync();
        CaseManagementAnswers(applied: true);

        var response = await PutAsync(Path, from: "999");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodesAsync(response)).Should().Equal("stale_ors_id");
        (await LegacyOrsIdAsync()).Should().Be("007");
        await _caseWorking.DidNotReceiveWithAnyArgs().CorrectOrsIdsAsync(default!, default!, default, Ct);
    }

    [Fact]
    public async Task AResend_AnswersWithTheOriginalResult_AndChangesNothing()
    {
        await SeedAsync();
        CaseManagementAnswers(applied: true);
        var requestId = Guid.NewGuid().ToString();
        (await PutAsync(Path, requestId)).StatusCode.Should().Be(HttpStatusCode.OK);

        var resend = await PutAsync(Path, requestId);

        resend.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resend.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("changed").GetBoolean().Should().BeFalse();
        body.GetProperty("requestId").GetString().Should().Be(requestId);
        (await LegacyOrsIdAsync()).Should().Be("003");
        await _caseWorking.ReceivedWithAnyArgs(1).CorrectOrsIdsAsync(default!, default!, default, Ct);
    }

    [Fact]
    public async Task ARequestIdAlreadyAppliedWithADifferentBody_IsUnprocessable()
    {
        await SeedAsync();
        CaseManagementAnswers(applied: true);
        var requestId = Guid.NewGuid().ToString();
        (await PutAsync(Path, requestId)).StatusCode.Should().Be(HttpStatusCode.OK);

        var reused = await PutAsync(Path, requestId, from: "003", to: "004");

        reused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ErrorCodesAsync(reused)).Should().Equal("request_id_reused");
        (await LegacyOrsIdAsync()).Should().Be("003");
    }
}
