using System.Net;
using System.Net.Http.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DomainModel.DualWrite;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Utils.Mongo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

/// <summary>
/// RA-497: with DomainModel:DualWrite on, a tonnage band upgrade cannot be asked for on an accreditation whose group the
/// model holds (migrated) without an Accreditation for it, as the grant writes the band to it (ChangeRequestTonnageGrant)
/// and would fail. Then every route that would start, show, change or submit the upgrade is a 409, which the frontend
/// shows as "You cannot upgrade your tonnage band". A group not yet migrated stays eligible: the grant migrates it first.
/// Against a real replica set; the flag-off behaviour is TonnageBandUpgradeEndpointTests'.
/// </summary>
public sealed class TonnageBandUpgradeDualWriteTests : IAsyncDisposable
{
    private const string OrganisationId = "6512a0f0c0ffee0000000021";
    private const string ReExRegistrationId = "6512a0f0c0ffee0000000022";
    private const int Year = 2026;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public TonnageBandUpgradeDualWriteTests(MongoIntegrationFixture fixture)
    {
        var caseWorking = Substitute.For<ICaseWorkingApiAdapter>();
        var reEx = Substitute.For<IReExApiAdapter>();
        _factory = new EphemeralMongoTestFactory(
            fixture,
            "tonnageupgrade",
            Environments.Development,
            new Dictionary<string, string?>
            {
                ["DomainModel:ExpandEnabled"] = "true",
                ["DomainModel:DualWrite"] = "true",
                [FeatureFlags.InYearChangesEnabledKey] = "true",
            },
            configureWebHost: builder =>
                builder.ConfigureServices(services =>
                {
                    services.AddSingleton(caseWorking);
                    services.AddSingleton(reEx);
                    services.AddSingleton<TimeProvider>(
                        new TestClock(new DateTime(Year, 9, 1, 9, 0, 0, DateTimeKind.Utc))
                    );
                })
        );
        _client = _factory.CreateClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    private IAccreditationApplicationPersistence Applications =>
        _factory.Services.GetRequiredService<IAccreditationApplicationPersistence>();

    private IChangeRequestPersistence Requests => _factory.Services.GetRequiredService<IChangeRequestPersistence>();

    // A granted, current-year reprocessor accreditation on "Up to 500 tonnes".
    private async Task<AccreditationApplicationModel> GrantedAsync() =>
        (
            await Applications.CreateAsync(
                new AccreditationApplicationModel
                {
                    Id = ObjectId.GenerateNewId(),
                    OrganisationId = OrganisationId,
                    OrganisationName = "Acme Recycling Ltd",
                    RegistrationId = ReExRegistrationId,
                    WasteProcessingType = "reprocessor",
                    Nation = Nation.England,
                    MaterialType = MaterialType.Steel,
                    Year = Year,
                    ApplicationStatus = ApplicationStatus.Approved,
                    RegistrationReference = "R26ER5000270021ST",
                    AccreditationReference = "A26ER5000270021ST",
                    Prns = new AccreditationApplicationPrns { PlannedTonnageBand = PlannedTonnageBand.UpTo500 },
                }
            )
        )!;

    // Migrates the application's group as any earlier write would, which creates its Accreditation.
    private async Task MigrateAsync(AccreditationApplicationModel application)
    {
        var result = await _factory
            .Services.GetRequiredService<IDualWriteUnitOfWork>()
            .RunAsync("Test", application.Id.ToString()!, (_, _) => Task.FromResult(Results.Ok()), Ct);
        Assert.IsType<IStatusCodeHttpResult>(result, exactMatch: false);
    }

    private async Task DeleteTheModelsAccreditationAsync(AccreditationApplicationModel application)
    {
        var deleted = await _factory
            .Services.GetRequiredService<IMongoDbClientFactory>()
            .GetCollection<BsonDocument>(DomainModelCollections.AccreditationVersions)
            .DeleteManyAsync(new BsonDocument("applicationId", application.Id!.Value), Ct);
        Assert.True(deleted.DeletedCount > 0);
    }

    private static string Base(AccreditationApplicationModel application) =>
        $"/api/v1/accreditation-changes/{OrganisationId}/{application.Id}/tonnage-band-upgrade";

    private static string Current(AccreditationApplicationModel application) => $"{Base(application)}/requests/current";

    private static object Declaration =>
        new
        {
            fullName = "Jane Smith",
            jobTitle = "Director",
            email = "jane@example.com",
            paymentReference = "PAY-1",
        };

    private static async Task AssertNotInModelAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(
            TonnageBandUpgradeEndpoints.NotInModelMessage,
            await response.Content.ReadAsStringAsync(Ct),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task ModelHoldsTheAccreditation_TheUpgradeCanBeAskedFor()
    {
        var application = await GrantedAsync();
        await MigrateAsync(application);

        var status = await _client.GetAsync(Base(application), Ct);
        var started = await _client.PostAsJsonAsync(Current(application), new { requestedBand = "UpTo5000" }, Ct);

        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
    }

    [Fact]
    public async Task ModelLacksTheAccreditation_StatusAndStartAre409()
    {
        var application = await GrantedAsync();
        await MigrateAsync(application);
        await DeleteTheModelsAccreditationAsync(application);

        await AssertNotInModelAsync(await _client.GetAsync(Base(application), Ct));
        await AssertNotInModelAsync(
            await _client.PostAsJsonAsync(Current(application), new { requestedBand = "UpTo5000" }, Ct)
        );
        Assert.Empty(await Requests.ListAsync(OrganisationId, application.Id.ToString()!, Ct));
    }

    // Not yet migrated (the model holds neither the application nor its Accreditation): still eligible, as the grant's
    // unit of work migrates the group first, which builds the Accreditation of an approved application.
    [Fact]
    public async Task NotYetMigrated_TheUpgradeCanBeAskedFor()
    {
        var application = await GrantedAsync();

        var status = await _client.GetAsync(Base(application), Ct);
        var started = await _client.PostAsJsonAsync(Current(application), new { requestedBand = "UpTo5000" }, Ct);

        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
    }

    // A draft started while the Accreditation was there can't be shown, changed or submitted once it is gone, but it
    // can still be cancelled.
    [Fact]
    public async Task ModelLacksTheAccreditation_ADraftCannotBeShownChangedOrSubmitted_ButCanBeCancelled()
    {
        var application = await GrantedAsync();
        await MigrateAsync(application);
        Assert.Equal(
            HttpStatusCode.Created,
            (await _client.PostAsJsonAsync(Current(application), new { requestedBand = "UpTo5000" }, Ct)).StatusCode
        );
        await DeleteTheModelsAccreditationAsync(application);

        await AssertNotInModelAsync(await _client.GetAsync(Current(application), Ct));
        await AssertNotInModelAsync(
            await _client.PatchAsJsonAsync(Current(application), new { requestedBand = "UpTo10000" }, Ct)
        );
        await AssertNotInModelAsync(
            await _client.PostAsJsonAsync($"{Current(application)}/submit", Declaration, Ct)
        );
        var draft = Assert.Single(await Requests.ListAsync(OrganisationId, application.Id.ToString()!, Ct));
        Assert.Equal(ChangeRequestStatus.InProgress, draft.Status);

        var cancelled = await _client.DeleteAsync(Current(application), Ct);

        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
        Assert.Empty(await Requests.ListAsync(OrganisationId, application.Id.ToString()!, Ct));
    }
}
