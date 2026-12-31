using System.Globalization;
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
/// RA-495 task 007: Case Management's <c>approved</c> push for an add-ORS item grants the site in one dual-write
/// transaction, end to end over HTTP against a real replica set: the item, the legacy accreditation application's
/// site and the domain model's Accreditation and ORS commit together or not at all. Prior art: DualWriteEndpointTests.
/// </summary>
public sealed class ChangeRequestGrantDualWriteTests : IAsyncDisposable
{
    private const string OrganisationId = "6512a0f0c0ffee0000000001";
    private const string ReExRegistrationId = "6512a0f0c0ffee0000000002";
    private const string GrantedOrsId = "002";
    private static readonly DateTime SubmittedAt = new(2026, 4, 30, 9, 15, 0, DateTimeKind.Utc);
    private static readonly DateTime Watermark = new(2026, 5, 1, 9, 0, 0, DateTimeKind.Utc);

    // AC6: the date the caseworker entered, deliberately not the submission date.
    private static readonly DateOnly EffectiveDate = new(2026, 5, 20);
    private static readonly DateTime AccreditedFrom = new(2026, 5, 20, 0, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;
    private readonly Switches _switches = new();
    private readonly Guid _workItemId = Guid.NewGuid();

    public ChangeRequestGrantDualWriteTests(MongoIntegrationFixture fixture)
    {
        var caseWorking = Substitute.For<ICaseWorkingApiAdapter>();
        var reEx = Substitute.For<IReExApiAdapter>();
        _factory = new EphemeralMongoTestFactory(
            fixture,
            "changegrant",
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
                    services.Replace(
                        ServiceDescriptor.Singleton<IChangeRequestPersistence>(sp => new SwitchableRequests(
                            ActivatorUtilities.CreateInstance<ChangeRequestPersistence>(sp),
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

    // --- fixtures -------------------------------------------------------------------------------------------------

    private IAccreditationApplicationPersistence Applications =>
        _factory.Services.GetRequiredService<IAccreditationApplicationPersistence>();

    private IChangeRequestPersistence Requests =>
        _factory.Services.GetRequiredService<IChangeRequestPersistence>();

    private ApplicationGroupStores Stores => _factory.Services.GetRequiredService<ApplicationGroupStores>();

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
            OperationCodes = ["R4"],
            Code1 = "A1181",
            RepatriatedLoads = "Returned.",
            Selected = selected,
        };

    // The operator's granted accreditation: site 001 accredited, site 002 registered and not selected, as ReEx
    // leaves a site that is registered but not on the accreditation.
    private async Task<AccreditationApplicationModel> AccreditationAsync(
        OverseasSiteModel? registeredSite = null,
        OverseasSiteModel? accreditedSite = null
    )
    {
        var created = await Applications.CreateAsync(
            new AccreditationApplicationModel
            {
                Id = ObjectId.GenerateNewId(),
                OrganisationId = OrganisationId,
                OrganisationName = "Acme Recycling Ltd",
                RegistrationId = ReExRegistrationId,
                IsExporter = true,
                WasteProcessingType = "exporter",
                Nation = Nation.England,
                MaterialType = MaterialType.Steel,
                Year = 2026,
                ApplicationStatus = ApplicationStatus.Approved,
                RegistrationReference = "R26ER5000270001ST",
                AccreditationReference = "A26ER5000270001ST",
                OverseasSites = new AccreditationApplicationOverseasSites
                {
                    Sites =
                    [
                        accreditedSite ?? Site(1, "001", selected: true),
                        registeredSite ?? Site(2, GrantedOrsId, selected: false),
                    ],
                },
            }
        );
        return created!;
    }

    private async Task SubmittedRequestAsync(
        AccreditationApplicationModel accreditation,
        ChangeRequestSiteAnswers? answers = null,
        BesEvidenceModel? besEvidence = null
    )
    {
        var inserted = await Requests.InsertAsync(
            new AccreditationChangeRequest
            {
                OrganisationId = OrganisationId,
                ApplicationId = accreditation.Id.ToString(),
                RegistrationId = ReExRegistrationId,
                MaterialType = MaterialType.Steel,
                Year = 2026,
                Status = ChangeRequestStatus.Submitted,
                SubmittedAt = SubmittedAt,
                Sites =
                [
                    new ChangeRequestSite
                    {
                        SiteId = 2,
                        OrsId = GrantedOrsId,
                        SiteName = "Site 002",
                        Status = ChangeItemStatus.DulyMade,
                        CaseManagementWorkItemId = _workItemId,
                        CaseManagementStatusUpdatedAt = Watermark,
                        Answers = answers ?? new ChangeRequestSiteAnswers(),
                        BesEvidence = besEvidence,
                    },
                ],
            },
            Ct
        );
        Assert.True(inserted);
    }

    private async Task<AccreditationApplicationModel> SubmittedAsync()
    {
        var accreditation = await AccreditationAsync();
        await SubmittedRequestAsync(accreditation);
        return accreditation;
    }

    // Migrates the application's group as any earlier write would, so a test can see what the grant itself changes.
    private async Task MigrateAsync(AccreditationApplicationModel application)
    {
        var result = await _factory
            .Services.GetRequiredService<IDualWriteUnitOfWork>()
            .RunAsync(
                "Test",
                application.Id.ToString()!,
                (_, _) => Task.FromResult(Results.Ok()),
                Ct
            );
        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
    }

    private Task<HttpResponseMessage> PushAsync(
        string toStateId,
        DateTime occurredAt,
        bool withEffectiveDate = true,
        DateOnly? effectiveDate = null,
        Guid? workItemId = null
    ) =>
        _client.PostAsJsonAsync(
            $"/api/v1/accreditation-changes/case-management/{workItemId ?? _workItemId}/status",
            new
            {
                toStateId,
                toStateDisplayName = toStateId,
                actionId = toStateId,
                actionDisplayName = toStateId,
                occurredAt,
                effectiveDate = toStateId == "approved" && withEffectiveDate
                    ? effectiveDate ?? EffectiveDate
                    : (DateOnly?)null,
            },
            Ct
        );

    private async Task<ChangeRequestSite> ItemAsync() =>
        (await Requests.GetByCaseManagementWorkItemIdAsync(_workItemId, Ct))!.Sites.Single();

    private async Task<OverseasSiteModel> LegacySiteAsync(AccreditationApplicationModel application, int siteId) =>
        (await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!))!.OverseasSites!.Sites.Single(s =>
            s.SiteId == siteId
        );

    private async Task<AccreditationEntity> AccreditationEntityAsync(AccreditationApplicationModel application) =>
        (
            await Stores.Accreditations.Versions.FindCurrentAsync(
                Builders<AccreditationEntity>.Filter.Eq(a => a.ApplicationId, application.Id),
                cancellationToken: Ct
            )
        )!;

    private async Task<OverseasSiteEntity> OrsAsync(string orsId) =>
        Assert.Single(
            await Stores.OverseasSites.Versions.FindAllCurrentAsync(
                Builders<OverseasSiteEntity>.Filter.Eq(s => s.OrsId, orsId),
                cancellationToken: Ct
            )
        );

    private async Task<ApplicationEntity> ApplicationEntityAsync(AccreditationApplicationModel application) =>
        (
            await Stores.Applications.Versions.FindCurrentAsync(
                Builders<ApplicationEntity>.Filter.Eq(a => a.EntityId, application.Id!.Value),
                cancellationToken: Ct
            )
        )!;

    // Nothing of the grant is anywhere: the item is still being assessed and the site still only registered.
    private async Task AssertNotGrantedAsync(AccreditationApplicationModel application)
    {
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.DulyMade, item.Status);
        Assert.Null(item.ValidFrom);
        Assert.Equal(Watermark, item.CaseManagementStatusUpdatedAt);
        var site = await LegacySiteAsync(application, 2);
        Assert.False(site.Selected);
        Assert.Null(site.ValidFrom);
        var accreditation = await AccreditationEntityAsync(application);
        Assert.Equal(["001"], accreditation.AccreditationOverseasSites.Select(e => e.OrsId));
        Assert.Null((await OrsAsync(GrantedOrsId)).FirstApprovedAt);
    }

    // --- tests ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Approved_GrantsTheSiteOnTheItemTheLegacyApplicationAndTheModel()
    {
        var application = await SubmittedAsync();
        var occurredAt = Watermark.AddMinutes(5);

        var response = await PushAsync("approved", occurredAt);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.Approved, item.Status);
        Assert.Equal(AccreditedFrom, item.ValidFrom);
        Assert.Equal(occurredAt, item.CaseManagementStatusUpdatedAt);

        var site = await LegacySiteAsync(application, 2);
        Assert.True(site.Selected);
        Assert.Equal(SiteApprovalDate.Format(AccreditedFrom), site.ValidFrom);
        Assert.Equal(2, (await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!))!.OverseasSites!.Sites.Count);

        var ors = await OrsAsync(GrantedOrsId);
        var accreditation = await AccreditationEntityAsync(application);
        Assert.Equal(["001", GrantedOrsId], accreditation.AccreditationOverseasSites.Select(e => e.OrsId));
        var entry = accreditation.AccreditationOverseasSites.Single(e => e.OrsId == GrantedOrsId);
        Assert.Equal(ors.EntityId, entry.OverseasSiteId);
        Assert.Equal(AccreditedSiteStatus.Approved, entry.Status);
        Assert.Equal(AccreditedFrom, entry.AccreditedFrom);
        Assert.Equal(ChangeReason.ChangeRequestGranted, accreditation.LastChange.Reason);
        Assert.True(accreditation.Version > 1, "the grant is a new version of the existing Accreditation");

        Assert.Equal(AccreditedFrom, ors.FirstApprovedAt);
        Assert.Equal(FirstApprovalSource.ChangeRequest, ors.FirstApprovalSource);
        Assert.Equal(OverseasSiteStatus.Active, ors.Status);

        // The unit of work's sync brings the Application version in line with the legacy selection.
        var modelEntry = (await ApplicationEntityAsync(application))
            .AsAccreditation()
            .ApplicationOverseasSites.Single(e => e.OverseasSiteId == ors.EntityId);
        Assert.True(modelEntry.Selected);
    }

    // 3bb.29: a registered site with no country, coordinates, R code or conditions of export answer, which the
    // operator supplied on the request with BES evidence.
    private static OverseasSiteModel UnansweredSite() =>
        new()
        {
            SiteId = 2,
            OrsId = GrantedOrsId,
            SiteName = $"Site {GrantedOrsId}",
            AddressLine1 = "1 Road",
            TownOrCity = "Delhi",
            ContactName = "Contact",
            ContactEmail = "contact@example.com",
            Code1 = "A1181",
            RepatriatedLoads = "Returned.",
            Selected = false,
        };

    private static readonly ChangeRequestSiteAnswers SuppliedAnswers = new()
    {
        Country = "India",
        Coordinates = "28.6139, 77.2090",
        OperationCodes = ["R3"],
        ConditionsOfExport = false,
    };

    private static BesEvidenceModel SuppliedBesEvidence() =>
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

    private async Task<AccreditationApplicationModel> SubmittedWithSuppliedAnswersAsync()
    {
        var accreditation = await AccreditationAsync(UnansweredSite());
        await SubmittedRequestAsync(accreditation, SuppliedAnswers, SuppliedBesEvidence());
        return accreditation;
    }

    // RA-869 (phase 5): reads an ORS back through the domain-model projection alone — no legacy document — so a test
    // can assert the model on its own yields the withdrawn-interim restore set a re-add needs.
    private async Task<OverseasSiteModel> ProjectedSiteAsync(
        AccreditationApplicationModel application,
        string orsId
    )
    {
        var clientFactory = _factory.Services.GetRequiredService<IMongoDbClientFactory>();
        using var session = await clientFactory.GetClient().StartSessionAsync(cancellationToken: Ct);
        var projected = await new ApplicationReadModel(Stores).GetAsync(
            application.Id!.Value,
            session,
            Ct
        );
        return projected!.OverseasSites!.Sites.Single(s => s.OrsId == orsId);
    }

    // The fields the reconciliation report found differing between legacy and the model, across the applications.
    private async Task<IReadOnlyDictionary<string, long>> ReconciliationDifferencesAsync(int applications = 1)
    {
        var report = await new ApplicationReconciler(
            _factory.Services.GetRequiredService<IMongoDbClientFactory>(),
            new ApplicationComparer(_factory.Services.GetRequiredService<IMongoDbClientFactory>(), _factory.Services.GetRequiredService<AccreditationApplicationPersistence>(), new ApplicationReadModel(Stores), Stores.Conflicts),
            TimeProvider.System
        ).RunAsync(Ct);
        Assert.Equal(applications, report.Applications);
        Assert.Equal(0, report.NotMigrated + report.Unreadable + report.AcceptedConflicts);
        // A value only the model holds (legacy has none) is a difference too, reported apart.
        var modelOnly = report.ModelOnlyByField.Select(f => KeyValuePair.Create($"modelOnly:{f.Key}", f.Value));
        return report.DifferencesByField.Concat(modelOnly).ToDictionary();
    }

    // As the operator's own add-to-accreditation journey and BES upload write them, then the approval carries them to
    // the ORS and the Accreditation: legacy and model both, so reconciliation finds nothing new.
    [Fact]
    public async Task Approved_WritesTheSuppliedAnswersAndBesEvidenceToLegacyAndTheModel()
    {
        var application = await SubmittedWithSuppliedAnswersAsync();

        var response = await PushAsync("approved", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var site = await LegacySiteAsync(application, 2);
        Assert.Equal("India", site.Country);
        Assert.Equal("28.6139, 77.2090", site.Coordinates);
        Assert.Equal(["R3"], site.OperationCodes);
        Assert.False(site.ConditionsOfExport);
        Assert.Equal(["bes-1"], site.BesEvidence!.BesEvidenceUploads.Select(f => f.FileId));

        var ors = await OrsAsync(GrantedOrsId);
        Assert.Equal("India", ors.Country);
        Assert.Equal("India", ors.Address!.Country);
        Assert.False(ors.IsEu);
        Assert.False(ors.IsOecd);
        Assert.Equal("28.6139, 77.2090", ors.Coordinates);
        Assert.Equal(["R3"], ors.OperationCodes);
        Assert.False(ors.ConditionsOfExport);
        Assert.Equal(ChangeReason.ChangeRequestGranted, ors.LastChange.Reason);

        var entry = (await AccreditationEntityAsync(application)).AccreditationOverseasSites.Single(e =>
            e.OrsId == GrantedOrsId
        );
        var file = Assert.Single(entry.BesEvidence);
        Assert.Equal("bes-1", file.FileId);
        Assert.Equal("bes/bes-1", file.S3Key);
        var modelEntry = (await ApplicationEntityAsync(application))
            .AsAccreditation()
            .ApplicationOverseasSites.Single(e => e.OverseasSiteId == ors.EntityId);
        Assert.Equal(["bes-1"], modelEntry.BesEvidence!.BesEvidenceUploads.Select(f => f.FileId));

        // 3bb.28: the model serves the granted site's validFrom as legacy holds it, so nothing differs.
        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    // RA-933: the migration renumbers a legacy SN-000N interim site into the model's numbers, and legacy keeps the old
    // number until the cut. A queried rename of that interim site, granted, reaches the model's renumbered entry too,
    // through the whole push and the unit of work's sync after it.
    [Fact]
    public async Task Approved_QueriedChangeToAnInterimSiteTheMigrationRenumbered_ReachesTheModel()
    {
        var registered = Site(2, GrantedOrsId, selected: false);
        registered.InterimSites = [Interim(7, "SN-0101", "Graz Transfer Hub")];
        InterimSiteSync.SyncMirror(registered);
        var accreditation = await AccreditationAsync(registered);
        await SubmittedRequestAsync(
            accreditation,
            new ChangeRequestSiteAnswers
            {
                InterimSites = [new ChangeRequestInterimSiteAnswers { SiteId = 7, SiteName = "Graz Hub Renamed" }],
            }
        );

        var response = await PushAsync("approved", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var legacyInterim = Assert.Single((await LegacySiteAsync(accreditation, 2)).InterimSites);
        Assert.Equal("SN-0101", legacyInterim.SiteNumber);
        Assert.Equal("Graz Hub Renamed", legacyInterim.SiteName);
        var ors = await OrsAsync(GrantedOrsId);
        var modelInterim = Assert.Single(ors.InterimSites);
        Assert.NotEqual("SN-0101", modelInterim.SiteNumber);
        Assert.Equal(["SN-0101"], modelInterim.PreviousSiteNumbers);
        Assert.Equal("Graz Hub Renamed", modelInterim.SiteName);
        Assert.Equal(ChangeReason.ChangeRequestGranted, ors.LastChange.Reason);
    }

    // RA-933: an interim site legacy gained after the group was migrated is in the model under no number. The grant
    // leaves it, and the unit of work's sync adds it to the model with the queried change, so the push still succeeds.
    [Fact]
    public async Task Approved_QueriedChangeToAnInterimSiteTheModelLacks_IsAddedByTheSync()
    {
        var accreditation = await AccreditationAsync();
        await MigrateAsync(accreditation);
        var legacy = await Applications.GetByIdAsync(OrganisationId, accreditation.Id.ToString()!);
        var registered = legacy!.OverseasSites!.Sites.Single(s => s.SiteId == 2);
        registered.InterimSites = [Interim(7, "005", "Graz Transfer Hub")];
        InterimSiteSync.SyncMirror(registered);
        Assert.NotNull(await Applications.UpdateAsync(legacy));
        Assert.Empty((await OrsAsync(GrantedOrsId)).InterimSites);
        await SubmittedRequestAsync(
            accreditation,
            new ChangeRequestSiteAnswers
            {
                InterimSites = [new ChangeRequestInterimSiteAnswers { SiteId = 7, SiteName = "Graz Hub Renamed" }],
            }
        );

        var response = await PushAsync("approved", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var modelInterim = Assert.Single((await OrsAsync(GrantedOrsId)).InterimSites);
        Assert.Equal("005", modelInterim.SiteNumber);
        Assert.Equal("Graz Hub Renamed", modelInterim.SiteName);
    }

    // RA-667: the Basel/OECD codes and rejected-loads arrangements an ORS lacked, supplied on the request, are written
    // to the legacy site (Code1-3, RepatriatedLoads) and the ORS alike.
    [Fact]
    public async Task Approved_WritesTheSuppliedBaselCodesAndRejectedLoadsToLegacyAndTheModel()
    {
        var unanswered = UnansweredSite();
        unanswered.Code1 = null;
        unanswered.RepatriatedLoads = null;
        var application = await AccreditationAsync(unanswered);
        await SubmittedRequestAsync(
            application,
            new ChangeRequestSiteAnswers
            {
                Country = "India",
                Coordinates = "28.6139, 77.2090",
                OperationCodes = ["R3"],
                ConditionsOfExport = false,
                BaselCodes = ["B3011", "GC030"],
                RejectedLoadsArrangements = "Returned to the UK exporter.",
            },
            SuppliedBesEvidence()
        );

        var response = await PushAsync("approved", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var site = await LegacySiteAsync(application, 2);
        Assert.Equal("B3011", site.Code1);
        Assert.Equal("GC030", site.Code2);
        Assert.Null(site.Code3);
        Assert.Equal("Returned to the UK exporter.", site.RepatriatedLoads);

        var ors = await OrsAsync(GrantedOrsId);
        Assert.Equal(["B3011", "GC030"], ors.BaselOecdCodes);
        Assert.Equal("Returned to the UK exporter.", ors.RepatriatedLoads);

        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    [Fact]
    public async Task Approved_WithSuppliedAnswers_ApprovedAgainWritesNothing()
    {
        var application = await SubmittedWithSuppliedAnswersAsync();
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", Watermark.AddMinutes(5))).StatusCode);
        var ors = await OrsAsync(GrantedOrsId);
        var accreditation = await AccreditationEntityAsync(application);
        var legacy = await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!);

        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", Watermark.AddMinutes(10))).StatusCode);

        Assert.Equal(ors.Version, (await OrsAsync(GrantedOrsId)).Version);
        Assert.Equal(accreditation.Version, (await AccreditationEntityAsync(application)).Version);
        var after = await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!);
        Assert.Equal(legacy!.Version, after!.Version);
        Assert.Single(after.OverseasSites!.Sites.Single(s => s.SiteId == 2).BesEvidence!.BesEvidenceUploads);
    }

    // A failure rolls the supplied answers back with the rest of the grant; the retry writes them once.
    [Fact]
    public async Task Approved_WithSuppliedAnswers_RolledBackThenRetried_WritesThemOnce()
    {
        var application = await SubmittedWithSuppliedAnswersAsync();
        await MigrateAsync(application);
        _switches.FailSync = true;

        Assert.Equal(
            HttpStatusCode.InternalServerError,
            (await PushAsync("approved", Watermark.AddMinutes(5))).StatusCode
        );
        var rolledBack = await LegacySiteAsync(application, 2);
        Assert.Null(rolledBack.Country);
        Assert.Null(rolledBack.BesEvidence);
        Assert.Null((await OrsAsync(GrantedOrsId)).Coordinates);

        _switches.FailSync = false;
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", Watermark.AddMinutes(6))).StatusCode);

        Assert.Single((await LegacySiteAsync(application, 2)).BesEvidence!.BesEvidenceUploads);
        Assert.Equal("28.6139, 77.2090", (await OrsAsync(GrantedOrsId)).Coordinates);
    }

    // An ORS first approved before: in an earlier year (ReEx's date), by an application's approval here, or (bnb.22)
    // as a new ORS registered in year, which has no Valid from until an accreditation approves it.
    public static TheoryData<FirstApprovalSource, string?> EarlierApprovals =>
        new()
        {
            { FirstApprovalSource.ReEx, "2024-01-01" },
            { FirstApprovalSource.ThisService, null },
            { FirstApprovalSource.RegisteredByChangeRequest, null },
        };

    // 3bb.43: the ORS keeps its first approved date, and the Accreditation's entry records the grant's, which is the
    // date legacy writes onto the site and the model serves for it, so reconciliation finds nothing new.
    [Theory]
    [MemberData(nameof(EarlierApprovals))]
    public async Task Approved_OrsAlreadyFirstApproved_KeepsItsDate(
        FirstApprovalSource source,
        string? reExValidFrom
    )
    {
        var application = await SubmittedAsync();
        await MigrateAsync(application);
        var earlier = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var ors = await OrsAsync(GrantedOrsId);
        ors.RecordFirstApproval(earlier, source, reExValidFrom);
        await Stores.OverseasSites.Versions.UpdateAsync(
            ors,
            ors.Version,
            new ChangeInfo { Reason = ChangeReason.ReExRefresh },
            cancellationToken: Ct
        );

        var response = await PushAsync("approved", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var after = await OrsAsync(GrantedOrsId);
        Assert.Equal(earlier, after.FirstApprovedAt);
        Assert.Equal(source, after.FirstApprovalSource);
        Assert.Equal(ors.Version + 1, after.Version);
        var entry = (await AccreditationEntityAsync(application)).AccreditationOverseasSites.Single(e =>
            e.OrsId == GrantedOrsId
        );
        Assert.Equal(AccreditedFrom, entry.AccreditedFrom);
        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    // 3bb.44: the grant's date is the granted accreditation's, not the ORS's, so another application holding the same
    // ORS (here next year's re-accreditation, in flight, whose legacy copy of the site has no validFrom) is not served
    // it. Reconciling both applications finds nothing new.
    [Fact]
    public async Task Approved_AnotherApplicationHoldingTheOrs_IsNotServedTheGrantDate()
    {
        await SubmittedAsync();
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
                MaterialType = MaterialType.Steel,
                Year = 2027,
                ApplicationStatus = ApplicationStatus.Started,
                RegistrationReference = "R26ER5000270001ST",
                OverseasSites = new AccreditationApplicationOverseasSites
                {
                    Sites = [Site(1, "001", selected: true), Site(2, GrantedOrsId, selected: true)],
                },
            }
        );

        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", Watermark.AddMinutes(5))).StatusCode);

        Assert.Equal(AccreditedFrom, (await OrsAsync(GrantedOrsId)).FirstApprovedAt);
        Assert.Empty(await ReconciliationDifferencesAsync(applications: 2));
    }

    // A failure after every grant write (the unit of work's own sync) rolls them all back, item included: Case
    // Management's confirm-contact push fails, and its retry then grants the site.
    [Fact]
    public async Task Approved_ModelSyncFails_RollsEverythingBackAndARetryGrants()
    {
        var application = await SubmittedAsync();
        await MigrateAsync(application);
        _switches.FailSync = true;

        var failed = await PushAsync("approved", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        await AssertNotGrantedAsync(application);

        _switches.FailSync = false;
        var retried = await PushAsync("approved", Watermark.AddMinutes(6));

        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.Equal(ChangeItemStatus.Approved, (await ItemAsync()).Status);
        Assert.True((await LegacySiteAsync(application, 2)).Selected);
        Assert.Contains(
            (await AccreditationEntityAsync(application)).AccreditationOverseasSites,
            e => e.OrsId == GrantedOrsId
        );
    }

    // The item is the last write: when it fails, the legacy and model writes before it are rolled back too.
    [Fact]
    public async Task Approved_ItemWriteFails_RollsTheLegacyAndModelWritesBack()
    {
        var application = await SubmittedAsync();
        await MigrateAsync(application);
        _switches.LoseItemUpdates = true;

        var response = await PushAsync("approved", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        _switches.LoseItemUpdates = false;
        await AssertNotGrantedAsync(application);
    }

    [Fact]
    public async Task ApprovedAgain_WritesNothing()
    {
        var application = await SubmittedAsync();
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", Watermark.AddMinutes(5))).StatusCode);
        var item = await ItemAsync();
        var accreditation = await AccreditationEntityAsync(application);
        var ors = await OrsAsync(GrantedOrsId);
        var entity = await ApplicationEntityAsync(application);
        var legacy = await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!);

        var response = await PushAsync("approved", Watermark.AddMinutes(10));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(item.CaseManagementStatusUpdatedAt, (await ItemAsync()).CaseManagementStatusUpdatedAt);
        Assert.Equal(accreditation.Version, (await AccreditationEntityAsync(application)).Version);
        Assert.Equal(ors.Version, (await OrsAsync(GrantedOrsId)).Version);
        Assert.Equal(entity.Version, (await ApplicationEntityAsync(application)).Version);
        Assert.Equal(
            legacy!.Version,
            (await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!))!.Version
        );
    }

    // A refusal changes no accreditation: the site stays registered.
    [Fact]
    public async Task Rejected_LeavesTheSiteRegistered()
    {
        var application = await SubmittedAsync();

        var response = await PushAsync("rejected", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.Rejected, item.Status);
        Assert.Null(item.ValidFrom);
        Assert.False((await LegacySiteAsync(application, 2)).Selected);
        Assert.Equal(
            ["001"],
            (await AccreditationEntityAsync(application)).AccreditationOverseasSites.Select(e => e.OrsId)
        );
        Assert.Null((await OrsAsync(GrantedOrsId)).FirstApprovedAt);
    }

    [Fact]
    public async Task NonFinalPush_InTheUnitOfWork_SetsOnlyTheItem()
    {
        var application = await SubmittedAsync();

        var response = await PushAsync("updated", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ChangeItemStatus.Updated, (await ItemAsync()).Status);
        Assert.False((await LegacySiteAsync(application, 2)).Selected);
    }

    // --- ORS update (RA-782) ----------------------------------------------------------------------------------------

    private const string UpdatedOrsId = "001";
    private static readonly DateTime DecidedAt = Watermark.AddMinutes(5);
    private static readonly DateTime DecidedOn = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);

    private static InterimSiteModel Interim(int siteId, string siteNumber, string siteName) =>
        new()
        {
            SiteId = siteId,
            SiteNumber = siteNumber,
            Country = "France",
            SiteName = siteName,
            AddressLine1 = "1 Quai",
            TownOrCity = "Lyon",
            ContactName = "Alex Morgan",
            ContactEmail = "alex@example.com",
            ContactPhone = "07700 900789",
            OperationCodes = ["R3", "R13"],
        };

    // The accredited ORS 001 with interim sites 001 and 002.
    private static OverseasSiteModel AccreditedSiteWithInterims()
    {
        var site = Site(1, UpdatedOrsId, selected: true);
        site.ValidFrom = "2026-01-01T00:00:00Z";
        site.SiteAddress = "1 Rue, Paris, France";
        site.InterimSites = [Interim(11, "001", "Lyon Hub"), Interim(12, "002", "Lille Hub")];
        InterimSiteSync.SyncMirror(site);
        return site;
    }

    // An update renaming the ORS and moving it, renaming interim site 001, removing 002 and adding one, with a new
    // BES file.
    private async Task<AccreditationApplicationModel> SubmittedUpdateAsync(
        Action<OverseasSiteModel>? arrange = null,
        ChangeRequestSiteAnswers? answers = null
    )
    {
        var site = AccreditedSiteWithInterims();
        arrange?.Invoke(site);
        var accreditation = await AccreditationAsync(accreditedSite: site);
        var previous = OverseasSiteDetails.From(site);
        var inserted = await Requests.InsertAsync(
            new AccreditationChangeRequest
            {
                OrganisationId = OrganisationId,
                ApplicationId = accreditation.Id.ToString(),
                RegistrationId = ReExRegistrationId,
                MaterialType = MaterialType.Steel,
                Year = 2026,
                Status = ChangeRequestStatus.Submitted,
                SubmittedAt = SubmittedAt,
                Sites =
                [
                    new ChangeRequestSite
                    {
                        ChangeType = AccreditationChangeRequest.UpdateOverseasSiteChangeType,
                        SiteId = 1,
                        OrsId = UpdatedOrsId,
                        SiteName = site.SiteName,
                        Status = ChangeItemStatus.DulyMade,
                        CaseManagementWorkItemId = _workItemId,
                        CaseManagementStatusUpdatedAt = Watermark,
                        Previous = previous,
                        Proposed = previous with { SiteName = "Site 001 Renamed", AddressLine1 = "2 Rue" },
                        InterimSiteChanges =
                        [
                            new InterimSiteChange
                            {
                                Action = InterimSiteChangeAction.Change,
                                InterimSiteId = 11,
                                Previous = InterimSiteDetails.From(site.InterimSites[0]),
                                Proposed = InterimSiteDetails.From(site.InterimSites[0]) with
                                {
                                    SiteName = "Lyon Hub Renamed",
                                },
                            },
                            new InterimSiteChange
                            {
                                Action = InterimSiteChangeAction.Remove,
                                InterimSiteId = 12,
                                Previous = InterimSiteDetails.From(site.InterimSites[1]),
                            },
                            new InterimSiteChange
                            {
                                Action = InterimSiteChangeAction.Add,
                                Proposed = InterimSiteDetails.From(Interim(0, "", "Marseille Hub")),
                            },
                        ],
                        BesEvidence = SuppliedBesEvidence(),
                        Answers = answers ?? new(),
                    },
                ],
            },
            Ct
        );
        Assert.True(inserted);
        return accreditation;
    }

    // RA-935: the accreditation answers an approved ORS lacked, added on its update.
    private static readonly ChangeRequestSiteAnswers AddedAnswers = new()
    {
        BaselCodes = ["B3011", "GC030"],
        OperationCodes = ["R3"],
        ConditionsOfExport = false,
    };

    private static void WithoutAccreditationAnswers(OverseasSiteModel site)
    {
        (site.Code1, site.Code2, site.Code3) = (null, null, null);
        site.OperationCodes = [];
        site.ConditionsOfExport = null;
    }

    // RA-935: the answers an approved ORS lacked, added on its update, are written onto it as an add's are.
    [Fact]
    public async Task ApprovedUpdate_WritesTheAnswersItsOrsLackedToLegacyAndTheModel()
    {
        var application = await SubmittedUpdateAsync(WithoutAccreditationAnswers, AddedAnswers);
        await MigrateAsync(application);

        var response = await PushAsync("approved", DecidedAt, withEffectiveDate: false);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var site = await LegacySiteAsync(application, 1);
        Assert.Equal(("B3011", "GC030", (string?)null), (site.Code1, site.Code2, site.Code3));
        Assert.Equal(["R3"], site.OperationCodes);
        Assert.False(site.ConditionsOfExport);
        Assert.Equal("Site 001 Renamed", site.SiteName);

        var ors = await OrsAsync(UpdatedOrsId);
        Assert.Equal(["B3011", "GC030"], ors.BaselOecdCodes);
        Assert.Equal(["R3"], ors.OperationCodes);
        Assert.False(ors.ConditionsOfExport);
        Assert.Equal("Site 001 Renamed", ors.SiteName);

        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    // RA-935: an answer is only ever added: one the ORS has come to hold since is left as it is.
    [Fact]
    public async Task ApprovedUpdate_LeavesTheAnswersItsOrsHolds()
    {
        var application = await SubmittedUpdateAsync(site => site.ConditionsOfExport = true, AddedAnswers);
        await MigrateAsync(application);

        var response = await PushAsync("approved", DecidedAt, withEffectiveDate: false);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var site = await LegacySiteAsync(application, 1);
        Assert.Equal("A1181", site.Code1);
        Assert.Null(site.Code2);
        Assert.Equal(["R4"], site.OperationCodes);
        Assert.True(site.ConditionsOfExport);

        var ors = await OrsAsync(UpdatedOrsId);
        Assert.Equal(["A1181"], ors.BaselOecdCodes);
        Assert.Equal(["R4"], ors.OperationCodes);
        Assert.True(ors.ConditionsOfExport);
    }

    // RA-935: the model's ORS is written the answers only where it holds none itself, as the legacy site is, though
    // the two have drifted apart.
    [Fact]
    public async Task ApprovedUpdate_LeavesTheAnswersTheModelOrsHolds_ThoughTheLegacySiteLacksThem()
    {
        var application = await SubmittedUpdateAsync(WithoutAccreditationAnswers, AddedAnswers);
        await MigrateAsync(application);
        var held = await OrsAsync(UpdatedOrsId);
        held.BaselOecdCodes = ["A1181"];
        held.OperationCodes = ["R4"];
        held.ConditionsOfExport = true;
        await Stores.OverseasSites.Versions.UpdateAsync(
            held,
            held.Version,
            new ChangeInfo { Reason = ChangeReason.ReExRefresh },
            cancellationToken: Ct
        );

        var response = await PushAsync("approved", DecidedAt, withEffectiveDate: false);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var site = await LegacySiteAsync(application, 1);
        Assert.Equal(("B3011", "GC030"), (site.Code1, site.Code2));
        var ors = await OrsAsync(UpdatedOrsId);
        Assert.Equal(["A1181"], ors.BaselOecdCodes);
        Assert.Equal(["R4"], ors.OperationCodes);
        Assert.True(ors.ConditionsOfExport);
        Assert.Equal("Site 001 Renamed", ors.SiteName);
    }

    private static InterimSiteEntry ModelInterim(OverseasSiteEntity ors, string siteNumber) =>
        Assert.Single(ors.InterimSites, i => i.SiteNumber == siteNumber);

    // In a transaction the grant finds an interim site it added only by the id it recorded. Another update granted the
    // same day added an identical site, from the same valid-from date: this update still adds its own.
    [Fact]
    public async Task ApprovedUpdate_IdenticalInterimSiteAddedTheSameDayByAnotherUpdate_AddsItsOwn()
    {
        var application = await SubmittedUpdateAsync(site =>
        {
            var other = SiteIdAllocation.BuildInterimSite(
                13,
                "003",
                InterimSiteDetails.From(Interim(0, "", "Marseille Hub")),
                DecidedOn
            );
            site.InterimSites.Add(other);
            InterimSiteSync.SyncMirror(site);
        });
        await MigrateAsync(application);

        var response = await PushAsync("approved", DecidedAt, withEffectiveDate: false);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var site = await LegacySiteAsync(application, 1);
        var marseille = site.InterimSites.Where(i => i.SiteName == "Marseille Hub").ToList();
        Assert.Equal(2, marseille.Count);
        var item = await ItemAsync();
        var addedId = item.InterimSiteChanges.Single(c => c.Action == InterimSiteChangeAction.Add).InterimSiteId;
        Assert.NotEqual(13, addedId);
        Assert.Contains(marseille, i => i.SiteId == addedId && i.SiteNumber == "004");
    }

    [Fact]
    public async Task ApprovedUpdate_AppliesItToLegacyAndTheModelInOneOrsVersion()
    {
        var application = await SubmittedUpdateAsync();
        await MigrateAsync(application);
        var orsBefore = await OrsAsync(UpdatedOrsId);
        var accreditationBefore = await AccreditationEntityAsync(application);

        var response = await PushAsync("approved", DecidedAt, withEffectiveDate: false);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.Approved, item.Status);
        Assert.Equal(DecidedOn, item.ValidFrom);

        var site = await LegacySiteAsync(application, 1);
        Assert.Equal("Site 001 Renamed", site.SiteName);
        Assert.Equal("2 Rue", site.AddressLine1);
        Assert.Equal("2 Rue, Paris, France", site.SiteAddress);
        Assert.True(site.Selected);
        Assert.Equal("2026-01-01T00:00:00Z", site.ValidFrom);
        Assert.Equal("Lyon Hub Renamed", site.InterimSites.Single(i => i.SiteId == 11).SiteName);
        Assert.Equal(DecidedOn, site.InterimSites.Single(i => i.SiteId == 12).RemovedAt);
        var added = Assert.Single(site.InterimSites, i => i.SiteName == "Marseille Hub");
        Assert.Equal("003", added.SiteNumber);
        Assert.Equal(added.SiteId, item.InterimSiteChanges.Single(c => c.Action == InterimSiteChangeAction.Add).InterimSiteId);
        Assert.Equal(["bes-1"], site.BesEvidence!.BesEvidenceUploads.Select(f => f.FileId));

        // One ORS version for the details and every interim site: the unit of work's sync, which ran after, found
        // nothing more to write, and did not record the added interim site as Proposed.
        var ors = await OrsAsync(UpdatedOrsId);
        Assert.Equal(orsBefore.Version + 1, ors.Version);
        Assert.Equal(ChangeReason.ChangeRequestGranted, ors.LastChange.Reason);
        Assert.Equal(OverseasSiteStatus.Active, ors.Status);
        Assert.Equal("Site 001 Renamed", ors.SiteName);
        Assert.Equal("2 Rue", ors.Address!.Line1);
        Assert.Equal("Paris", ors.Address.TownOrCity);
        Assert.Equal("2 Rue, Paris, France", ors.FormattedAddress);
        Assert.Equal("Lyon Hub Renamed", ModelInterim(ors, "001").SiteName);
        Assert.Equal(InterimSiteStatus.Active, ModelInterim(ors, "001").Status);
        Assert.Equal(InterimSiteStatus.Withdrawn, ModelInterim(ors, "002").Status);
        Assert.Equal(DecidedOn, ModelInterim(ors, "002").RemovedAt);
        Assert.Equal(InterimSiteStatus.Active, ModelInterim(ors, "003").Status);
        Assert.Equal("Marseille Hub", ModelInterim(ors, "003").SiteName);

        // No new entry on the Accreditation: the ORS was already accredited. Its entry gains the new BES file.
        var accreditation = await AccreditationEntityAsync(application);
        Assert.Equal(
            accreditationBefore.AccreditationOverseasSites.Select(e => e.OrsId),
            accreditation.AccreditationOverseasSites.Select(e => e.OrsId)
        );
        var entry = accreditation.AccreditationOverseasSites.Single(e => e.OrsId == UpdatedOrsId);
        Assert.Contains(entry.BesEvidence, f => f.FileId == "bes-1");
        Assert.Equal(
            accreditationBefore.AccreditationOverseasSites.Single(e => e.OrsId == UpdatedOrsId).AccreditedFrom,
            entry.AccreditedFrom
        );

        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    [Fact]
    public async Task ApprovedUpdateAgain_WritesNothing()
    {
        var application = await SubmittedUpdateAsync();
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", DecidedAt, withEffectiveDate: false)).StatusCode);
        var ors = await OrsAsync(UpdatedOrsId);
        var accreditation = await AccreditationEntityAsync(application);
        var legacy = await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!);

        var response = await PushAsync("approved", DecidedAt.AddMinutes(5), withEffectiveDate: false);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ors.Version, (await OrsAsync(UpdatedOrsId)).Version);
        Assert.Equal(accreditation.Version, (await AccreditationEntityAsync(application)).Version);
        var after = await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!);
        Assert.Equal(legacy!.Version, after!.Version);
        Assert.Single(after.OverseasSites!.Sites.Single(s => s.SiteId == 1).InterimSites, i => i.SiteName == "Marseille Hub");
    }

    // A failure after the grant's writes rolls them all back, the recorded interim site id with the item; the retry
    // then applies the update once.
    [Fact]
    public async Task ApprovedUpdate_ModelSyncFails_RollsEverythingBackAndARetryAppliesItOnce()
    {
        var application = await SubmittedUpdateAsync();
        await MigrateAsync(application);
        var orsBefore = await OrsAsync(UpdatedOrsId);
        _switches.FailSync = true;

        var failed = await PushAsync("approved", DecidedAt, withEffectiveDate: false);

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.DulyMade, item.Status);
        Assert.Null(item.InterimSiteChanges.Single(c => c.Action == InterimSiteChangeAction.Add).InterimSiteId);
        var site = await LegacySiteAsync(application, 1);
        Assert.Equal($"Site {UpdatedOrsId}", site.SiteName);
        Assert.Equal(2, site.InterimSites.Count);
        Assert.Null(site.InterimSites.Single(i => i.SiteId == 12).RemovedAt);
        Assert.Equal(orsBefore.Version, (await OrsAsync(UpdatedOrsId)).Version);

        _switches.FailSync = false;
        Assert.Equal(
            HttpStatusCode.OK,
            (await PushAsync("approved", DecidedAt.AddMinutes(1), withEffectiveDate: false)).StatusCode
        );

        Assert.Single((await LegacySiteAsync(application, 1)).InterimSites, i => i.SiteName == "Marseille Hub");
        Assert.Single((await OrsAsync(UpdatedOrsId)).InterimSites, i => i.SiteName == "Marseille Hub");
        Assert.Equal(orsBefore.Version + 1, (await OrsAsync(UpdatedOrsId)).Version);
    }

    // New BES files with nowhere to go in the model fail the push rather than being dropped: everything rolls back.
    [Fact]
    public async Task ApprovedUpdate_OrsMissingFromTheAccreditation_FailsAndRollsEverythingBack()
    {
        var application = await SubmittedUpdateAsync();
        await MigrateAsync(application);
        var accreditation = await AccreditationEntityAsync(application);
        accreditation.AccreditationOverseasSites.RemoveAll(e => e.OrsId == UpdatedOrsId);
        await Stores.Accreditations.Versions.UpdateAsync(
            accreditation,
            accreditation.Version,
            new ChangeInfo { Reason = ChangeReason.ReExRefresh },
            cancellationToken: Ct
        );
        var orsBefore = await OrsAsync(UpdatedOrsId);

        var response = await PushAsync("approved", DecidedAt, withEffectiveDate: false);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(ChangeItemStatus.DulyMade, (await ItemAsync()).Status);
        var site = await LegacySiteAsync(application, 1);
        Assert.Equal($"Site {UpdatedOrsId}", site.SiteName);
        Assert.Null(site.BesEvidence);
        Assert.Equal(orsBefore.Version, (await OrsAsync(UpdatedOrsId)).Version);
    }

    // A refusal changes nothing on the ORS, in legacy or the model.
    [Fact]
    public async Task RejectedUpdate_LeavesTheOrsUnchanged()
    {
        var application = await SubmittedUpdateAsync();
        await MigrateAsync(application);
        var orsBefore = await OrsAsync(UpdatedOrsId);

        var response = await PushAsync("rejected", DecidedAt);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ChangeItemStatus.Rejected, (await ItemAsync()).Status);
        var site = await LegacySiteAsync(application, 1);
        Assert.Equal($"Site {UpdatedOrsId}", site.SiteName);
        Assert.Equal(2, site.InterimSites.Count);
        Assert.Null(site.BesEvidence);
        Assert.Equal(orsBefore.Version, (await OrsAsync(UpdatedOrsId)).Version);
    }

