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
                // On as on the test environments; it changes nothing while a 2026 accreditation exists.
                [FeatureFlags.InYearChanges2027FallbackEnabledKey] = "true",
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
                ChangeType = AccreditationChangeRequest.AddNewOverseasSiteChangeType,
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
                            BaselOecdCodes = ["B3011", "GC030"],
                            RejectedLoadsArrangements = "Returned to the UK by sea.",
                            ConditionsOfExport = false,
                        },
                        // RA-659 (user, 2026-12-03): a new ORS's interim sites.
                        InterimSiteChanges =
                        [
                            new InterimSiteChange
                            {
                                Action = InterimSiteChangeAction.Add,
                                Proposed = new InterimSiteDetails
                                {
                                    Country = "Spain",
                                    SiteName = "Vigo Transfer",
                                    AddressLine1 = "1 Quay",
                                    TownOrCity = "Vigo",
                                    StateOrRegion = "Galicia",
                                    ContactName = "Ana Ruiz",
                                    ContactEmail = "ana.ruiz@example.com",
                                    ContactPhone = "+34 1",
                                    OperationCodes = ["R13"],
                                },
                            },
                        ],
                    },
                ],
            },
            Ct
        );
        Assert.True(inserted);
    }

    private Task<HttpResponseMessage> PushAsync(string toStateId, DateTime occurredAt, bool withEffectiveDate = true) =>
        _client.PostAsJsonAsync(
            $"/api/v1/accreditation-changes/case-management/{_workItemId}/status",
            new
            {
                toStateId,
                toStateDisplayName = toStateId,
                actionId = toStateId,
                actionDisplayName = toStateId,
                occurredAt,
                effectiveDate = toStateId == "approved" && withEffectiveDate ? GrantDate : (DateOnly?)null,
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
        Assert.Equal(["B3011", "GC030"], ors.BaselOecdCodes);
        Assert.Equal("Returned to the UK by sea.", ors.RepatriatedLoads);
        Assert.False(ors.ConditionsOfExport);
        var interim = Assert.Single(ors.InterimSites);
        Assert.Equal(InterimSiteStatus.Active, interim.Status);
        Assert.Equal("Vigo Transfer", interim.SiteName);
        Assert.Equal("Galicia", interim.Address!.Region);
        Assert.Equal("Spain", interim.Address.Country);
        Assert.Equal("ana.ruiz@example.com", interim.Contact!.Email);
        Assert.Equal(["R13"], interim.OperationCodes);
        Assert.Matches("^[0-9]{3}$", interim.SiteNumber);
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
        Assert.Equal(("B3011", "GC030", (string?)null), (site.Code1, site.Code2, site.Code3));
        Assert.Equal("Returned to the UK by sea.", site.RepatriatedLoads);
        Assert.False(site.ConditionsOfExport);
        var legacyInterim = Assert.Single(site.InterimSites);
        Assert.Equal("Vigo Transfer", legacyInterim.SiteName);
        Assert.Equal(Assert.Single(ors.InterimSites).SiteNumber, legacyInterim.SiteNumber);
        Assert.Equal(legacyInterim.SiteNumber, (await ItemAsync()).InterimSiteChanges.Single().SiteNumber);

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

    // TEMPORARY, with the 2027 fallback (delete in January 2027): test environments have no 2026 accreditations, so
    // the /manage pages show the Approved 2027 one, and a 2026 grant adds the site to that one.
    [Fact]
    public async Task Approved_In2026_With2027FallbackAndNo2026Accreditation_AddsTheSiteToThe2027One()
    {
        var application2027 = await AccreditationAsync(2027);
        await SubmittedNewSiteAsync();

        var response = await PushAsync("approved", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sites = await LegacySitesAsync(application2027);
        Assert.Equal(["001", "002", NewOrsId], sites.Select(s => s.OrsId));
        Assert.False(sites.Single(s => s.OrsId == NewOrsId).Selected);
        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    [Fact]
    public async Task Approved_In2026_With2027Fallback_PrefersThe2026Accreditation()
    {
        var application2026 = await AccreditationAsync(2026);
        var application2027 = await AccreditationAsync(2027);
        await SubmittedNewSiteAsync();

        var response = await PushAsync("approved", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(NewOrsId, (await LegacySitesAsync(application2026)).Select(s => s.OrsId));
        Assert.DoesNotContain(NewOrsId, (await LegacySitesAsync(application2027)).Select(s => s.OrsId));
    }

    [Fact]
    public async Task GrantAccreditation_In2026WithoutThe2027Fallback_IgnoresThe2027Accreditation()
    {
        await AccreditationAsync(2027);
        var fallbackOff = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?> { [FeatureFlags.InYearChanges2027FallbackEnabledKey] = "false" }
            )
            .Build();
        var changeRequest = new AccreditationChangeRequest
        {
            OrganisationId = OrganisationId,
            RegistrationId = ReExRegistrationId,
            MaterialType = MaterialType.Plastic,
            Year = 2026,
            ChangeType = AccreditationChangeRequest.AddNewOverseasSiteChangeType,
        };

        var found = await ChangeRequestNewSiteGrant.AccreditationAsync(
            Applications,
            fallbackOff,
            changeRequest,
            ValidFrom,
            session: null
        );

        Assert.Null(found);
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
        Assert.Single(ors.InterimSites);
        Assert.Single(await LegacySitesAsync(application), s => s.OrsId == NewOrsId);
        Assert.Equal(ValidFrom, (await ItemAsync()).ValidFrom);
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
