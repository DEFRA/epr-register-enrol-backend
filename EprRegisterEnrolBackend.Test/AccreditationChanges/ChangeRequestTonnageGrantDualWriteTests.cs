using System.Net;
using System.Net.Http.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DomainModel.DualWrite;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Utils.Mongo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

/// <summary>
/// RA-497 T6 (RA-838 AC04/AC13): Case Management's <c>approved</c> push for a tonnage band upgrade grants it in one
/// dual-write transaction, end to end over HTTP against a real replica set: the item, the legacy accreditation
/// application's planned band and the domain model's Accreditation (its band and the date it was last changed, the
/// approval date) commit together. Prior art: ChangeRequestGrantDualWriteTests.
/// </summary>
public sealed class ChangeRequestTonnageGrantDualWriteTests : IAsyncDisposable
{
    private const string OrganisationId = "6512a0f0c0ffee0000000011";
    private const string ReExRegistrationId = "6512a0f0c0ffee0000000012";
    private static readonly DateTime Watermark = new(2026, 6, 2, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly ApprovalDate = new(2026, 6, 10);
    private static readonly DateTime ApprovedOn = new(2026, 6, 10, 0, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;
    private readonly Guid _workItemId = Guid.NewGuid();
    private readonly Switches _switches = new();

    public ChangeRequestTonnageGrantDualWriteTests(MongoIntegrationFixture fixture)
    {
        var caseWorking = Substitute.For<ICaseWorkingApiAdapter>();
        var reEx = Substitute.For<IReExApiAdapter>();
        _factory = new EphemeralMongoTestFactory(
            fixture,
            "tonnagegrant",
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
                    services.Replace(
                        ServiceDescriptor.Singleton<IApplicationModelSync>(sp => new SwitchableSync(
                            ActivatorUtilities.CreateInstance<ApplicationModelSync>(sp),
                            _switches
                        ))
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

    private ApplicationGroupStores Stores => _factory.Services.GetRequiredService<ApplicationGroupStores>();

    // A granted reprocessor accreditation on "Up to 500 tonnes" (or with no band recorded, which is taken to be on it,
    // AC17), with a submitted upgrade to "Up to 5,000 tonnes".
    private async Task<AccreditationApplicationModel> SubmittedAsync(
        PlannedTonnageBand? legacyBand = PlannedTonnageBand.UpTo500
    )
    {
        var application = (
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
                    Year = 2026,
                    ApplicationStatus = ApplicationStatus.Approved,
                    RegistrationReference = "R26ER5000270011ST",
                    AccreditationReference = "A26ER5000270011ST",
                    Prns = new AccreditationApplicationPrns { PlannedTonnageBand = legacyBand },
                }
            )
        )!;
        var inserted = await Requests.InsertAsync(
            new AccreditationChangeRequest
            {
                OrganisationId = OrganisationId,
                ApplicationId = application.Id.ToString(),
                RegistrationId = ReExRegistrationId,
                MaterialType = MaterialType.Steel,
                Year = 2026,
                Status = ChangeRequestStatus.Submitted,
                SubmittedAt = Watermark.AddDays(-1),
                TonnageBandUpgrade = new TonnageBandUpgradeItem
                {
                    FromBand = PlannedTonnageBand.UpTo500,
                    RequestedBand = PlannedTonnageBand.UpTo5000,
                    Status = ChangeItemStatus.DulyMade,
                    AccreditationApplicationId = application.Id.ToString(),
                    CaseManagementWorkItemId = _workItemId,
                    CaseManagementStatusUpdatedAt = Watermark,
                },
            },
            Ct
        );
        Assert.True(inserted);
        return application;
    }

    // Migrates the application's group as any earlier write would, so a test can change the model before the grant.
    private async Task MigrateAsync(AccreditationApplicationModel application)
    {
        var result = await _factory
            .Services.GetRequiredService<IDualWriteUnitOfWork>()
            .RunAsync("Test", application.Id.ToString()!, (_, _) => Task.FromResult(Results.Ok()), Ct);
        Assert.IsType<IStatusCodeHttpResult>(result, exactMatch: false);
    }

    private IMongoCollection<BsonDocument> AccreditationVersions =>
        _factory
            .Services.GetRequiredService<IMongoDbClientFactory>()
            .GetCollection<BsonDocument>(DomainModelCollections.AccreditationVersions);

    private async Task<ApplicationEntity> ApplicationEntityAsync(AccreditationApplicationModel application) =>
        (
            await Stores.Applications.Versions.FindCurrentAsync(
                Builders<ApplicationEntity>.Filter.Eq(a => a.EntityId, application.Id!.Value),
                cancellationToken: Ct
            )
        )!;

    // Nothing of the grant is anywhere: the item is still being assessed and the legacy band unchanged.
    private async Task AssertNotGrantedAsync(AccreditationApplicationModel application)
    {
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.DulyMade, item.Status);
        Assert.Null(item.ValidFrom);
        Assert.Equal(Watermark, item.CaseManagementStatusUpdatedAt);
        Assert.Equal(PlannedTonnageBand.UpTo500, await LegacyBandAsync(application));
    }

    private Task<HttpResponseMessage> PushAsync(string toStateId, DateTime occurredAt) =>
        _client.PostAsJsonAsync(
            $"/api/v1/accreditation-changes/case-management/{_workItemId}/status",
            new
            {
                toStateId,
                toStateDisplayName = toStateId,
                actionId = toStateId,
                actionDisplayName = toStateId,
                occurredAt,
                effectiveDate = toStateId == "approved" ? ApprovalDate : (DateOnly?)null,
            },
            Ct
        );

    private async Task<TonnageBandUpgradeItem> ItemAsync() =>
        (await Requests.GetByCaseManagementWorkItemIdAsync(_workItemId, Ct))!.TonnageBandUpgrade!;

    private async Task<PlannedTonnageBand?> LegacyBandAsync(AccreditationApplicationModel application) =>
        (await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!))!.Prns.PlannedTonnageBand;

    private async Task<AccreditationEntity> AccreditationEntityAsync(AccreditationApplicationModel application) =>
        (
            await Stores.Accreditations.Versions.FindCurrentAsync(
                Builders<AccreditationEntity>.Filter.Eq(a => a.ApplicationId, application.Id),
                cancellationToken: Ct
            )
        )!;

    [Fact]
    public async Task Approved_MovesTheItemTheLegacyApplicationAndTheModelsAccreditationToTheRequestedBand()
    {
        var application = await SubmittedAsync();
        var occurredAt = Watermark.AddDays(8);

        var response = await PushAsync("approved", occurredAt);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.Approved, item.Status);
        Assert.Equal(ApprovedOn, item.ValidFrom);
        Assert.Equal(new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc), item.ValidTo);
        Assert.Equal(PlannedTonnageBand.UpTo5000, await LegacyBandAsync(application));