    // --- RA-676: withdrawing an approved ORS ---------------------------------------------------------------------

    // The approved ORS 001 with its interim sites, and a submitted withdrawal of it.
    private async Task<AccreditationApplicationModel> SubmittedWithdrawalAsync()
    {
        var site = AccreditedSiteWithInterims();
        site.BesEvidence = SuppliedBesEvidence();
        var accreditation = await AccreditationAsync(accreditedSite: site);
        var inserted = await Requests.InsertAsync(
            new AccreditationChangeRequest
            {
                OrganisationId = OrganisationId,
                ApplicationId = accreditation.Id.ToString(),
                RegistrationId = ReExRegistrationId,
                MaterialType = MaterialType.Steel,
                Year = 2026,
                Status = ChangeRequestStatus.Submitted,
                SubmittedAt = SubmittedAt,
                Sites =
                [
                    new ChangeRequestSite
                    {
                        ChangeType = AccreditationChangeRequest.WithdrawOverseasSiteChangeType,
                        SiteId = 1,
                        OrsId = UpdatedOrsId,
                        SiteName = site.SiteName,
                        Status = ChangeItemStatus.DulyMade,
                        CaseManagementWorkItemId = _workItemId,
                        CaseManagementStatusUpdatedAt = Watermark,
                    },
                ],
            },
            Ct
        );
        Assert.True(inserted);
        return accreditation;
    }

