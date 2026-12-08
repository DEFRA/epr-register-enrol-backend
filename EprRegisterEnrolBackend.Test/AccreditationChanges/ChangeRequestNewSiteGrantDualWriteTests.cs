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
using EprRegisterEnrolBackend.DomainModel.ReadModel;
using EprRegisterEnrolBackend.DomainModel.Reconciliation;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Utils.Mongo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

/// <summary>
/// RA-659 task 007: Case Management's status pushes for a new registered ORS (add-new-overseas-site), over HTTP against
/// a real replica set with dual-write on. An approval with the grant date adds the site to the registration as an
/// Active registered ORS valid from that date with no valid-to date: in the domain model, and in legacy on the
/// registration's current Approved accreditation application when it has one. A refusal adds nothing, and the ORS id
/// stays the item's. Prior art: ChangeRequestGrantDualWriteTests.
/// </summary>
public sealed class ChangeRequestNewSiteGrantDualWriteTests : IAsyncDisposable
{
    private const string OrganisationId = "6512a0f0c0ffee0000000011";
    private const string ReExRegistrationId = "6512a0f0c0ffee0000000012";
    private const string NewOrsId = "017";
    private static readonly DateTime SubmittedAt = new(2026, 4, 30, 9, 15, 0, DateTimeKind.Utc);
    private static readonly DateTime Watermark = new(2026, 5, 1, 9, 0, 0, DateTimeKind.Utc);