        var accreditation = await AccreditationEntityAsync(application);
        Assert.Equal(TonnageBand.UpTo5000, accreditation.TonnageBand);
        Assert.Equal(ApprovedOn, accreditation.TonnageBandUpdatedAt);
        Assert.Equal(ChangeReason.TonnageBandChanged, accreditation.LastChange.Reason);
        Assert.True(accreditation.Version > 1, "the grant is a new version of the existing Accreditation");
    }

    [Fact]
    public async Task ApprovedAgain_WritesNoNewAccreditationVersion()
    {
        var application = await SubmittedAsync();
        var occurredAt = Watermark.AddDays(8);
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", occurredAt)).StatusCode);
        var version = (await AccreditationEntityAsync(application)).Version;

        var again = await PushAsync("approved", occurredAt.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(version, (await AccreditationEntityAsync(application)).Version);
    }

    [Fact]
    public async Task Rejected_LeavesTheBandEverywhere()
    {
        var application = await SubmittedAsync();

        var response = await PushAsync("rejected", Watermark.AddDays(8));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ChangeItemStatus.Rejected, (await ItemAsync()).Status);
        Assert.Equal(PlannedTonnageBand.UpTo500, await LegacyBandAsync(application));
        var accreditation = await AccreditationEntityAsync(application);
        Assert.Equal(TonnageBand.UpTo500, accreditation.TonnageBand);
        Assert.Null(accreditation.TonnageBandUpdatedAt);
    }

    // The grant's writes are one transaction: when a model write after them (the unit of work's sync of the
    // Application version) fails, the legacy band, the Accreditation and the item all roll back, and the push is a 500
    // that Case Management retries.
    [Fact]
    public async Task Approved_ModelWriteFails_RollsEverythingBackAndARetryGrants()
    {
        var application = await SubmittedAsync();
        await MigrateAsync(application);
        var versionBefore = (await AccreditationEntityAsync(application)).Version;
        _switches.FailSync = true;

        var failed = await PushAsync("approved", Watermark.AddDays(8));

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        await AssertNotGrantedAsync(application);
        var accreditation = await AccreditationEntityAsync(application);
        Assert.Equal(versionBefore, accreditation.Version);
        Assert.Equal(TonnageBand.UpTo500, accreditation.TonnageBand);
        Assert.Null(accreditation.TonnageBandUpdatedAt);

        _switches.FailSync = false;
        var retried = await PushAsync("approved", Watermark.AddDays(8).AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.Equal(ChangeItemStatus.Approved, (await ItemAsync()).Status);
        Assert.Equal(PlannedTonnageBand.UpTo5000, await LegacyBandAsync(application));
        Assert.Equal(TonnageBand.UpTo5000, (await AccreditationEntityAsync(application)).TonnageBand);
    }

    // The model holds the application but not its Accreditation: the grant fails (500) with nothing written, the
    // legacy band included, and once the Accreditation is there Case Management's retry grants it.
    [Fact]
    public async Task Approved_ModelLacksTheAccreditation_Is500WithNothingWrittenAndARetryLaterGrants()
    {
        var application = await SubmittedAsync();
        await MigrateAsync(application);
        var filter = new BsonDocument("applicationId", application.Id!.Value);
        var saved = await AccreditationVersions.Find(filter).ToListAsync(Ct);
        Assert.NotEmpty(saved);
        await AccreditationVersions.DeleteManyAsync(filter, Ct);

        var failed = await PushAsync("approved", Watermark.AddDays(8));

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        await AssertNotGrantedAsync(application);
        Assert.Equal(0, await AccreditationVersions.CountDocumentsAsync(filter, cancellationToken: Ct));

        await AccreditationVersions.InsertManyAsync(saved, cancellationToken: Ct);
        var retried = await PushAsync("approved", Watermark.AddDays(8).AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.Equal(ChangeItemStatus.Approved, (await ItemAsync()).Status);
        Assert.Equal(PlannedTonnageBand.UpTo5000, await LegacyBandAsync(application));
        var accreditation = await AccreditationEntityAsync(application);
        Assert.Equal(TonnageBand.UpTo5000, accreditation.TonnageBand);
        Assert.Equal(ApprovedOn, accreditation.TonnageBandUpdatedAt);
    }

    // The unit of work's sync brings the Application version's PRNs section in line with the granted band.
    [Fact]
    public async Task Approved_SyncsTheApplicationsPrnsSection()
    {
        var application = await SubmittedAsync();
        await MigrateAsync(application);
        Assert.Equal(
            TonnageBand.UpTo500,
            (await ApplicationEntityAsync(application)).AsAccreditation().Prns.PlannedTonnageBand
        );

        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", Watermark.AddDays(8))).StatusCode);

        Assert.Equal(
            TonnageBand.UpTo5000,
            (await ApplicationEntityAsync(application)).AsAccreditation().Prns.PlannedTonnageBand
        );
    }

    // AC17: an accreditation with no band recorded is on "Up to 500 tonnes"; the grant gives it the requested band in
    // legacy and in the model, with the date it was set.
    [Fact]
    public async Task Approved_NoLegacyBand_GivesTheRequestedBandEverywhere()
    {
        var application = await SubmittedAsync(legacyBand: null);

        var response = await PushAsync("approved", Watermark.AddDays(8));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ChangeItemStatus.Approved, (await ItemAsync()).Status);
        Assert.Equal(PlannedTonnageBand.UpTo5000, await LegacyBandAsync(application));
        var accreditation = await AccreditationEntityAsync(application);
        Assert.Equal(TonnageBand.UpTo5000, accreditation.TonnageBand);
        Assert.Equal(ApprovedOn, accreditation.TonnageBandUpdatedAt);
        Assert.Equal(ChangeReason.TonnageBandChanged, accreditation.LastChange.Reason);
        Assert.Equal(
            TonnageBand.UpTo5000,
            (await ApplicationEntityAsync(application)).AsAccreditation().Prns.PlannedTonnageBand
        );
    }

    private sealed class Switches
    {
        public volatile bool FailSync;
    }

    private sealed class SwitchableSync(IApplicationModelSync inner, Switches switches) : IApplicationModelSync
    {
        public Task SyncAsync(
            ObjectId applicationId,
            IClientSessionHandle session,
            CancellationToken cancellationToken = default
        ) =>
            switches.FailSync
                ? throw new InvalidOperationException("model write failed")
                : inner.SyncAsync(applicationId, session, cancellationToken);
    }
}
