using System.Net;
using System.Net.Http.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Test.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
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

    // A granted reprocessor accreditation on "Up to 500 tonnes", with a submitted upgrade to "Up to 5,000 tonnes".
    private async Task<AccreditationApplicationModel> SubmittedAsync()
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
                    Prns = new AccreditationApplicationPrns { PlannedTonnageBand = PlannedTonnageBand.UpTo500 },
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
}