    // The grant date: the UK date the caseworker confirmed contact after approving.
    private static readonly DateOnly GrantDate = new(2026, 5, 20);
    private static readonly DateTime ValidFrom = new(2026, 5, 20, 0, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;
    private readonly Guid _workItemId = Guid.NewGuid();

    public ChangeRequestNewSiteGrantDualWriteTests(MongoIntegrationFixture fixture)
    {
        var caseWorking = Substitute.For<ICaseWorkingApiAdapter>();
        var reEx = Substitute.For<IReExApiAdapter>();
        _factory = new EphemeralMongoTestFactory(
            fixture,
            "newsitegrant",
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

    // --- fixtures -------------------------------------------------------------------------------------------------

    private IAccreditationApplicationPersistence Applications =>
        _factory.Services.GetRequiredService<IAccreditationApplicationPersistence>();

    private IChangeRequestPersistence Requests => _factory.Services.GetRequiredService<IChangeRequestPersistence>();

    private ApplicationGroupStores Stores => _factory.Services.GetRequiredService<ApplicationGroupStores>();

    // A registration-only operator's registration, which is in the domain model only.
    private async Task<RegistrationEntity> RegistrationAsync() =>
        await _factory
            .Services.GetRequiredService<RegistrationVersionStore>()
            .Versions.InsertAsync(
                new RegistrationEntity
                {
                    OrganisationId = ObjectId.GenerateNewId(),
                    ReExRegistrationId = ReExRegistrationId,
                    RegistrationNumber = "R26EX0500110001PL",
                    Status = RegistrationStatus.Approved,
                    WasteProcessingType = WasteProcessingKind.Exporter,
                    Material = MaterialType.Plastic,
                },
                new ChangeInfo { Reason = ChangeReason.ReExImport },
                cancellationToken: Ct
            );

    // An accredited operator's accreditation (by default the grant year's), with one approved and one registered ORS,
    // migrated into the model as any earlier write would.
    private async Task<AccreditationApplicationModel> AccreditationAsync(int year = 2026)
    {
        var suffix = year % 100;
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
                    Year = year,
                    ApplicationStatus = ApplicationStatus.Approved,
                    RegistrationReference = $"R{suffix}EX0500110001PL",
                    AccreditationReference = $"A{suffix}EX0500110001PL",
                    OverseasSites = new AccreditationApplicationOverseasSites
                    {
                        Sites = [Site(1, "001", selected: true), Site(2, "002", selected: false)],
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

    private static OverseasSiteModel Site(int siteId, string orsId, bool selected) =>
        new()
        {
            SiteId = siteId,
            OrsId = orsId,
            SiteName = $"Site {orsId}",
            AddressLine1 = "1 Rue",
            TownOrCity = "Paris",
            Country = "France",
            ContactName = "Contact",
            ContactEmail = "contact@example.com",
            OperationCodes = ["R3"],
            Code1 = "A1181",
            RepatriatedLoads = "Returned.",
            Selected = selected,
        };

    // The new ORS as submitted: numbered at submission, keyed in its draft by a negative site id, and duly made.
    private async Task SubmittedNewSiteAsync(string orsId = NewOrsId)
    {
        var inserted = await Requests.InsertAsync(
            new AccreditationChangeRequest
            {
                OrganisationId = OrganisationId,
                ApplicationId = null,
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
                        ChangeType = AccreditationChangeRequest.AddNewOverseasSiteChangeType,
                        SiteId = -1,
                        OrsId = orsId,
                        SiteName = "Lisbon Plastics",
                        Selected = false,
                        ChargePence = 0,
                        Status = ChangeItemStatus.DulyMade,
                        CaseManagementWorkItemId = _workItemId,
                        CaseManagementStatusUpdatedAt = Watermark,
                        Answers = new ChangeRequestSiteAnswers
                        {
                            SiteName = "Lisbon Plastics",
                            AddressLine1 = "1 Rua Nova",
                            AddressLine2 = "Bloco B",
                            TownOrCity = "Lisbon",
                            Country = "Portugal",
                            Coordinates = "38.7223, -9.1393",
                            ContactName = "Ana Silva",
                            ContactEmail = "ana@example.com",
                            ContactPhone = "+351 2",
                            OperationCodes = ["R3"],
                        },
                    },
                ],
            },
            Ct
        );
        Assert.True(inserted);
    }

    private Task<HttpResponseMessage> PushAsync(
        string toStateId,
        DateTime occurredAt,
        bool withEffectiveDate = true,
        DateOnly? effectiveDate = null,
        HttpClient? client = null
    ) =>
        (client ?? _client).PostAsJsonAsync(
            $"/api/v1/accreditation-changes/case-management/{_workItemId}/status",
            new
            {
                toStateId,
                toStateDisplayName = toStateId,
                actionId = toStateId,
                actionDisplayName = toStateId,
                occurredAt,
                effectiveDate = toStateId == "approved" && withEffectiveDate ? effectiveDate ?? GrantDate : (DateOnly?)null,
            },
            Ct
        );

    private async Task<ChangeRequestSite> ItemAsync() =>
        (await Requests.GetByCaseManagementWorkItemIdAsync(_workItemId, Ct))!.Sites.Single();

    private async Task<List<OverseasSiteEntity>> OrssAsync(string orsId) =>
        await Stores.OverseasSites.Versions.FindAllCurrentAsync(
            Builders<OverseasSiteEntity>.Filter.Eq(s => s.OrsId, orsId),
            cancellationToken: Ct
        );

    private async Task<List<OverseasSiteModel>> LegacySitesAsync(AccreditationApplicationModel application) =>
        (await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!))!.OverseasSites!.Sites;

    private async Task<IReadOnlyDictionary<string, long>> ReconciliationDifferencesAsync()
    {
        var report = await new ApplicationReconciler(
            _factory.Services.GetRequiredService<IMongoDbClientFactory>(),
            Applications,
            new ApplicationReadModel(Stores),
            Stores.Conflicts,
            TimeProvider.System
        ).RunAsync(Ct);
        Assert.Equal(0, report.NotMigrated + report.Unreadable + report.AcceptedConflicts);
        var modelOnly = report.ModelOnlyByField.Select(f => KeyValuePair.Create($"modelOnly:{f.Key}", f.Value));
        return report.DifferencesByField.Concat(modelOnly).ToDictionary();
    }

    private static void AssertRegisteredFromTheGrantDate(OverseasSiteEntity ors, RegistrationEntity? registration)
    {
        Assert.Equal(OverseasSiteStatus.Active, ors.Status);
        Assert.Equal(SiteOrigin.Operator, ors.Origin);
        if (registration is not null)
            Assert.Equal(registration.EntityId, ors.RegistrationId);
        Assert.Equal("Lisbon Plastics", ors.SiteName);
        Assert.Equal("1 Rua Nova", ors.Address!.Line1);
        Assert.Equal("Bloco B", ors.Address.Line2);
        Assert.Equal("Lisbon", ors.Address.TownOrCity);
        Assert.Equal("Portugal", ors.Country);
        Assert.True(ors.IsEu);
        Assert.True(ors.IsOecd);
        Assert.Equal("38.7223, -9.1393", ors.Coordinates);
        Assert.Equal("Ana Silva", ors.Contact!.FullName);
        Assert.Equal("ana@example.com", ors.Contact.Email);
        Assert.Equal(["R3"], ors.OperationCodes);
        Assert.Equal(ValidFrom, ors.FirstApprovedAt);
        Assert.Equal(FirstApprovalSource.RegisteredByChangeRequest, ors.FirstApprovalSource);
        Assert.Equal(ChangeReason.ChangeRequestGranted, ors.LastChange.Reason);
    }

    // --- tests ----------------------------------------------------------------------------------------------------

    // A registration-only operator: the ORS joins the registration in the model, the only place its ORSs are.
    [Fact]
    public async Task Approved_RegistrationOnly_AddsAnActiveRegisteredOrsFromTheGrantDate()
    {
        var registration = await RegistrationAsync();
        await SubmittedNewSiteAsync();
        var occurredAt = Watermark.AddMinutes(5);

        var response = await PushAsync("approved", occurredAt);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.Approved, item.Status);
        Assert.Equal(ValidFrom, item.ValidFrom);
        Assert.Equal(occurredAt, item.CaseManagementStatusUpdatedAt);
        AssertRegisteredFromTheGrantDate(Assert.Single(await OrssAsync(NewOrsId)), registration);

        // Served as a Registered site of the registration, valid from the grant date with no valid-to date.
        var site = Assert.Single(
            RegisteredSiteMapper.ToSites(
                await _factory
                    .Services.GetRequiredService<OverseasSiteVersionStore>()
                    .FindActiveByRegistrationAsync(registration.EntityId, Ct)
            )
        );
        Assert.Equal(NewOrsId, site.OrsId);
        Assert.Equal(17, site.SiteId);
        Assert.False(site.Selected);
        Assert.Equal(SiteApprovalDate.Format(ValidFrom), site.ValidFrom);
    }

    // An accredited operator: also an unselected site on the current accreditation, which its manage page lists, valid
    // from the grant date. The unit of work's sync links it to the new ORS, so legacy and the model agree.
    [Fact]
    public async Task Approved_AccreditedOperator_AlsoAddsAnUnselectedSiteToTheCurrentAccreditation()
    {
        var application = await AccreditationAsync();
        await SubmittedNewSiteAsync();

        var response = await PushAsync("approved", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ChangeItemStatus.Approved, (await ItemAsync()).Status);
        var ors = Assert.Single(await OrssAsync(NewOrsId));
        AssertRegisteredFromTheGrantDate(ors, null);

        var sites = await LegacySitesAsync(application);
        Assert.Equal(["001", "002", NewOrsId], sites.Select(s => s.OrsId));
        var site = sites.Single(s => s.OrsId == NewOrsId);
        Assert.Equal(3, site.SiteId);
        Assert.False(site.Selected);
        Assert.False(site.IsNewSite);
        Assert.Equal(SiteApprovalDate.Format(ValidFrom), site.ValidFrom);
        Assert.Equal("Lisbon Plastics", site.SiteName);
        Assert.Equal("1 Rua Nova, Lisbon, Portugal", site.SiteAddress);

        var entry = (
            await Stores.Applications.Versions.FindCurrentAsync(
                Builders<ApplicationEntity>.Filter.Eq(a => a.EntityId, application.Id!.Value),
                cancellationToken: Ct
            )
        )!
            .AsAccreditation()
            .ApplicationOverseasSites.Single(e => e.OverseasSiteId == ors.EntityId);
        Assert.False(entry.Selected);
        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    // A test environment whose accreditations are all for 2027 sets the current year override to 2027, so a 2026 grant
    // adds the site to the 2027 accreditation the /manage pages show.
    private static IConfiguration WithOverride(string? year) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [FeatureFlags.CurrentYearOverrideKey] = year })
            .Build();

