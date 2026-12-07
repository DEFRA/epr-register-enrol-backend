using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DomainModel.DualWrite;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Test.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

/// <summary>
/// RA-683: Case Management's approval of an update to a registered ORS, over HTTP with dual-write on. The ORS gets a new
/// version with the changed details, valid from when it is recorded; it stays Active, registered and not selected; its
/// first approved date is kept. On an accredited operator's registration the unselected site on the current
/// accreditation changes too. A replayed approval writes nothing more.
/// </summary>
public sealed class ChangeRequestRegisteredUpdateGrantDualWriteTests : IAsyncDisposable
{
    private const string OrganisationId = "6512a0f0c0ffee0000000021";
    private const string ReExRegistrationId = "6512a0f0c0ffee0000000022";
    private const string OrsId = "005";
    private static readonly DateTime SubmittedAt = new(2026, 4, 30, 9, 15, 0, DateTimeKind.Utc);
    private static readonly DateTime Watermark = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly ApprovalDate = new(2026, 12, 20);
    private static readonly DateTime ValidFrom = new(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime FirstApproved = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;
    private readonly Guid _workItemId = Guid.NewGuid();
    private readonly LegacyWrites _legacyWrites = new();

    public ChangeRequestRegisteredUpdateGrantDualWriteTests(MongoIntegrationFixture fixture)
    {
        var caseWorking = Substitute.For<ICaseWorkingApiAdapter>();
        var reEx = Substitute.For<IReExApiAdapter>();
        _factory = new EphemeralMongoTestFactory(
            fixture,
            "registeredupdategrant",
            Environments.Development,
            new Dictionary<string, string?>
            {
                ["DomainModel:ExpandEnabled"] = "true",
                ["DomainModel:DualWrite"] = "true",
                [FeatureFlags.InYearChangesEnabledKey] = "true",
                [FeatureFlags.InYearChanges2027FallbackEnabledKey] = "true",
            },
            configureWebHost: builder =>
                builder.ConfigureServices(services =>
                {
                    services.AddSingleton(caseWorking);
                    services.AddSingleton(reEx);
                    _legacyWrites.Wrap(services);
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

    private OverseasSiteVersionStore OverseasSites => _factory.Services.GetRequiredService<OverseasSiteVersionStore>();

    private async Task<RegistrationEntity> RegistrationWithOrsAsync(
        OverseasSiteStatus status = OverseasSiteStatus.Active
    )
    {
        var registration = await _factory
            .Services.GetRequiredService<RegistrationVersionStore>()
            .Versions.InsertAsync(
                new RegistrationEntity
                {
                    OrganisationId = ObjectId.GenerateNewId(),
                    ReExRegistrationId = ReExRegistrationId,
                    RegistrationNumber = "R26EX0500210001PL",
                    Status = RegistrationStatus.Approved,
                    WasteProcessingType = WasteProcessingKind.Exporter,
                    Material = MaterialType.Plastic,
                },
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );
        var ors = new OverseasSiteEntity
        {
            RegistrationId = registration.EntityId,
            OrsId = OrsId,
            SiteName = "Porto Plastics",
            Address = new PostalAddress { Line1 = "1 Rua", TownOrCity = "Porto", Country = "Portugal" },
            FormattedAddress = "1 Rua, Porto, Portugal",
            Country = "Portugal",
            IsEu = true,
            IsOecd = true,
            Coordinates = "41.1579, -8.6291",
            Contact = new ContactPerson { FullName = "Rui Costa", Email = "rui@example.com", Phone = "+351 1" },
            OperationCodes = ["R3"],
            Status = status,
        };
        ors.RecordFirstApproval(FirstApproved, FirstApprovalSource.RegisteredByChangeRequest);
        await OverseasSites.Versions.InsertAsync(
            ors,
            new ChangeInfo { Reason = ChangeReason.ReExImport },
            cancellationToken: Ct
        );
        return registration;
    }

    private async Task<AccreditationApplicationModel> AccreditationAsync(bool selected = false)
    {
        var created = (
            await Applications.CreateAsync(
                new AccreditationApplicationModel
                {
                    Id = ObjectId.GenerateNewId(),
                    OrganisationId = OrganisationId,
                    OrganisationName = "Acme Recycling Ltd",
                    RegistrationId = ReExRegistrationId,
                    IsExporter = true,
                    WasteProcessingType = "exporter",
                    Nation = Nation.England,
                    MaterialType = MaterialType.Plastic,
                    Year = 2026,
                    ApplicationStatus = ApplicationStatus.Approved,
                    RegistrationReference = "R26EX0500210001PL",
                    AccreditationReference = "A26EX0500210001PL",
                    OverseasSites = new AccreditationApplicationOverseasSites
                    {
                        Sites =
                        [
                            new OverseasSiteModel
                            {
                                SiteId = 1,
                                OrsId = OrsId,
                                SiteName = "Porto Plastics",
                                AddressLine1 = "1 Rua",
                                TownOrCity = "Porto",
                                Country = "Portugal",
                                Coordinates = "41.1579, -8.6291",
                                ContactName = "Rui Costa",
                                ContactEmail = "rui@example.com",
                                ContactPhone = "+351 1",
                                OperationCodes = ["R3"],
                                ValidFrom = "2026-01-01T00:00:00.000Z",
                                Selected = selected,
                            },
                        ],
                    },
                }
            )
        )!;
        var migrated = await _factory
            .Services.GetRequiredService<IDualWriteUnitOfWork>()
            .RunAsync("Test", created.Id.ToString()!, (_, _) => Task.FromResult(Results.Ok()), Ct);
        Assert.IsAssignableFrom<IStatusCodeHttpResult>(migrated);
        return created;
    }

    // The update as submitted: no accreditation on the item or the request, the ORS renamed and moved to Spain.
    private async Task SubmittedUpdateAsync(Action<AccreditationChangeRequest>? alter = null)
    {
        var before = new OverseasSiteDetails
        {
            SiteName = "Porto Plastics",
            AddressLine1 = "1 Rua",
            TownOrCity = "Porto",
            Country = "Portugal",
            Coordinates = "41.1579, -8.6291",
            ContactName = "Rui Costa",
            ContactEmail = "rui@example.com",
            ContactPhone = "+351 1",
            OperationCodes = ["R3"],
        };
        var request = new AccreditationChangeRequest
            {
                OrganisationId = OrganisationId,
                RegistrationId = ReExRegistrationId,
                MaterialType = MaterialType.Plastic,
                Year = 2026,
                Status = ChangeRequestStatus.Submitted,
                SubmittedAt = SubmittedAt,
                ChargePence = 0,
                Sites =
                [
                    new ChangeRequestSite
                    {
                        ChangeType = AccreditationChangeRequest.UpdateOverseasSiteChangeType,
                        SiteId = 5,
                        OrsId = OrsId,
                        SiteName = "Porto Plastics",
                        Selected = false,
                        ChargePence = 0,
                        Status = ChangeItemStatus.DulyMade,
                        CaseManagementWorkItemId = _workItemId,
                        CaseManagementStatusUpdatedAt = Watermark,
                        Previous = before,
                        Proposed = before with
                        {
                            SiteName = "Madrid Plastics",
                            Country = "Spain",
                            StateOrRegion = "Madrid",
                            Postcode = "28001",
                            OperationCodes = ["R3", "R4"],
                        },
                    },
                ],
            };
        alter?.Invoke(request);
        Assert.True(await Requests.InsertAsync(request, Ct));
    }

    private Task<HttpResponseMessage> ApproveAsync(DateTime occurredAt) =>
        _client.PostAsJsonAsync(
            $"/api/v1/accreditation-changes/case-management/{_workItemId}/status",
            new
            {
                toStateId = "approved",
                toStateDisplayName = "approved",
                actionId = "approved",
                actionDisplayName = "approved",
                occurredAt,
                effectiveDate = ApprovalDate,
            },
            Ct
        );

    private Task<List<OverseasSiteEntity>> VersionsAsync(ObjectId entityId) =>
        OverseasSites.Versions.GetVersionsAsync(entityId, cancellationToken: Ct);

    [Fact]
    public async Task Approved_WritesANewOrsVersionWhenRecorded_AndKeepsItRegistered()
    {
        var registration = await RegistrationWithOrsAsync();
        await SubmittedUpdateAsync();

        var approving = DateTime.UtcNow.AddSeconds(-1);

        var response = await ApproveAsync(Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var current = Assert.Single(await OverseasSites.FindActiveByRegistrationAsync(registration.EntityId, Ct));
        Assert.Equal("Madrid Plastics", current.SiteName);
        Assert.Equal("Spain", current.Country);
        Assert.Equal("Spain", current.Address!.Country);
        Assert.Equal("Madrid", current.Address.Region);
        Assert.Equal("28001", current.Address.Postcode);
        Assert.Equal(["R3", "R4"], current.OperationCodes);
        Assert.Equal(OverseasSiteStatus.Active, current.Status);
        Assert.Equal(FirstApproved, current.FirstApprovedAt);
        Assert.Equal(ChangeReason.ChangeRequestGranted, current.LastChange.Reason);

        var versions = await VersionsAsync(current.EntityId);
        Assert.Equal(2, versions.Count);
        Assert.Equal("Porto Plastics", versions[0].SiteName);
        // Recorded time, not the approval date, which the item keeps.
        Assert.InRange(versions[1].ValidFrom, approving, DateTime.UtcNow.AddSeconds(1));
        Assert.Equal(versions[1].ValidFrom, versions[0].ValidTo);
        Assert.Equal(ValidFrom, (await ItemAsync()).ValidFrom);
    }

    private async Task<ChangeRequestSite> ItemAsync() =>
        (await Requests.ListForRegistrationAsync(OrganisationId, ReExRegistrationId, MaterialType.Plastic, Ct))
            .Single()
            .Sites.Single();

    private async Task AssertNothingWrittenAsync(RegistrationEntity registration)
    {
        var ors = Assert.Single(await OverseasSites.FindActiveByRegistrationAsync(registration.EntityId, Ct));
        Assert.Equal("Porto Plastics", ors.SiteName);
        Assert.Single(await VersionsAsync(ors.EntityId));
        Assert.Equal(ChangeItemStatus.DulyMade, (await ItemAsync()).Status);
    }

    [Theory]
    [InlineData("SubmittedAt")]
    [InlineData("OrsId")]
    [InlineData("RegistrationId")]
    public async Task Approved_OfARequestMissingWhatTheGrantNeeds_IsRefused(string missing)
    {
        var registration = await RegistrationWithOrsAsync();
        await SubmittedUpdateAsync(request =>
        {
            if (missing == "SubmittedAt")
                request.SubmittedAt = null;
            if (missing == "OrsId")
                request.Sites[0].OrsId = null;
            if (missing == "RegistrationId")
                request.RegistrationId = null;
        });

        var response = await ApproveAsync(Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var ors = Assert.Single(await OverseasSites.FindActiveByRegistrationAsync(registration.EntityId, Ct));
        Assert.Single(await VersionsAsync(ors.EntityId));
    }

    [Fact]
    public async Task Approved_WhenTheOrsIsNotActive_IsRefused()
    {
        var registration = await RegistrationWithOrsAsync(OverseasSiteStatus.Discarded);
        await SubmittedUpdateAsync();

        var response = await ApproveAsync(Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(await OverseasSites.FindActiveByRegistrationAsync(registration.EntityId, Ct));
        Assert.Equal(ChangeItemStatus.DulyMade, (await ItemAsync()).Status);
    }

    [Fact]
    public async Task Approved_WhenTheAccreditationSiteIsNowSelected_IsRefused()
    {
        var registration = await RegistrationWithOrsAsync();
        await AccreditationAsync(selected: true);
        await SubmittedUpdateAsync();
        var ors = Assert.Single(await OverseasSites.FindActiveByRegistrationAsync(registration.EntityId, Ct));
        var versions = (await VersionsAsync(ors.EntityId)).Count;

        var response = await ApproveAsync(Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(versions, (await VersionsAsync(ors.EntityId)).Count);
        Assert.Equal(ChangeItemStatus.DulyMade, (await ItemAsync()).Status);
    }

    [Fact]
    public async Task Approved_WhenTheAccreditationWriteConflicts_WritesNothing()
    {
        var registration = await RegistrationWithOrsAsync();
        await AccreditationAsync();
        await SubmittedUpdateAsync();
        var ors = Assert.Single(await OverseasSites.FindActiveByRegistrationAsync(registration.EntityId, Ct));
        var versions = (await VersionsAsync(ors.EntityId)).Count;
        _legacyWrites.Conflict = true;

        var response = await ApproveAsync(Watermark.AddMinutes(5));

        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(versions, (await VersionsAsync(ors.EntityId)).Count);
        Assert.Equal(ChangeItemStatus.DulyMade, (await ItemAsync()).Status);
    }

    [Fact]
    public async Task Approved_WithNoProposedRecyclingOperations_FailsAndKeepsTheOrss()
    {
        var registration = await RegistrationWithOrsAsync();
        await SubmittedUpdateAsync(request =>
            request.Sites[0].Proposed = request.Sites[0].Proposed! with { OperationCodes = null }
        );

        // The in-memory server hands an unhandled exception back to the caller.
        var failure = await Record.ExceptionAsync(async () =>
            (await ApproveAsync(Watermark.AddMinutes(5))).EnsureSuccessStatusCode()
        );

        Assert.NotNull(failure);
        await AssertNothingWrittenAsync(registration);
    }

    [Fact]
    public async Task Approved_Replayed_WritesNoMoreVersions()
    {
        var registration = await RegistrationWithOrsAsync();
        await SubmittedUpdateAsync();
        await ApproveAsync(Watermark.AddMinutes(5));
        var entityId = (await OverseasSites.FindActiveByRegistrationAsync(registration.EntityId, Ct)).Single().EntityId;

        // The item is reset as if its own write was lost, so the grant runs again over what it already wrote.
        var request = (await Requests.GetByCaseManagementWorkItemIdAsync(_workItemId, Ct))!;
        request.Sites[0].Status = ChangeItemStatus.DulyMade;
        request.Sites[0].CaseManagementStatusUpdatedAt = Watermark;
        Assert.True(await Requests.UpdateAsync(request, Ct));
        var response = await ApproveAsync(Watermark.AddMinutes(10));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, (await VersionsAsync(entityId)).Count);
    }

    [Fact]
    public async Task Approved_OnAnAccreditedOperatorsRegistration_AlsoUpdatesTheUnselectedAccreditationSite()
    {
        var registration = await RegistrationWithOrsAsync();
        var application = await AccreditationAsync();
        await SubmittedUpdateAsync();

        var response = await ApproveAsync(Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var site = Assert.Single(
            (await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!))!.OverseasSites!.Sites
        );
        Assert.False(site.Selected);
        Assert.Equal("Madrid Plastics", site.SiteName);
        Assert.Equal("Spain", site.Country);
        Assert.Equal("Madrid", site.StateOrRegion);
        Assert.Equal(["R3", "R4"], site.OperationCodes);
        Assert.Equal("2026-01-01T00:00:00.000Z", site.ValidFrom);
        Assert.Equal(
            "Madrid Plastics",
            Assert.Single(await OverseasSites.FindActiveByRegistrationAsync(registration.EntityId, Ct)).SiteName
        );
    }

    // The legacy store, with writes that can be made to lose the optimistic-concurrency race.
    internal sealed class LegacyWrites
    {
        public bool Conflict { get; set; }

        public void Wrap(IServiceCollection services)
        {
            var real = services.Last(d => d.ServiceType == typeof(IAccreditationApplicationPersistence));
            services.Remove(real);
            services.AddSingleton(provider =>
            {
                var inner = (IAccreditationApplicationPersistence)(
                    real.ImplementationInstance
                    ?? real.ImplementationFactory?.Invoke(provider)
                    ?? ActivatorUtilities.CreateInstance(provider, real.ImplementationType!)
                );
                var proxy = DispatchProxy.Create<IAccreditationApplicationPersistence, Proxy>();
                ((Proxy)(object)proxy).Setup(inner, this);
                return proxy;
            });
        }

        public class Proxy : DispatchProxy
        {
            private IAccreditationApplicationPersistence _inner = null!;
            private LegacyWrites _writes = null!;

            public void Setup(IAccreditationApplicationPersistence inner, LegacyWrites writes) =>
                (_inner, _writes) = (inner, writes);

            protected override object? Invoke(MethodInfo? method, object?[]? args) =>
                _writes.Conflict && method!.Name == nameof(IAccreditationApplicationPersistence.UpdateAsync)
                    ? Task.FromResult<AccreditationApplicationModel?>(null)
                    : method!.Invoke(_inner, args);
        }
    }
}
