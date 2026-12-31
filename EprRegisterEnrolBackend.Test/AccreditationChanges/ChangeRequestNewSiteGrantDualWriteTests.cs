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
    private async Task<AccreditationApplicationModel> AccreditationAsync(
        int year = 2026,
        Action<OverseasSiteModel>? arrangeApprovedSite = null
    )
    {
        var approvedSite = Site(1, "001", selected: true);
        arrangeApprovedSite?.Invoke(approvedSite);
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
                        Sites = [approvedSite, Site(2, "002", selected: false)],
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
    // RA-667: approvedOn makes it a New approved ORS: selected on that accreditation, with the accreditation answers
    // and BES evidence, and charged.
    private async Task SubmittedNewSiteAsync(
        string orsId = NewOrsId,
        AccreditationApplicationModel? approvedOn = null,
        params string[] interimSiteNames
    )
    {
        var approved = approvedOn is not null;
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
                        Selected = approved,
                        AccreditationApplicationId = approvedOn?.Id.ToString(),
                        ChargePence = approved ? 32800 : 0,
                        BesEvidence = approved ? NewApprovedOrsBesEvidence() : null,
                        InterimSiteChanges =
                        [
                            .. interimSiteNames.Select(name => new InterimSiteChange
                            {
                                Action = InterimSiteChangeAction.Add,
                                Proposed = new InterimSiteDetails
                                {
                                    Country = "Spain",
                                    SiteName = name,
                                    AddressLine1 = "1 Calle Mayor",
                                    TownOrCity = "Vigo",
                                    ContactName = "Luis Perez",
                                    ContactEmail = "luis@example.com",
                                    ContactPhone = "0123456789",
                                    OperationCodes = ["R3", "R13"],
                                },
                            }),
                        ],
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
                            BaselCodes = approved ? ["B3011", "A3210"] : null,
                            RejectedLoadsArrangements = approved ? "Shipped back to the UK." : null,
                            ConditionsOfExport = approved ? true : null,
                        },
                    },
                ],
            },
            Ct
        );
        Assert.True(inserted);
    }

    private static BesEvidenceModel NewApprovedOrsBesEvidence() =>
        new()
        {
            DoYouWantToUploadMoreEvidence = false,
            BesEvidenceUploads =
            [
                new BesEvidenceFileModel
                {
                    FileId = "bes-1",
                    Filename = "bes-1.pdf",
                    ContentType = "application/pdf",
                    ScanStatus = "Clean",
                    BesEvidenceValidFromDate = "2026-01-01",
                    BesEvidenceExpiryDate = "2027-01-01",
                    S3Key = "bes/bes-1",
                    S3Bucket = "bes-bucket",
                },
            ],
        };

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
            new ApplicationComparer(_factory.Services.GetRequiredService<IMongoDbClientFactory>(), _factory.Services.GetRequiredService<AccreditationApplicationPersistence>(), new ApplicationReadModel(Stores), Stores.Conflicts),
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

        // Served as a Registered site of the registration, with no validity dates: Valid from and Valid to apply only
        // to an ORS approved on an accreditation (bnb.22).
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
        Assert.Null(site.ValidFrom);
        Assert.Null(site.ValidTo);
    }

    // An accredited operator: also an unselected site on the current accreditation, which its manage page lists, with
    // no validity dates as it is registered only (bnb.22). The unit of work's sync links it to the new ORS, so legacy
    // and the model agree.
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
        Assert.Null(site.ValidFrom);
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
        Assert.Null(site.ValidFrom);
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

    // --- RA-667: a New approved ORS (selected) ---------------------------------------------------------------------

    // The regulator's Valid from date: earlier than the submission, as an in-year approval may be.
    private static readonly DateOnly EnteredValidFrom = new(2026, 3, 2);
    private static readonly DateTime ApprovedFrom = new(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc);

    private async Task<AccreditationEntity> AccreditationEntityAsync(AccreditationApplicationModel application) =>
        (
            await Stores.Accreditations.Versions.FindCurrentAsync(
                Builders<AccreditationEntity>.Filter.Eq(a => a.ApplicationId, application.Id),
                cancellationToken: Ct
            )
        )!;

    // AC: the grant registers the ORS and approves it on the accreditation, from the regulator's Valid from date with no
    // Valid to, with the accreditation answers and BES evidence, in legacy and the model alike.
    [Fact]
    public async Task Approved_NewApprovedOrs_RegistersAndApprovesItOnTheAccreditationFromTheEnteredDate()
    {
        var application = await AccreditationAsync();
        await SubmittedNewSiteAsync(approvedOn: application);

        var response = await PushAsync("approved", Watermark.AddMinutes(5), effectiveDate: EnteredValidFrom);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.Approved, item.Status);
        Assert.Equal(ApprovedFrom, item.ValidFrom);

        var site = (await LegacySitesAsync(application)).Single(s => s.OrsId == NewOrsId);
        Assert.Equal(3, site.SiteId);
        Assert.True(site.Selected);
        Assert.False(site.IsNewSite);
        Assert.Equal(SiteApprovalDate.Format(ApprovedFrom), site.ValidFrom);
        Assert.Null(site.ValidTo);
        Assert.Equal("B3011", site.Code1);
        Assert.Equal("A3210", site.Code2);
        Assert.Null(site.Code3);
        Assert.Equal("Shipped back to the UK.", site.RepatriatedLoads);
        Assert.True(site.ConditionsOfExport);
        Assert.Equal(["bes-1"], site.BesEvidence!.BesEvidenceUploads.Select(f => f.FileId));

        var ors = Assert.Single(await OrssAsync(NewOrsId));
        Assert.Equal(OverseasSiteStatus.Active, ors.Status);
        Assert.Equal("Lisbon Plastics", ors.SiteName);
        Assert.Equal(["B3011", "A3210"], ors.BaselOecdCodes);
        Assert.Equal("Shipped back to the UK.", ors.RepatriatedLoads);
        Assert.True(ors.ConditionsOfExport);
        Assert.Equal(ApprovedFrom, ors.FirstApprovedAt);

        var entry = (await AccreditationEntityAsync(application)).AccreditationOverseasSites.Single(e =>
            e.OverseasSiteId == ors.EntityId
        );
        Assert.Equal(ApprovedFrom, entry.AccreditedFrom);
        Assert.Equal("bes-1", Assert.Single(entry.BesEvidence).FileId);
        var applicationEntry = (
            await Stores.Applications.Versions.FindCurrentAsync(
                Builders<ApplicationEntity>.Filter.Eq(a => a.EntityId, application.Id!.Value),
                cancellationToken: Ct
            )
        )!
            .AsAccreditation()
            .ApplicationOverseasSites.Single(e => e.OverseasSiteId == ors.EntityId);
        Assert.True(applicationEntry.Selected);
        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    // Case Management's confirm-contact retry: accepted, and nothing is written twice.
    [Fact]
    public async Task Approved_NewApprovedOrs_Retried_IsIdempotent()
    {
        var application = await AccreditationAsync();
        await SubmittedNewSiteAsync(approvedOn: application);
        Assert.Equal(
            HttpStatusCode.OK,
            (await PushAsync("approved", Watermark.AddMinutes(5), effectiveDate: EnteredValidFrom)).StatusCode
        );
        var granted = Assert.Single(await OrssAsync(NewOrsId));
        var accreditation = await AccreditationEntityAsync(application);

        var retried = await PushAsync("approved", Watermark.AddMinutes(10), effectiveDate: EnteredValidFrom);

        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.Equal(granted.Version, Assert.Single(await OrssAsync(NewOrsId)).Version);
        Assert.Equal(accreditation.Version, (await AccreditationEntityAsync(application)).Version);
        Assert.Single(await LegacySitesAsync(application), s => s.OrsId == NewOrsId);
    }

    // RA-667 task 012: the grant numbers and creates the new approved ORS's interim sites, from the registration-wide
    // allocation, Active on the new ORS from the Valid from date, in legacy and the model alike. Each add records the
    // interim site it created.
    [Fact]
    public async Task Approved_NewApprovedOrsWithInterimSites_NumbersAndCreatesThem()
    {
        var application = await AccreditationAsync();
        await SubmittedNewSiteAsync(approvedOn: application, interimSiteNames: ["Vigo Depot", "Porto Depot"]);

        var response = await PushAsync("approved", Watermark.AddMinutes(5), effectiveDate: EnteredValidFrom);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sites = await LegacySitesAsync(application);
        var site = sites.Single(s => s.OrsId == NewOrsId);
        Assert.True(site.Selected);
        Assert.Equal(["Vigo Depot", "Porto Depot"], site.InterimSites.Select(i => i.SiteName));
        Assert.All(site.InterimSites, i =>
        {
            Assert.Matches("^[0-9]{3}$", i.SiteNumber);
            Assert.Null(i.RemovedAt);
            Assert.Equal(["R3", "R13"], i.OperationCodes);
        });
        Assert.Equal(2, site.InterimSites.Select(i => i.SiteNumber).Distinct().Count());
        var siteIds = sites.Select(s => s.SiteId).ToHashSet();
        Assert.All(site.InterimSites, i => Assert.DoesNotContain(i.SiteId, siteIds));

        var item = await ItemAsync();
        Assert.Equal(
            site.InterimSites.Select(i => (int?)i.SiteId),
            item.InterimSiteChanges.Select(c => c.InterimSiteId)
        );

        var ors = Assert.Single(await OrssAsync(NewOrsId));
        Assert.Equal(
            site.InterimSites.Select(i => i.SiteNumber).Order(),
            ors.InterimSites.Select(i => i.SiteNumber).Order()
        );
        Assert.All(ors.InterimSites, i =>
        {
            Assert.Equal(InterimSiteStatus.Active, i.Status);
            Assert.Null(i.RemovedAt);
        });
        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    // Case Management numbers the new ORS's interim sites on its case from the push's response, so a retried push,
    // which grants nothing, must answer the same numbers.
    [Fact]
    public async Task Approved_NewApprovedOrsWithInterimSites_ResponseNamesEachNumber_AndARepeatAnswersThemAgain()
    {
        var application = await AccreditationAsync();
        await SubmittedNewSiteAsync(approvedOn: application, interimSiteNames: ["Vigo Depot", "Porto Depot"]);

        var granted = await PushAsync("approved", Watermark.AddMinutes(5), effectiveDate: EnteredValidFrom);
        var repeated = await PushAsync("approved", Watermark.AddMinutes(10), effectiveDate: EnteredValidFrom);

        Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        var site = (await LegacySitesAsync(application)).Single(s => s.OrsId == NewOrsId);
        var item = await ItemAsync();
        var expected = item.InterimSiteChanges.ToDictionary(
            c => c.ChangeId,
            c => (string?)site.InterimSites.Single(i => i.SiteId == c.InterimSiteId).SiteNumber
        );
        Assert.Equal(expected, item.InterimSiteChanges.ToDictionary(c => c.ChangeId, c => c.InterimSiteNumber));
        Assert.Equal(expected, await InterimSiteNumbersAsync(granted));
        Assert.Equal(expected, await InterimSiteNumbersAsync(repeated));
    }

    private static async Task<Dictionary<Guid, string?>> InterimSiteNumbersAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
        return body.GetProperty("interimSiteChanges")
            .EnumerateArray()
            .ToDictionary(
                c => c.GetProperty("changeId").GetGuid(),
                c => c.GetProperty("interimSiteNumber").GetString()
            );
    }

    // RA-667 task 013: a new approved ORS answered a query: its corrected answers (its own details) and the answer to an
    // interim site it adds are what the grant creates.
    [Fact]
    public async Task Approved_NewApprovedOrsAfterAQueryResponse_IsGrantedWithTheCorrectedAnswers()
    {
        var application = await AccreditationAsync();
        await SubmittedNewSiteAsync(approvedOn: application, interimSiteNames: ["Vigo Depot"]);
        var request = (await Requests.GetByCaseManagementWorkItemIdAsync(_workItemId, Ct))!;
        var item = request.Sites.Single();
        item.SiteName = item.Answers.SiteName = "Lisbon Recycling";
        item.Answers.RejectedLoadsArrangements = "Returned by sea.";
        item.Answers.InterimSites.Add(
            new ChangeRequestInterimSiteAnswers { ChangeId = item.InterimSiteChanges[0].ChangeId, SiteName = "Vigo Hub" }
        );
        Assert.True(await Requests.UpdateAsync(request, Ct));

        var response = await PushAsync("approved", Watermark.AddMinutes(5), effectiveDate: EnteredValidFrom);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var site = (await LegacySitesAsync(application)).Single(s => s.OrsId == NewOrsId);
        Assert.Equal("Lisbon Recycling", site.SiteName);
        Assert.Equal("Returned by sea.", site.RepatriatedLoads);
        Assert.Equal(["Vigo Hub"], site.InterimSites.Select(i => i.SiteName));
        var ors = Assert.Single(await OrssAsync(NewOrsId));
        Assert.Equal("Lisbon Recycling", ors.SiteName);
        Assert.Equal(["Vigo Hub"], ors.InterimSites.Select(i => i.SiteName));
    }

    // AC: a refusal adds nothing, neither the registration nor the accreditation.
    [Fact]
    public async Task Rejected_NewApprovedOrs_AddsNothing()
    {
        var application = await AccreditationAsync();
        await SubmittedNewSiteAsync(approvedOn: application);

        var response = await PushAsync("rejected", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ChangeItemStatus.Rejected, (await ItemAsync()).Status);
        Assert.Empty(await OrssAsync(NewOrsId));
        Assert.DoesNotContain(await LegacySitesAsync(application), s => s.OrsId == NewOrsId);
        Assert.DoesNotContain(
            (await AccreditationEntityAsync(application)).AccreditationOverseasSites,
            e => e.OrsId == NewOrsId
        );
    }

    // Nothing of a refused New approved ORS grant is anywhere: the item is still being assessed, and no ORS, legacy
    // site, Accreditation entry or interim site was written.
    private async Task AssertNewApprovedOrsNotGrantedAsync(
        AccreditationApplicationModel application,
        AccreditationEntity accreditationBefore,
        IReadOnlyCollection<string> interimSiteNumbersBefore
    )
    {
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.DulyMade, item.Status);
        Assert.Null(item.ValidFrom);
        Assert.All(item.InterimSiteChanges, c => Assert.Null(c.InterimSiteId));
        Assert.Empty(await OrssAsync(NewOrsId));
        var sites = await LegacySitesAsync(application);
        Assert.Equal(["001", "002"], sites.Select(s => s.OrsId));
        Assert.Equal(
            interimSiteNumbersBefore,
            sites.SelectMany(InterimSiteSync.All).Select(i => i.SiteNumber).Order()
        );
        var accreditation = await AccreditationEntityAsync(application);
        Assert.Equal(accreditationBefore.Version, accreditation.Version);
        Assert.DoesNotContain(accreditation.AccreditationOverseasSites, e => e.OrsId == NewOrsId);
        var orss = await Stores.OverseasSites.Versions.FindAllCurrentAsync(
            Builders<OverseasSiteEntity>.Filter.Empty,
            cancellationToken: Ct
        );
        Assert.Equal(["001", "002"], orss.Select(o => o.OrsId).Order());
        Assert.Equal(
            interimSiteNumbersBefore,
            orss.SelectMany(o => o.InterimSites).Select(i => i.SiteNumber).Order()
        );
    }

    // RA-667: a New approved ORS is approved on the accreditation its item names. With none recorded, or one that no
    // longer exists, the grant is refused with a 409 before anything is written, and a retry would fail the same way.
    [Theory]
    [InlineData(null)]
    [InlineData("6512a0f0c0ffee00000000ff")]
    public async Task Approved_NewApprovedOrsWithNoAccreditationToBeApprovedOn_Returns409AndWritesNothing(
        string? accreditationApplicationId
    )
    {
        var application = await AccreditationAsync();
        await SubmittedNewSiteAsync(approvedOn: application, interimSiteNames: ["Vigo Depot"]);
        var request = (await Requests.GetByCaseManagementWorkItemIdAsync(_workItemId, Ct))!;
        request.Sites.Single().AccreditationApplicationId = accreditationApplicationId;
        Assert.True(await Requests.UpdateAsync(request, Ct));
        var accreditationBefore = await AccreditationEntityAsync(application);

        var response = await PushAsync("approved", Watermark.AddMinutes(5), effectiveDate: EnteredValidFrom);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("no accreditation to be approved on", await response.Content.ReadAsStringAsync(Ct));
        await AssertNewApprovedOrsNotGrantedAsync(application, accreditationBefore, []);
    }

    // RA-667 task 012: the registration has one interim site number left (998 is taken, on ORS 001) and the New approved
    // ORS adds two interim sites. The grant refuses with SiteIdAllocation's 422 before anything is written, so the ORS
    // is not left registered or approved without them.
    [Fact]
    public async Task Approved_NewApprovedOrsWithMoreInterimSitesThanNumbersLeft_Returns422AndWritesNothing()
    {
        var application = await AccreditationAsync(
            arrangeApprovedSite: site =>
            {
                site.InterimSites =
                [
                    SiteIdAllocation.BuildInterimSite(
                        11,
                        "998",
                        new InterimSiteDetails
                        {
                            Country = "France",
                            SiteName = "Last but one",
                            AddressLine1 = "1 Quai",
                            TownOrCity = "Lyon",
                            ContactName = "Alex Morgan",
                            ContactEmail = "alex@example.com",
                            ContactPhone = "07700 900789",
                            OperationCodes = ["R3"],
                        },
                        SubmittedAt.AddDays(-5)
                    ),
                ];
                InterimSiteSync.SyncMirror(site);
            }
        );
        await SubmittedNewSiteAsync(approvedOn: application, interimSiteNames: ["Vigo Depot", "Porto Depot"]);
        var accreditationBefore = await AccreditationEntityAsync(application);

        var response = await PushAsync("approved", Watermark.AddMinutes(5), effectiveDate: EnteredValidFrom);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("maximum of 999 interim sites", await response.Content.ReadAsStringAsync(Ct));
        await AssertNewApprovedOrsNotGrantedAsync(application, accreditationBefore, ["998"]);
    }
}