    private static readonly FakeTimeProvider Clock2026 = new(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));

    private Task<AccreditationApplicationModel?> GrantAccreditationAsync(
        string? overrideYear,
        TimeProvider? clock = null
    ) =>
        ChangeRequestNewSiteGrant.AccreditationAsync(
            Applications,
            WithOverride(overrideYear),
            clock ?? Clock2026,
            new AccreditationChangeRequest
            {
                OrganisationId = OrganisationId,
                RegistrationId = ReExRegistrationId,
                MaterialType = MaterialType.Plastic,
                Year = 2026,
            },
            ValidFrom,
            session: null
        );

    [Fact]
    public async Task GrantAccreditation_In2026WithA2027Override_IsThe2027Accreditation()
    {
        await AccreditationAsync(2026);
        var application2027 = await AccreditationAsync(2027);

        var found = await GrantAccreditationAsync("2027");

        Assert.Equal(application2027.ApplicationId, found?.ApplicationId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    // The override only moves the year forward.
    [InlineData("2025")]
    public async Task GrantAccreditation_In2026WithoutA2027Override_IgnoresThe2027Accreditation(string? overrideYear)
    {
        await AccreditationAsync(2027);

        Assert.Null(await GrantAccreditationAsync(overrideYear));
    }

    // Once the real year reaches the override it does nothing: a late-2026 grant date is 2026 again.
    [Fact]
    public async Task GrantAccreditation_In2027WithA2027Override_IsThe2026AccreditationForA2026Date()
    {
        var application2026 = await AccreditationAsync(2026);
        await AccreditationAsync(2027);
        var clock2027 = new FakeTimeProvider(new DateTimeOffset(2027, 1, 5, 12, 0, 0, TimeSpan.Zero));

        var found = await GrantAccreditationAsync("2027", clock2027);

        Assert.Equal(application2026.ApplicationId, found?.ApplicationId);
    }

    // The app over the same database with the override set to 2027 and its clock pinned in 2026, so the override counts.
    private WebApplicationFactory<Program> WithOverride2027() =>
        _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?> { [FeatureFlags.CurrentYearOverrideKey] = "2027" }
                    )
            );
            builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(Clock2026));
        });

    // End to end: an approved push for a 2026 grant date adds the site to the 2027 accreditation, the only one there is.
    [Fact]
    public async Task Approved_In2026WithA2027Override_AddsTheSiteToThe2027Accreditation()
    {
        var application2027 = await AccreditationAsync(2027);
        await SubmittedNewSiteAsync();
        using var overridden = WithOverride2027();
        using var client = overridden.CreateClient();

        var response = await PushAsync("approved", Watermark.AddMinutes(5), client: client);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ChangeItemStatus.Approved, (await ItemAsync()).Status);
        Assert.Single(await OrssAsync(NewOrsId));
        var site = Assert.Single(await LegacySitesAsync(application2027), s => s.OrsId == NewOrsId);
        Assert.False(site.Selected);
        Assert.Equal(SiteApprovalDate.Format(ValidFrom), site.ValidFrom);
    }

    // With both years' accreditations the 2027 one is updated and the 2026 one is left alone.
    [Fact]
    public async Task Approved_In2026WithA2027Override_PrefersThe2027AccreditationToThe2026One()
    {
        var application2026 = await AccreditationAsync(2026);
        var application2027 = await AccreditationAsync(2027);
        await SubmittedNewSiteAsync();
        using var overridden = WithOverride2027();
        using var client = overridden.CreateClient();

        var response = await PushAsync("approved", Watermark.AddMinutes(5), client: client);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(await LegacySitesAsync(application2027), s => s.OrsId == NewOrsId);
        Assert.DoesNotContain(await LegacySitesAsync(application2026), s => s.OrsId == NewOrsId);
    }

    // AC: an approval without a date is still rejected, and nothing is written.
    [Fact]
    public async Task Approved_WithoutAGrantDate_Returns400AndWritesNothing()
    {
        await RegistrationAsync();
        await SubmittedNewSiteAsync();

        var response = await PushAsync("approved", Watermark.AddMinutes(5), withEffectiveDate: false);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.DulyMade, item.Status);
        Assert.Null(item.ValidFrom);
        Assert.Empty(await OrssAsync(NewOrsId));
    }

    // Case Management's confirm-contact retry: accepted, and nothing is written twice.
    [Fact]
    public async Task Approved_Retried_IsIdempotent()
    {
        var application = await AccreditationAsync();
        await SubmittedNewSiteAsync();
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", Watermark.AddMinutes(5))).StatusCode);
        var granted = Assert.Single(await OrssAsync(NewOrsId));

        var retried = await PushAsync("approved", Watermark.AddMinutes(10));

        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        var ors = Assert.Single(await OrssAsync(NewOrsId));
        Assert.Equal(granted.Version, ors.Version);
        Assert.Single(await LegacySitesAsync(application), s => s.OrsId == NewOrsId);
        Assert.Equal(ValidFrom, (await ItemAsync()).ValidFrom);
    }

    // RA-659: Case Management dates a new ORS's grant from its confirm contact, so a retry on a later day names a later
    // date. It is accepted as the retry it is: the ORS stays registered from the first date and nothing is granted again.
    [Fact]
    public async Task Approved_RetriedOnALaterDayWithAnotherDate_IsIdempotentAndKeepsTheGrantDate()
    {
        var application = await AccreditationAsync();
        await SubmittedNewSiteAsync();
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", Watermark.AddMinutes(5))).StatusCode);
        var granted = Assert.Single(await OrssAsync(NewOrsId));

        var retried = await PushAsync("approved", Watermark.AddDays(1), effectiveDate: GrantDate.AddDays(1));

        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        var ors = Assert.Single(await OrssAsync(NewOrsId));
        Assert.Equal(granted.Version, ors.Version);
        Assert.Equal(ValidFrom, ors.FirstApprovedAt);
        Assert.Single(await LegacySitesAsync(application), s => s.OrsId == NewOrsId);
        var item = await ItemAsync();
        Assert.Equal(ValidFrom, item.ValidFrom);
        Assert.Equal(Watermark.AddMinutes(5), item.CaseManagementStatusUpdatedAt);
    }

    // A refusal adds nothing anywhere; the item keeps its ORS id, which is used up (task 005 never gives it again).
    [Fact]
    public async Task Rejected_MarksTheItemRefusedAndAddsNothing()
    {
        var application = await AccreditationAsync();
        await SubmittedNewSiteAsync();

        var response = await PushAsync("rejected", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.Rejected, item.Status);
        Assert.Equal(NewOrsId, item.OrsId);
        Assert.Null(item.ValidFrom);
        Assert.Empty(await OrssAsync(NewOrsId));
        Assert.DoesNotContain(await LegacySitesAsync(application), s => s.OrsId == NewOrsId);
    }

    // An ORS id the registration already has another way is never overwritten: a 409, with nothing written.
    [Fact]
    public async Task Approved_OrsIdAlreadyOnTheRegistration_Returns409AndWritesNothing()
    {
        var application = await AccreditationAsync();
        await SubmittedNewSiteAsync(orsId: "002");

        var response = await PushAsync("approved", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.DulyMade, item.Status);
        Assert.Null(item.ValidFrom);
        var ors = Assert.Single(await OrssAsync("002"));
        Assert.Null(ors.FirstApprovedAt);
        Assert.Equal(["001", "002"], (await LegacySitesAsync(application)).Select(s => s.OrsId));
    }
}
