using System.Net;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Test.Auth;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Utils.Mongo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.AccreditationApi;

/// <summary>
/// RA-497 G3: the accreditation's <c>tonnageBandHistory</c> is read from the domain model's Accreditation versions when
/// the model holds the accreditation (DomainModel:DualWrite on), so an in-year upgrade shows the old band from the
/// approval and the new one from the upgrade's approval date. Without the Accreditation it is the one legacy entry.
/// </summary>
public sealed class AccreditationApiTonnageBandHistoryTests : IDisposable
{
    private const string ReExClientId = "epr-backend";
    private const string ReExSecret = "reex-integration-secret";
    private const int Org = 500027;
    private const string Registration = "R27EX5000270012AL";
    private static readonly DateTime ApprovedAt = new(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime UpgradeApprovedOn = new(2027, 6, 10, 0, 0, 0, DateTimeKind.Utc);

    private static string AccreditationPath => $"/v1/organisations/{Org}/registrations/{Registration}/accreditations/2027";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly EphemeralMongoTestFactory _factory;
    private readonly HttpClient _client;

    public AccreditationApiTonnageBandHistoryTests(MongoIntegrationFixture fixture)
    {
        _factory = new EphemeralMongoTestFactory(
            fixture,
            "accreditation_api_bands",
            Environments.Production,
            new Dictionary<string, string?>
            {
                ["ServiceClients:Clients:0:Name"] = "reex",
                ["ServiceClients:Clients:0:ClientId"] = ReExClientId,
                ["AUTH_SHARED_SECRET:REEX"] = ReExSecret,
                ["AUTH_SHARED_SECRET:MANAGEMENT_BE"] = "integration-management-be-secret",
                ["AUTH_SHARED_SECRET:FRONTEND"] = "integration-frontend-secret",
                ["CaseWorking:UseStub"] = "true",
                ["DomainModel:ExpandEnabled"] = "true",
                ["DomainModel:DualWrite"] = "true",
            }
        );
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private ApplicationGroupStores Stores => _factory.Services.GetRequiredService<ApplicationGroupStores>();

    private IAccreditationApplicationPersistence Applications =>
        _factory.Services.GetRequiredService<IAccreditationApplicationPersistence>();

    private async Task<AccreditationApplicationModel> GrantedAsync() =>
        await Applications.CreateAsync(
            new AccreditationApplicationModel
            {
                OrganisationId = "reex-object-id",
                OrgId = Org,
                OrganisationName = "Egger (UK) Limited",
                Year = 2027,
                MaterialType = MaterialType.Aluminium,
                ApplicationStatus = ApplicationStatus.Approved,
                CaseManagementStatusUpdatedAt = ApprovedAt,
                RegistrationReference = Registration,
                RegistrationId = $"reex-registration-{Registration}",
                AccreditationReference = $"A{Registration[1..]}",
                IsExporter = false,
                WasteProcessingType = "reprocessor",
                Nation = Nation.England,
                Prns = new AccreditationApplicationPrns { PlannedTonnageBand = PlannedTonnageBand.UpTo500 },
            }
        ) ?? throw new InvalidOperationException("The legacy insert failed.");

    private async Task MigrateAsync(AccreditationApplicationModel application)
    {
        var migrator = _factory.Services.GetRequiredService<IApplicationGroupMigrator>();
        await InsertRaceRetry.RunInTransactionAsync(
            _factory.Services.GetRequiredService<IMongoDbClientFactory>(),
            (session, token) => migrator.EnsureMigratedAsync(application.Id!.Value, session, token),
            _ => { },
            Ct
        );
    }

    // What a granted upgrade writes: the legacy band, and a new Accreditation version with the band and its date.
    private async Task UpgradedAsync(AccreditationApplicationModel application)
    {
        var accreditation = (
            await Stores.Accreditations.Versions.FindCurrentAsync(
                Builders<AccreditationEntity>.Filter.Eq(a => a.ApplicationId, application.Id),
                cancellationToken: Ct
            )
        )!;
        accreditation.TonnageBand = TonnageBand.UpTo5000;
        accreditation.TonnageBandUpdatedAt = UpgradeApprovedOn;
        await Stores.Accreditations.Versions.UpdateAsync(
            accreditation,
            accreditation.Version,
            ChangeInfo.Of(ChangeReason.TonnageBandChanged, application.Id!.Value),
            cancellationToken: Ct
        );
        var legacy = (await Applications.GetByIdAsync(application.OrganisationId!, application.Id.ToString()!))!;
        legacy.Prns.PlannedTonnageBand = PlannedTonnageBand.UpTo5000;
        Assert.NotNull(await Applications.UpdateAsync(legacy));
    }

    private async Task<List<(string? Band, DateTime RecordedAt)>> HistoryAsync()
    {
        var response = await _client.SendAsync(
            ServiceClientSigner.Request(HttpMethod.Get, AccreditationPath, ReExClientId, ReExSecret),
            Ct
        );
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return
        [
            .. document
                .RootElement.GetProperty("tonnageBandHistory")
                .EnumerateArray()
                .Select(e => (e.GetProperty("tonnageBand").GetString(), e.GetProperty("recordedAt").GetDateTime())),
        ];
    }

    [Fact]
    public async Task Upgraded_ShowsTheOldBandFromTheApprovalAndTheNewFromTheUpgradesApproval()
    {
        var application = await GrantedAsync();
        await MigrateAsync(application);
        await UpgradedAsync(application);

        var history = await HistoryAsync();

        Assert.Equal([("up_to_500", ApprovedAt), ("up_to_5000", UpgradeApprovedOn)], history);
    }

    [Fact]
    public async Task InTheModelAndNeverUpgraded_IsOneEntryFromTheApproval()
    {
        var application = await GrantedAsync();
        await MigrateAsync(application);

        Assert.Equal([("up_to_500", ApprovedAt)], await HistoryAsync());
    }

    // Not yet in the domain model: today's single entry, the legacy band since the approval.
    [Fact]
    public async Task NotInTheModel_IsTheLegacyBandsOneEntry()
    {
        await GrantedAsync();

        Assert.Equal([("up_to_500", ApprovedAt)], await HistoryAsync());
    }
}