    [Fact]
    public async Task ApprovedWithdrawal_WithdrawsTheOrsAndLeavesItsInterimSitesInLegacyAndTheModel()
    {
        var application = await SubmittedWithdrawalAsync();
        await MigrateAsync(application);
        var orsBefore = await OrsAsync(UpdatedOrsId);
        var accreditationBefore = await AccreditationEntityAsync(application);
        Assert.Contains(accreditationBefore.AccreditationOverseasSites, e => e.OrsId == UpdatedOrsId);

        var response = await PushAsync("approved", DecidedAt);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.Approved, item.Status);
        // RA-812: a withdrawal is valid to the date the caseworker entered, not from it.
        Assert.Equal(AccreditedFrom, item.ValidTo);
        Assert.Null(item.ValidFrom);

        // Legacy: no longer selected, ended on the date the caseworker entered; answers and ids are kept, BES evidence is not (asked for again on a re-add).
        var site = await LegacySiteAsync(application, 1);
        Assert.False(site.Selected);
        Assert.Equal(SiteApprovalDate.Format(AccreditedFrom), site.ValidTo);
        Assert.Equal("2026-01-01T00:00:00Z", site.ValidFrom);
        Assert.Equal(["R4"], site.OperationCodes);
        Assert.Null(site.BesEvidence);
        Assert.Equal(UpdatedOrsId, site.OrsId);
        // RA-667: its interim sites are left alone: the ORS's withdrawn state makes them inactive for the accreditation,
        // and only an operator's Remove sets RemovedAt.
        Assert.Equal([11, 12], site.InterimSites.Select(i => i.SiteId));
        Assert.All(site.InterimSites, i =>
        {
            Assert.Null(i.RemovedAt);
            Assert.NotEqual(InterimSiteStatusHistory.Withdrawn, i.StatusHistory.LastOrDefault()?.Status);
        });

        // Model: the Accreditation is a new version without the ORS; the ORS stays Active on the registration, as it
        // was, with its interim sites still active.
        var accreditation = await AccreditationEntityAsync(application);
        Assert.Equal(accreditationBefore.Version + 1, accreditation.Version);
        Assert.DoesNotContain(accreditation.AccreditationOverseasSites, e => e.OrsId == UpdatedOrsId);
        Assert.Equal(ChangeReason.ChangeRequestWithdrawalGranted, accreditation.LastChange.Reason);
        var ors = await OrsAsync(UpdatedOrsId);
        Assert.Equal(OverseasSiteStatus.Active, ors.Status);
        Assert.Equal(orsBefore.EntityId, ors.EntityId);
        Assert.Equal(orsBefore.Version, ors.Version);
        Assert.All(ors.InterimSites, i =>
        {
            Assert.Equal(InterimSiteStatus.Active, i.Status);
            Assert.Null(i.RemovedAt);
        });
        // RA-869: read the ORS back through the model projection alone (no legacy document). RA-667's withdrawal takes
        // no interim sites, so the model holds none for a re-add to restore.
        Assert.Empty((await ProjectedSiteAsync(application, UpdatedOrsId)).WithdrawnInterimSiteIds);
        var modelEntry = (await ApplicationEntityAsync(application))
            .AsAccreditation()
            .ApplicationOverseasSites.Single(e => e.OverseasSiteId == ors.EntityId);
        Assert.False(modelEntry.Selected);
        Assert.Equal(SiteApprovalDate.Format(AccreditedFrom), modelEntry.ValidTo);

        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    // Review BE F8: valid-to is inclusive. A withdrawn ORS is still accredited on the date the caseworker entered,
    // the whole day, and not on the day after.
    [Fact]
    public async Task ApprovedWithdrawal_TheOrsIsValidOnItsValidToDayAndNotTheDayAfter()
    {
        await SubmittedWithdrawalAsync();

        var response = await PushAsync("approved", DecidedAt);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await ItemAsync();
        var validTo = DateOnly.FromDateTime(AccreditedFrom);
        Assert.True(ChangeItemValidity.IsValidOn(item.ValidFrom, item.ValidTo, validTo.AddDays(-1)));
        Assert.True(ChangeItemValidity.IsValidOn(item.ValidFrom, item.ValidTo, validTo));
        Assert.False(ChangeItemValidity.IsValidOn(item.ValidFrom, item.ValidTo, validTo.AddDays(1)));
        Assert.Equal(AccreditedFrom.AddDays(1), ChangeItemValidity.EndsAt(item.ValidTo!.Value));
    }

    // The effective date may be in the future: the grant still applies at the push and only stores the date.
    [Fact]
    public async Task ApprovedWithdrawal_FutureEffectiveDate_AppliesAtThePushAndStoresTheDate()
    {
        var application = await SubmittedWithdrawalAsync();
        var future = new DateOnly(2027, 3, 1);

        var response = await PushAsync("approved", DecidedAt, effectiveDate: future);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var site = await LegacySiteAsync(application, 1);
        Assert.False(site.Selected);
        Assert.Equal(SiteApprovalDate.Format(new DateTime(2027, 3, 1, 0, 0, 0, DateTimeKind.Utc)), site.ValidTo);
        Assert.DoesNotContain(
            (await AccreditationEntityAsync(application)).AccreditationOverseasSites,
            e => e.OrsId == UpdatedOrsId
        );
    }

    [Fact]
    public async Task ApprovedWithdrawal_WithoutAnEffectiveDate_IsRefusedAndWritesNothing()
    {
        var application = await SubmittedWithdrawalAsync();

        var response = await PushAsync("approved", DecidedAt, withEffectiveDate: false);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ChangeItemStatus.DulyMade, (await ItemAsync()).Status);
        Assert.True((await LegacySiteAsync(application, 1)).Selected);
    }

    [Fact]
    public async Task ApprovedWithdrawalAgain_WritesNothing()
    {
        var application = await SubmittedWithdrawalAsync();
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", DecidedAt)).StatusCode);
        var ors = await OrsAsync(UpdatedOrsId);
        var accreditation = await AccreditationEntityAsync(application);
        var legacy = await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!);

        var response = await PushAsync("approved", DecidedAt.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ors.Version, (await OrsAsync(UpdatedOrsId)).Version);
        Assert.Equal(accreditation.Version, (await AccreditationEntityAsync(application)).Version);
        Assert.Equal(legacy!.Version, (await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!))!.Version);
    }

    // RA-812: a repeated approval naming another valid-to date is refused, as an add's is (RA-800), because the ORS
    // stays withdrawn from the date first granted.
    [Fact]
    public async Task ApprovedWithdrawalAgain_WithAnotherDate_IsAConflictAndWritesNothing()
    {
        var application = await SubmittedWithdrawalAsync();
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", DecidedAt)).StatusCode);
        var legacy = await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!);

        var response = await PushAsync("approved", DecidedAt.AddMinutes(5), effectiveDate: new DateOnly(2026, 6, 1));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var item = await ItemAsync();
        Assert.Equal(AccreditedFrom, item.ValidTo);
        Assert.Null(item.ValidFrom);
        Assert.Equal(legacy!.Version, (await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!))!.Version);
    }

    // RA-812: a withdrawal granted before ValidTo existed holds its date in ValidFrom, which the repeat is compared
    // with: another date is refused, the same date writes nothing.
    [Theory]
    [InlineData("2026-06-01", HttpStatusCode.Conflict)]
    [InlineData("2026-05-20", HttpStatusCode.OK)]
    public async Task ApprovedWithdrawalAgain_GrantedBeforeValidTo_IsComparedWithValidFrom(
        string effectiveDate,
        HttpStatusCode expected
    )
    {
        var application = await SubmittedWithdrawalAsync();
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", DecidedAt)).StatusCode);
        var changeRequest = (await Requests.GetByCaseManagementWorkItemIdAsync(_workItemId, Ct))!;
        var granted = changeRequest.Sites.Single();
        granted.ValidFrom = granted.ValidTo;
        granted.ValidTo = null;
        Assert.True(await Requests.UpdateAsync(changeRequest, Ct));
        var legacy = await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!);

        var response = await PushAsync(
            "approved",
            DecidedAt.AddMinutes(5),
            effectiveDate: DateOnly.Parse(effectiveDate, CultureInfo.InvariantCulture)
        );

        Assert.Equal(expected, response.StatusCode);
        var item = await ItemAsync();
        Assert.Equal(AccreditedFrom, item.ValidFrom);
        Assert.Null(item.ValidTo);
        Assert.Equal(legacy!.Version, (await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!))!.Version);
    }

    [Fact]
    public async Task ApprovedWithdrawal_ModelSyncFails_RollsEverythingBackAndARetryWithdrawsOnce()
    {
        var application = await SubmittedWithdrawalAsync();
        await MigrateAsync(application);
        var orsBefore = await OrsAsync(UpdatedOrsId);
        var accreditationBefore = await AccreditationEntityAsync(application);
        _switches.FailSync = true;

        var failed = await PushAsync("approved", DecidedAt);

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(ChangeItemStatus.DulyMade, (await ItemAsync()).Status);
        var site = await LegacySiteAsync(application, 1);
        Assert.True(site.Selected);
        Assert.Null(site.ValidTo);
        Assert.All(site.InterimSites, i => Assert.Null(i.RemovedAt));
        Assert.Equal(orsBefore.Version, (await OrsAsync(UpdatedOrsId)).Version);
        Assert.Equal(accreditationBefore.Version, (await AccreditationEntityAsync(application)).Version);

        _switches.FailSync = false;
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", DecidedAt.AddMinutes(1))).StatusCode);

        Assert.False((await LegacySiteAsync(application, 1)).Selected);
        Assert.Equal(orsBefore.Version, (await OrsAsync(UpdatedOrsId)).Version);
        Assert.Equal(accreditationBefore.Version + 1, (await AccreditationEntityAsync(application)).Version);
    }

    [Fact]
    public async Task ApprovedWithdrawal_OrsAlreadyWithdrawnAnotherWay_IsRefused()
    {
        var application = await SubmittedWithdrawalAsync();
        var legacy = (await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!))!;
        legacy.OverseasSites!.Sites.Single(s => s.SiteId == 1).Selected = false;
        await Applications.UpdateAsync(legacy);

        var response = await PushAsync("approved", DecidedAt);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(ChangeItemStatus.DulyMade, (await ItemAsync()).Status);
    }

    // A refusal changes nothing on the ORS: it stays on the accreditation, in legacy and the model.
    [Fact]
    public async Task RejectedWithdrawal_LeavesTheOrsAccredited()
    {
        var application = await SubmittedWithdrawalAsync();
        await MigrateAsync(application);
        var orsBefore = await OrsAsync(UpdatedOrsId);
        var accreditationBefore = await AccreditationEntityAsync(application);

        var response = await PushAsync("rejected", DecidedAt);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ChangeItemStatus.Rejected, (await ItemAsync()).Status);
        var site = await LegacySiteAsync(application, 1);
        Assert.True(site.Selected);
        Assert.Null(site.ValidTo);
        Assert.All(site.InterimSites, i => Assert.Null(i.RemovedAt));
        Assert.Equal(orsBefore.Version, (await OrsAsync(UpdatedOrsId)).Version);
        Assert.Equal(accreditationBefore.Version, (await AccreditationEntityAsync(application)).Version);
    }

    // RA-676 Q9: a withdrawn ORS added again through the normal journey is accredited again and holds no end date. Its
    // old answers stay, so a request that supplies none still grants.
    [Fact]
    public async Task ApprovedAdd_OfAWithdrawnOrs_ClearsItsEndDate()
    {
        var withdrawn = Site(2, GrantedOrsId, selected: false);
        withdrawn.ValidFrom = "2026-01-01T00:00:00Z";
        withdrawn.ValidTo = "2026-03-01T00:00:00.000Z";
        var application = await AccreditationAsync(registeredSite: withdrawn);
        await SubmittedRequestAsync(application);

        var response = await PushAsync("approved", Watermark.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var site = await LegacySiteAsync(application, 2);
        Assert.True(site.Selected);
        Assert.Null(site.ValidTo);
        Assert.Equal(SiteApprovalDate.Format(AccreditedFrom), site.ValidFrom);
        Assert.Equal(["R4"], site.OperationCodes);
        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    // A submitted, duly made request of one item for registered site 002, under its own work item.
    private async Task<Guid> SubmittedItemForSite2Async(AccreditationApplicationModel application, string changeType)
    {
        var workItemId = Guid.NewGuid();
        var inserted = await Requests.InsertAsync(
            new AccreditationChangeRequest
            {
                OrganisationId = OrganisationId,
                ApplicationId = application.Id.ToString(),
                RegistrationId = ReExRegistrationId,
                MaterialType = MaterialType.Steel,
                Year = 2026,
                Status = ChangeRequestStatus.Submitted,
                SubmittedAt = SubmittedAt,
                Sites =
                [
                    new ChangeRequestSite
                    {
                        ChangeType = changeType,
                        SiteId = 2,
                        OrsId = GrantedOrsId,
                        SiteName = "Site 002",
                        Status = ChangeItemStatus.DulyMade,
                        CaseManagementWorkItemId = workItemId,
                        CaseManagementStatusUpdatedAt = Watermark,
                    },
                ],
            },
            Ct
        );
        Assert.True(inserted);
        return workItemId;
    }

    // RA-676 AC07: an ORS approved by an in-year add, then withdrawn, keeps the date it was accredited from in the
    // model as in legacy. RA-667: the withdrawal leaves its interim sites alone, so added again they are exactly as
    // they were: the active ones active, and one the operator removed before the withdrawal still removed.
    [Fact]
    public async Task AddWithdrawAndAddAgain_KeepsTheValidFromAndLeavesTheInterimSitesAsTheyWere()
    {
        // Removed by the operator on the day the ORS is withdrawn on.
        var earlier = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var registered = Site(2, GrantedOrsId, selected: false);
        var gone = Interim(23, "003", "Old Hub");
        InterimSiteStatusHistory.Withdraw(gone, earlier);
        registered.InterimSites = [Interim(21, "001", "Lyon Hub"), Interim(22, "002", "Lille Hub"), gone];
        InterimSiteSync.SyncMirror(registered);
        var application = await AccreditationAsync(registeredSite: registered);
        var withdrawnOn = new DateOnly(2026, 6, 1);
        var addedAgainOn = new DateOnly(2026, 7, 1);

        var add = await SubmittedItemForSite2Async(application, AccreditationChangeRequest.AddOverseasSiteChangeType);
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", DecidedAt, workItemId: add)).StatusCode);
        var withdrawal = await SubmittedItemForSite2Async(
            application,
            AccreditationChangeRequest.WithdrawOverseasSiteChangeType
        );
        Assert.Equal(
            HttpStatusCode.OK,
            (await PushAsync("approved", DecidedAt, effectiveDate: withdrawnOn, workItemId: withdrawal)).StatusCode
        );

        // Withdrawn: the Accreditation entry that held the grant's date is gone, and the model keeps the date.
        var site = await LegacySiteAsync(application, 2);
        Assert.False(site.Selected);
        Assert.Equal(SiteApprovalDate.Format(AccreditedFrom), site.ValidFrom);
        var ors = await OrsAsync(GrantedOrsId);
        Assert.DoesNotContain(
            (await AccreditationEntityAsync(application)).AccreditationOverseasSites,
            e => e.OrsId == GrantedOrsId
        );
        var entry = (await ApplicationEntityAsync(application))
            .AsAccreditation()
            .ApplicationOverseasSites.Single(e => e.OverseasSiteId == ors.EntityId);
        Assert.Equal(SiteApprovalDate.Format(AccreditedFrom), entry.ValidFrom);
        Assert.Equal(InterimSiteStatus.Active, ModelInterim(ors, "001").Status);
        Assert.Equal(InterimSiteStatus.Active, ModelInterim(ors, "002").Status);
        Assert.Equal(InterimSiteStatus.Withdrawn, ModelInterim(ors, "003").Status);
        Assert.All(site.InterimSites.Where(i => i.SiteId != 23), i => Assert.Null(i.RemovedAt));
        Assert.Equal(earlier, site.InterimSites.Single(i => i.SiteId == 23).RemovedAt);
        var orsWithdrawn = ors;
        Assert.Empty(await ReconciliationDifferencesAsync());
        // RA-869: read the ORS back through the model projection alone (no legacy document). RA-667's withdrawal took
        // neither 001/002 nor 003, so the model holds nothing for a re-add to restore.
        Assert.Empty((await ProjectedSiteAsync(application, GrantedOrsId)).WithdrawnInterimSiteIds);

        var again = await SubmittedItemForSite2Async(application, AccreditationChangeRequest.AddOverseasSiteChangeType);
        Assert.Equal(
            HttpStatusCode.OK,
            (await PushAsync("approved", DecidedAt, effectiveDate: addedAgainOn, workItemId: again)).StatusCode
        );

        // Added again: the two active interim sites are still active and unchanged; 003 is still removed.
        var addedAt = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);
        site = await LegacySiteAsync(application, 2);
        Assert.True(site.Selected);
        Assert.Null(site.ValidTo);
        Assert.Equal(SiteApprovalDate.Format(addedAt), site.ValidFrom);
        Assert.Equal([21, 22, 23], site.InterimSites.Select(i => i.SiteId));
        Assert.All(
            site.InterimSites.Where(i => i.SiteId != 23),
            i =>
            {
                Assert.Null(i.RemovedAt);
                Assert.NotEqual(InterimSiteStatusHistory.Withdrawn, i.StatusHistory.LastOrDefault()?.Status);
            }
        );
        Assert.Equal(earlier, site.InterimSites.Single(i => i.SiteId == 23).RemovedAt);

        ors = await OrsAsync(GrantedOrsId);
        Assert.Equal(InterimSiteStatus.Active, ModelInterim(ors, "001").Status);
        Assert.Equal(InterimSiteStatus.Active, ModelInterim(ors, "002").Status);
        Assert.Equal(InterimSiteStatus.Withdrawn, ModelInterim(ors, "003").Status);
        Assert.Equal(
            orsWithdrawn.InterimSites.Select(i => (i.SiteNumber, i.Status, i.RemovedAt)),
            ors.InterimSites.Select(i => (i.SiteNumber, i.Status, i.RemovedAt))
        );
        // RA-869: added again, the projection holds nothing withdrawn-with-the-ORS (001/002 are active again; 003,
        // withdrawn on its own, is not the ORS withdrawal's to restore).
        Assert.Empty((await ProjectedSiteAsync(application, GrantedOrsId)).WithdrawnInterimSiteIds);
        entry = (await ApplicationEntityAsync(application))
            .AsAccreditation()
            .ApplicationOverseasSites.Single(e => e.OverseasSiteId == ors.EntityId);
        Assert.Null(entry.ValidFrom);
        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    // --- legacy data: an ORS withdrawn under the pre-RA-667 withdrawal grant ----------------------------------------

    private static readonly DateTime WithdrawnOn = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    // Registered ORS 002, withdrawn on 1 March with its three interim sites withdrawn that day: 001 and 002 with the
    // ORS by the withdrawal grant from before RA-667 (recorded in WithdrawnInterimSiteIds when given), 003 by an update.
    private static OverseasSiteModel WithdrawnBeforeRa667(params int[] withdrawnWithTheOrs)
    {
        var site = Site(2, GrantedOrsId, selected: false);
        site.ValidFrom = "2026-01-01T00:00:00.000Z";
        site.ValidTo = SiteApprovalDate.Format(WithdrawnOn);
        site.InterimSites = [Interim(21, "001", "Lyon Hub"), Interim(22, "002", "Lille Hub"), Interim(23, "003", "Old Hub")];
        foreach (var interim in site.InterimSites)
            InterimSiteStatusHistory.Withdraw(interim, WithdrawnOn);
        site.WithdrawnInterimSiteIds = [.. withdrawnWithTheOrs];
        InterimSiteSync.SyncMirror(site);
        return site;
    }

    // Legacy-data compatibility: added again, an ORS withdrawn under the pre-RA-667 grant gets back the interim sites
    // that withdrawal took, under their own numbers, in legacy and the model alike, and the list is cleared; 003,
    // withdrawn another way on the same day, stays withdrawn. Approved again, the grant writes nothing more.
    [Fact]
    public async Task ApprovedAdd_OfAnOrsWithdrawnBeforeRa667_RestoresTheInterimSitesItsWithdrawalTook()
    {
        var application = await AccreditationAsync(registeredSite: WithdrawnBeforeRa667(21, 22));
        await SubmittedRequestAsync(application);
        await MigrateAsync(application);
        var withdrawn = await OrsAsync(GrantedOrsId);
        Assert.All(withdrawn.InterimSites, i => Assert.Equal(InterimSiteStatus.Withdrawn, i.Status));
        // RA-869: the model alone yields the restore set: 001/002, which the ORS withdrawal took, not 003.
        Assert.Equal([21, 22], (await ProjectedSiteAsync(application, GrantedOrsId)).WithdrawnInterimSiteIds.Order());

        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", DecidedAt)).StatusCode);

        var site = await LegacySiteAsync(application, 2);
        Assert.True(site.Selected);
        Assert.Null(site.ValidTo);
        Assert.Empty(site.WithdrawnInterimSiteIds);
        Assert.Equal(["001", "002", "003"], site.InterimSites.Select(i => i.SiteNumber));
        Assert.All(
            site.InterimSites.Where(i => i.SiteId != 23),
            i =>
            {
                Assert.Null(i.RemovedAt);
                Assert.Equal(InterimSiteStatusHistory.Approved, i.StatusHistory[^1].Status);
                Assert.Equal(AccreditedFrom, i.StatusHistory[^1].RecordedAt);
            }
        );
        Assert.Equal(WithdrawnOn, site.InterimSites.Single(i => i.SiteId == 23).RemovedAt);
        var ors = await OrsAsync(GrantedOrsId);
        Assert.Equal(InterimSiteStatus.Active, ModelInterim(ors, "001").Status);
        Assert.Equal(InterimSiteStatus.Active, ModelInterim(ors, "002").Status);
        Assert.Equal(InterimSiteStatus.Withdrawn, ModelInterim(ors, "003").Status);
        Assert.Null(ModelInterim(ors, "001").RemovedAt);
        Assert.Empty((await ProjectedSiteAsync(application, GrantedOrsId)).WithdrawnInterimSiteIds);
        Assert.Empty(await ReconciliationDifferencesAsync());

        // A replay finds the ORS added and the list cleared: nothing more is written.
        var legacy = await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!);
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", DecidedAt.AddMinutes(5))).StatusCode);
        Assert.Equal(
            legacy!.Version,
            (await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!))!.Version
        );
        Assert.Equal(ors.Version, (await OrsAsync(GrantedOrsId)).Version);
    }

    // The restore commits with the rest of the grant or not at all: a failed sync rolls it back, list included, and the
    // retry restores the interim sites once.
    [Fact]
    public async Task ApprovedAdd_OfAnOrsWithdrawnBeforeRa667_RolledBackThenRetried_RestoresThemOnce()
    {
        var application = await AccreditationAsync(registeredSite: WithdrawnBeforeRa667(21, 22));
        await SubmittedRequestAsync(application);
        await MigrateAsync(application);
        _switches.FailSync = true;

        Assert.Equal(HttpStatusCode.InternalServerError, (await PushAsync("approved", DecidedAt)).StatusCode);

        var site = await LegacySiteAsync(application, 2);
        Assert.False(site.Selected);
        Assert.Equal([21, 22], site.WithdrawnInterimSiteIds);
        Assert.All(site.InterimSites, i => Assert.Equal(WithdrawnOn, i.RemovedAt));

        _switches.FailSync = false;
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", DecidedAt.AddMinutes(5))).StatusCode);

        site = await LegacySiteAsync(application, 2);
        Assert.Empty(site.WithdrawnInterimSiteIds);
        Assert.All(
            site.InterimSites.Where(i => i.SiteId != 23),
            i =>
            {
                Assert.Null(i.RemovedAt);
                Assert.Single(i.StatusHistory, h => h.RecordedAt == AccreditedFrom);
            }
        );
        var ors = await OrsAsync(GrantedOrsId);
        Assert.Equal(InterimSiteStatus.Active, ModelInterim(ors, "001").Status);
        Assert.Equal(InterimSiteStatus.Active, ModelInterim(ors, "002").Status);
        Assert.Equal(InterimSiteStatus.Withdrawn, ModelInterim(ors, "003").Status);
        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    // RA-667: a withdrawn ORS with no WithdrawnInterimSiteIds (withdrawn by RA-667's grant, which records none) keeps
    // its interim sites exactly as they were when added again, withdrawn ones included, in legacy and the model.
    [Fact]
    public async Task ApprovedAdd_OfAWithdrawnOrsWithNoWithdrawnInterimSiteIds_LeavesItsInterimSitesAlone()
    {
        var application = await AccreditationAsync(registeredSite: WithdrawnBeforeRa667());
        await SubmittedRequestAsync(application);
        await MigrateAsync(application);
        var before = await OrsAsync(GrantedOrsId);

        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", DecidedAt)).StatusCode);

        var site = await LegacySiteAsync(application, 2);
        Assert.True(site.Selected);
        Assert.All(
            site.InterimSites,
            i =>
            {
                Assert.Equal(WithdrawnOn, i.RemovedAt);
                Assert.Equal(InterimSiteStatusHistory.Withdrawn, i.StatusHistory[^1].Status);
            }
        );
        var ors = await OrsAsync(GrantedOrsId);
        Assert.All(ors.InterimSites, i => Assert.Equal(InterimSiteStatus.Withdrawn, i.Status));
        Assert.Equal(
            before.InterimSites.Select(i => (i.SiteNumber, i.Status, i.RemovedAt)),
            ors.InterimSites.Select(i => (i.SiteNumber, i.Status, i.RemovedAt))
        );
        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    // --- RA-667: an add's interim site changes ------------------------------------------------------------------

    // Registered ORS 002 with interim sites 001 and 002, added to the accreditation by a request that renames 001,
    // removes 002 and adds a new one.
    private async Task<AccreditationApplicationModel> SubmittedAddWithInterimChangesAsync()
    {
        var registered = Site(2, GrantedOrsId, selected: false);
        registered.InterimSites = [Interim(21, "001", "Lyon Hub"), Interim(22, "002", "Lille Hub")];
        InterimSiteSync.SyncMirror(registered);
        var application = await AccreditationAsync(registeredSite: registered);
        await SubmittedRequestAsync(application);
        var request = (await Requests.GetByCaseManagementWorkItemIdAsync(_workItemId, Ct))!;
        request.Sites.Single().InterimSiteChanges =
        [
            new InterimSiteChange
            {
                Action = InterimSiteChangeAction.Change,
                InterimSiteId = 21,
                Previous = InterimSiteDetails.From(registered.InterimSites[0]),
                Proposed = InterimSiteDetails.From(registered.InterimSites[0]) with { SiteName = "Lyon Hub Renamed" },
            },
            new InterimSiteChange
            {
                Action = InterimSiteChangeAction.Remove,
                InterimSiteId = 22,
                Previous = InterimSiteDetails.From(registered.InterimSites[1]),
            },
            new InterimSiteChange
            {
                Action = InterimSiteChangeAction.Add,
                Proposed = InterimSiteDetails.From(Interim(0, "", "Marseille Hub")),
            },
        ];
        Assert.True(await Requests.UpdateAsync(request, Ct));
        return application;
    }

    [Fact]
    public async Task ApprovedAdd_AppliesItsInterimSiteChangesToLegacyAndTheModel()
    {
        var application = await SubmittedAddWithInterimChangesAsync();
        await MigrateAsync(application);

        var response = await PushAsync("approved", DecidedAt);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await ItemAsync();
        Assert.Equal(ChangeItemStatus.Approved, item.Status);

        var site = await LegacySiteAsync(application, 2);
        Assert.True(site.Selected);
        Assert.Equal(SiteApprovalDate.Format(AccreditedFrom), site.ValidFrom);
        Assert.Equal("Lyon Hub Renamed", site.InterimSites.Single(i => i.SiteId == 21).SiteName);
        Assert.Null(site.InterimSites.Single(i => i.SiteId == 21).RemovedAt);
        Assert.Equal(AccreditedFrom, site.InterimSites.Single(i => i.SiteId == 22).RemovedAt);
        var added = Assert.Single(site.InterimSites, i => i.SiteName == "Marseille Hub");
        Assert.Equal("003", added.SiteNumber);
        Assert.Null(added.RemovedAt);
        Assert.Equal(added.SiteId, item.InterimSiteChanges.Single(c => c.Action == InterimSiteChangeAction.Add).InterimSiteId);

        var ors = await OrsAsync(GrantedOrsId);
        Assert.Equal("Lyon Hub Renamed", ModelInterim(ors, "001").SiteName);
        Assert.Equal(InterimSiteStatus.Active, ModelInterim(ors, "001").Status);
        Assert.Equal(InterimSiteStatus.Withdrawn, ModelInterim(ors, "002").Status);
        Assert.Equal(AccreditedFrom, ModelInterim(ors, "002").RemovedAt);
        Assert.Equal(InterimSiteStatus.Active, ModelInterim(ors, "003").Status);
        Assert.Equal("Marseille Hub", ModelInterim(ors, "003").SiteName);
        Assert.Contains(
            (await AccreditationEntityAsync(application)).AccreditationOverseasSites,
            e => e.OrsId == GrantedOrsId
        );
        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    [Fact]
    public async Task ApprovedAddWithInterimChangesAgain_WritesNothing()
    {
        var application = await SubmittedAddWithInterimChangesAsync();
        Assert.Equal(HttpStatusCode.OK, (await PushAsync("approved", DecidedAt)).StatusCode);
        var ors = await OrsAsync(GrantedOrsId);
        var legacy = await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!);

        var response = await PushAsync("approved", DecidedAt.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ors.Version, (await OrsAsync(GrantedOrsId)).Version);
        var after = await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!);
        Assert.Equal(legacy!.Version, after!.Version);
        Assert.Single(after.OverseasSites!.Sites.Single(s => s.SiteId == 2).InterimSites, i => i.SiteName == "Marseille Hub");
    }

    // Case Management numbers the added interim site on its case from the push's response, so a retried push, which
    // grants nothing, must answer the same number.
    [Fact]
    public async Task ApprovedAdd_ResponseNamesTheAddedInterimSitesNumber_AndARepeatAnswersItAgain()
    {
        var application = await SubmittedAddWithInterimChangesAsync();
        await MigrateAsync(application);
        var addition = (await ItemAsync()).InterimSiteChanges.Single(c => c.Action == InterimSiteChangeAction.Add);

        var granted = await PushAsync("approved", DecidedAt);
        var repeated = await PushAsync("approved", DecidedAt.AddMinutes(5));

        Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal("003", (await ItemAsync()).InterimSiteChanges.Single(c => c.ChangeId == addition.ChangeId).InterimSiteNumber);
        foreach (var response in new[] { granted, repeated })
        {
            var numbers = await InterimSiteNumbersAsync(response);
            Assert.Equal("003", numbers[addition.ChangeId]);
            Assert.All(numbers.Where(n => n.Key != addition.ChangeId), n => Assert.Null(n.Value));
        }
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

    // RA-667: an answer to a query on the interim site the add adds is how that site is created.
    [Fact]
    public async Task ApprovedAdd_CreatesAnAddedInterimSiteWithItsQueryAnswers()
    {
        var application = await SubmittedAddWithInterimChangesAsync();
        var request = (await Requests.GetByCaseManagementWorkItemIdAsync(_workItemId, Ct))!;
        var item = request.Sites.Single();
        var addition = item.InterimSiteChanges.Single(c => c.Action == InterimSiteChangeAction.Add);
        item.Answers.InterimSites =
        [
            new ChangeRequestInterimSiteAnswers
            {
                ChangeId = addition.ChangeId,
                SiteName = "Marseille Hub Corrected",
                ContactEmail = "corrected@example.com",
            },
        ];
        Assert.True(await Requests.UpdateAsync(request, Ct));
        await MigrateAsync(application);

        var response = await PushAsync("approved", DecidedAt);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var site = await LegacySiteAsync(application, 2);
        var added = Assert.Single(site.InterimSites, i => i.SiteNumber == "003");
        Assert.Equal("Marseille Hub Corrected", added.SiteName);
        Assert.Equal("corrected@example.com", added.ContactEmail);
        Assert.Equal("France", added.Country);
        Assert.Equal(["R3", "R13"], added.OperationCodes);
        Assert.DoesNotContain(site.InterimSites, i => i.SiteName == "Marseille Hub");
        var ors = await OrsAsync(GrantedOrsId);
        Assert.Equal("Marseille Hub Corrected", ModelInterim(ors, "003").SiteName);
        Assert.Equal(
            "Marseille Hub Corrected",
            (await ItemAsync()).InterimSiteChanges.Single(c => c.Action == InterimSiteChangeAction.Add).Proposed!.SiteName
        );
        Assert.Empty(await ReconciliationDifferencesAsync());
    }

    // An interim site change that no longer fits the ORS refuses the whole grant before anything is written.
    [Fact]
    public async Task ApprovedAdd_InterimSiteGoneSinceSubmit_IsRefusedAndWritesNothing()
    {
        var application = await SubmittedAddWithInterimChangesAsync();
        var stored = (await Applications.GetByIdAsync(OrganisationId, application.Id.ToString()!))!;
        var registered = stored.OverseasSites!.Sites.Single(s => s.SiteId == 2);
        InterimSiteStatusHistory.Withdraw(registered.InterimSites.Single(i => i.SiteId == 21), Watermark);
        InterimSiteSync.SyncMirror(registered);
        Assert.NotNull(await Applications.UpdateAsync(stored));

        var response = await PushAsync("approved", DecidedAt);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var site = await LegacySiteAsync(application, 2);
        Assert.False(site.Selected);
        Assert.DoesNotContain(site.InterimSites, i => i.SiteName == "Marseille Hub");
    }

    // --- switchable stand-ins -------------------------------------------------------------------------------------

    private sealed class Switches
    {
        public volatile bool FailSync;
        public volatile bool LoseItemUpdates;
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

    private sealed class SwitchableRequests(IChangeRequestPersistence inner, Switches switches)
        : IChangeRequestPersistence
    {
        public Task<AccreditationChangeRequest?> GetDraftAsync(
            string organisationId,
            string applicationId,
            CancellationToken ct = default
        ) => inner.GetDraftAsync(organisationId, applicationId, ct);

        public Task<List<AccreditationChangeRequest>> ListAsync(
            string organisationId,
            string applicationId,
            CancellationToken ct = default
        ) => inner.ListAsync(organisationId, applicationId, ct);

        public Task<List<AccreditationChangeRequest>> ListForRegistrationAsync(
            string organisationId,
            string registrationId,
            MaterialType materialType,
            CancellationToken ct = default
        ) => inner.ListForRegistrationAsync(organisationId, registrationId, materialType, ct);

        public Task<AccreditationChangeRequest?> GetDraftForRegistrationAsync(
            string organisationId,
            string registrationId,
            MaterialType materialType,
            CancellationToken ct = default
        ) => inner.GetDraftForRegistrationAsync(organisationId, registrationId, materialType, ct);

        public Task<AccreditationChangeRequest?> GetByCaseManagementWorkItemIdAsync(
            Guid workItemId,
            CancellationToken ct = default,
            IClientSessionHandle? session = null
        ) => inner.GetByCaseManagementWorkItemIdAsync(workItemId, ct, session);

        public Task<bool> InsertAsync(AccreditationChangeRequest request, CancellationToken ct = default) =>
            inner.InsertAsync(request, ct);

        public Task<bool> UpdateAsync(
            AccreditationChangeRequest request,
            CancellationToken ct = default,
            IClientSessionHandle? session = null
        ) => switches.LoseItemUpdates ? Task.FromResult(false) : inner.UpdateAsync(request, ct, session);

        public Task<bool> DeleteDraftAsync(AccreditationChangeRequest request, CancellationToken ct = default) =>
            inner.DeleteDraftAsync(request, ct);
    }
}
