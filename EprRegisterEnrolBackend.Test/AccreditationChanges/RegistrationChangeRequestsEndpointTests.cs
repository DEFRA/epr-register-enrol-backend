using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Organisation.Services;
using EprRegisterEnrolBackend.ReEx;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using NSubstitute;
using NSubstitute.ClearExtensions;
using NSubstitute.ExceptionExtensions;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-697: a registration-only operator's change requests, read by organisation, registration and material for the
// backend clock's year, with the registration's domain-model ORSs as its sites. Through the real host and auth
// pipeline against an ephemeral Mongo, with the domain model's Expand flag both off and on. The Expand-on runs are
// outside Development; the Expand-off runs use Development, because elsewhere the in-year changes flag needs
// DomainModel:DualWrite, which needs Expand.
// The stub ReEx registry's org 50003 (Delta Green) holds registration Reg50003.
// A host per test starts the app's startup work against the shared mongod over and over, so the class keeps one app
// per setting (see Fixture), all over one database, and every test starts from that database as startup left it.
public sealed partial class RegistrationChangeRequestsEndpointTests(
    RegistrationChangeRequestsEndpointTests.Fixture fixture
) : IClassFixture<RegistrationChangeRequestsEndpointTests.Fixture>, IAsyncLifetime
{
    private const string FrontendSecret = "integration-frontend-secret";
    private const string Org = "50003";
    private const int Year = 2026;
    private static readonly string RegistrationId = FakeOrganisationPersistence.Reg50003.ToString();
    private static readonly string Path =
        $"/api/v1/accreditation-changes/{Org}/registrations/{RegistrationId}/plastic";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ChangeInfo Imported = new() { Reason = ChangeReason.ReExImport };

    public async ValueTask InitializeAsync()
    {
        CaseWorking.ClearSubstitute(ClearOptions.All);
        await fixture.Snapshot.RestoreAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // The case-working adapter of the apps from Factory(caseWorkingSubstitute: true), reset before every test.
    private ICaseWorkingApiAdapter CaseWorking => fixture.CaseWorking;

    // The class's app for these settings. The apps are kept for the class, so a test never disposes one.
    // caseWorkingSubstitute: Case Management is the CaseWorking substitute rather than the stub.
    private WebApplicationFactory<Program> Factory(
        bool expandEnabled = true,
        bool inYearChangesEnabled = true,
        string currentYearOverride = "0",
        bool caseWorkingSubstitute = false
    ) => fixture.App(new AppSettings(expandEnabled, inYearChangesEnabled, currentYearOverride, caseWorkingSubstitute));

    public readonly record struct AppSettings(
        bool ExpandEnabled,
        bool InYearChangesEnabled,
        string CurrentYearOverride,
        bool CaseWorkingSubstitute
    );

    /// <summary>
    /// The class's apps, one per <see cref="AppSettings"/>, each started on first use and kept until the class ends, all
    /// over the one database the first app created.
    /// </summary>
    public sealed class Fixture : IAsyncLifetime
    {
        private readonly MongoIntegrationFixture _mongo;
        private readonly Dictionary<AppSettings, EphemeralMongoTestFactory> _apps = [];

        public Fixture(MongoIntegrationFixture mongo) => _mongo = mongo;

        public ICaseWorkingApiAdapter CaseWorking { get; } = Substitute.For<ICaseWorkingApiAdapter>();

        public DatabaseSnapshot Snapshot { get; private set; } = null!;

        private string? _databaseName;

        public async ValueTask InitializeAsync()
        {
            var app = App(new AppSettings(true, true, "0", false));
            Snapshot = await DatabaseSnapshot.CaptureAsync(app, _databaseName!);
        }

        public WebApplicationFactory<Program> App(AppSettings settings)
        {
            if (_apps.TryGetValue(settings, out var app))
            {
                return app;
            }

            app = New(settings);
            _databaseName ??= app.DatabaseName;
            _apps[settings] = app;
            return app;
        }

        // The app with the settings of the given one, but with the CaseWorking substitute as Case Management.
        public WebApplicationFactory<Program> WithCaseWorkingSubstitute(WebApplicationFactory<Program> app) =>
            App(_apps.Single(a => a.Value == app).Key with { CaseWorkingSubstitute = true });

        private EphemeralMongoTestFactory New(AppSettings settings) =>
            new(
                _mongo,
                "registration_change_requests",
                settings.ExpandEnabled ? Environments.Production : Environments.Development,
                new Dictionary<string, string?>
                {
                    [FeatureFlags.CurrentYearOverrideKey] = settings.CurrentYearOverride,
                    ["AUTH_SHARED_SECRET:FRONTEND"] = FrontendSecret,
                    ["AUTH_SHARED_SECRET:MANAGEMENT_BE"] = "integration-management-be-secret",
                    ["CaseWorking:UseStub"] = "true",
                    ["ReExApi:UseStub"] = "true",
                    ["DomainModel:ExpandEnabled"] = settings.ExpandEnabled ? "true" : "false",
                    ["DomainModel:DualWrite"] = settings.ExpandEnabled ? "true" : "false",
                    [FeatureFlags.InYearChangesEnabledKey] = settings.InYearChangesEnabled ? "true" : "false",
                },
                _databaseName,
                builder =>
                    builder.ConfigureServices(services =>
                    {
                        services.AddSingleton<TimeProvider>(
                            new TestClock(new DateTime(Year, 9, 1, 9, 0, 0, DateTimeKind.Utc))
                        );
                        if (settings.CaseWorkingSubstitute)
                        {
                            services.AddSingleton(CaseWorking);
                        }
                    })
            );

        // The database is dropped when the last app over it is disposed.
        public async ValueTask DisposeAsync()
        {
            foreach (var app in _apps.Values)
            {
                await app.DisposeAsync();
            }
        }
    }

    private static HttpClient FrontendClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            FrontendSecret
        );
        return client;
    }

    private static async Task<RegistrationEntity> SeedRegistration(
        WebApplicationFactory<Program> factory,
        RegistrationStatus status = RegistrationStatus.Approved,
        WasteProcessingKind kind = WasteProcessingKind.Exporter,
        MaterialType material = MaterialType.Plastic
    ) =>
        await factory
            .Services.GetRequiredService<RegistrationVersionStore>()
            .Versions.InsertAsync(
                new RegistrationEntity
                {
                    OrganisationId = ObjectId.GenerateNewId(),
                    ReExRegistrationId = RegistrationId,
                    RegistrationNumber = "R26EX0500030001PL",
                    Status = status,
                    WasteProcessingType = kind,
                    Material = material,
                },
                Imported,
                cancellationToken: Ct
            );

    private static OverseasSiteEntity Ors(
        ObjectId registrationId,
        string orsId,
        string siteName,
        OverseasSiteStatus status = OverseasSiteStatus.Active,
        params InterimSiteEntry[] interimSites
    ) =>
        new()
        {
            RegistrationId = registrationId,
            OrsId = orsId,
            SiteName = siteName,
            FormattedAddress = $"{siteName} Street, Portugal",
            Address = new PostalAddress { Line1 = $"{siteName} Street", TownOrCity = "Porto", Country = "Portugal" },
            Country = "Portugal",
            IsEu = true,
            IsOecd = true,
            Coordinates = "41.1579, -8.6291",
            Contact = new ContactPerson { FullName = "Rui Costa", Email = "rui@example.com", Phone = "+351 1" },
            OperationCodes = ["R3"],
            BaselOecdCodes = ["B3011", "B3010"],
            RepatriatedLoads = "Returned to the UK.",
            ConditionsOfExport = true,
            Status = status,
            InterimSites = [.. interimSites],
        };

    private static InterimSiteEntry Interim(
        string siteNumber,
        string siteName,
        InterimSiteStatus status = InterimSiteStatus.Active
    ) =>
        new()
        {
            SiteNumber = siteNumber,
            SiteName = siteName,
            Address = new PostalAddress { Line1 = "1 Quay", TownOrCity = "Vigo", Country = "Spain" },
            Contact = new ContactPerson { FullName = "Ana Ruiz", Email = "ana@example.com", Phone = "+34 1" },
            OperationCodes = ["R13"],
            Status = status,
        };

    private static async Task SeedOrs(WebApplicationFactory<Program> factory, params OverseasSiteEntity[] sites)
    {
        var versions = factory.Services.GetRequiredService<OverseasSiteVersionStore>().Versions;
        foreach (var site in sites)
            await versions.InsertAsync(site, Imported, cancellationToken: Ct);
    }

    private static AccreditationChangeRequest Request(
        int day,
        params (string OrsId, ChangeItemStatus Status)[] items
    ) =>
        new()
        {
            OrganisationId = Org,
            ApplicationId = null,
            RegistrationId = RegistrationId,
            MaterialType = MaterialType.Plastic,
            Year = Year,
            Status = items.Any(i => i.Status == ChangeItemStatus.InProgress)
                ? ChangeRequestStatus.InProgress
                : ChangeRequestStatus.Submitted,
            CreatedAt = new DateTime(Year, 3, day, 9, 0, 0, DateTimeKind.Utc),
            Sites =
            [
                .. items.Select(i => new ChangeRequestSite
                {
                    ChangeType = AccreditationChangeRequest.UpdateOverseasSiteChangeType,
                    SiteId = int.Parse(i.OrsId),
                    OrsId = i.OrsId,
                    SiteName = $"ORS {i.OrsId}",
                    Status = i.Status,
                }),
            ],
        };

    private static async Task SeedRequests(
        WebApplicationFactory<Program> factory,
        params AccreditationChangeRequest[] requests
    )
    {
        var store = factory.Services.GetRequiredService<IChangeRequestPersistence>();
        foreach (var request in requests)
            (await store.InsertAsync(request, Ct)).Should().BeTrue();
    }

    private static async Task<JsonElement> GetView(HttpClient client, string? path = null)
    {
        var response = await client.GetAsync(path ?? Path, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
    }

    private static List<string?> RequestIds(JsonElement view) =>
        view.GetProperty("requests").EnumerateArray().Select(r => r.GetProperty("requestId").GetString()).ToList();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForAnExporter_ListsItsActiveOrsRecordsAsRegisteredSitesWithInterimSites(bool expandEnabled)
    {
        var factory = Factory(expandEnabled);
        using var client = FrontendClient(factory);
        var registration = await SeedRegistration(factory);
        await SeedOrs(
            factory,
            Ors(registration.EntityId, "012", "Porto Plasticos", interimSites: [Interim("001", "Vigo Store"), Interim("002", "Gone Store", InterimSiteStatus.Withdrawn)]),
            Ors(registration.EntityId, "003", "Braga Reciclagem"),
            Ors(registration.EntityId, "004", "Proposed Only", OverseasSiteStatus.Proposed),
            Ors(registration.EntityId, "005", "Discarded", OverseasSiteStatus.Discarded),
            Ors(ObjectId.GenerateNewId(), "006", "Another Registration's")
        );

        var view = await GetView(client);

        view.GetProperty("organisationId").GetString().Should().Be(Org);
        view.GetProperty("applicationId").ValueKind.Should().Be(JsonValueKind.Null);
        view.GetProperty("accreditationReference").ValueKind.Should().Be(JsonValueKind.Null);
        view.GetProperty("organisationName").GetString().Should().Be("Delta Green Ltd");
        view.GetProperty("registrationId").GetString().Should().Be(RegistrationId);
        view.GetProperty("registrationReference").GetString().Should().Be("R26EX0500030001PL");
        view.GetProperty("materialType").GetString().Should().Be("Plastic");
        view.GetProperty("year").GetInt32().Should().Be(Year);

        var sites = view.GetProperty("sites").EnumerateArray().ToList();
        sites.Select(s => (s.GetProperty("siteId").GetInt32(), s.GetProperty("orsId").GetString(), s.GetProperty("accreditationStatus").GetString()))
            .Should()
            .Equal((3, "003", "Registered"), (12, "012", "Registered"));
        var porto = sites[1].GetProperty("site");
        porto.GetProperty("siteId").GetInt32().Should().Be(12);
        porto.GetProperty("siteName").GetString().Should().Be("Porto Plasticos");
        porto.GetProperty("siteAddress").GetString().Should().Be("Porto Plasticos Street, Portugal");
        porto.GetProperty("addressLine1").GetString().Should().Be("Porto Plasticos Street");
        porto.GetProperty("townOrCity").GetString().Should().Be("Porto");
        porto.GetProperty("country").GetString().Should().Be("Portugal");
        porto.GetProperty("coordinates").GetString().Should().Be("41.1579, -8.6291");
        porto.GetProperty("contactName").GetString().Should().Be("Rui Costa");
        porto.GetProperty("contactEmail").GetString().Should().Be("rui@example.com");
        porto.GetProperty("contactPhone").GetString().Should().Be("+351 1");
        porto.GetProperty("operationCodes")[0].GetString().Should().Be("R3");
        porto.GetProperty("code1").GetString().Should().Be("B3011");
        porto.GetProperty("code2").GetString().Should().Be("B3010");
        porto.GetProperty("repatriatedLoads").GetString().Should().Be("Returned to the UK.");
        porto.GetProperty("conditionsOfExport").GetBoolean().Should().BeTrue();
        porto.GetProperty("selected").GetBoolean().Should().BeFalse();
        // RA-676: a withdrawn interim site is listed too, so a withdrawn ORS still shows the ones it lost.
        var interimSites = porto.GetProperty("interimSites").EnumerateArray().ToList();
        interimSites.Select(i => i.GetProperty("siteName").GetString()).Should().Equal("Vigo Store", "Gone Store");
        var interim = interimSites[0];
        interim.GetProperty("siteNumber").GetString().Should().Be("001");
        interim.GetProperty("siteName").GetString().Should().Be("Vigo Store");
        interim.GetProperty("country").GetString().Should().Be("Spain");
        interim.GetProperty("contactName").GetString().Should().Be("Ana Ruiz");
        interim.GetProperty("operationCodes")[0].GetString().Should().Be("R13");
        // RA-667: with its Basel/OECD codes and rejected-loads arrangements.
        sites[1].GetProperty("lockedFields").GetArrayLength().Should().Be(6);
        view.GetProperty("activeRequest").ValueKind.Should().Be(JsonValueKind.Null);
        view.GetProperty("requests").GetArrayLength().Should().Be(0);
        view.GetProperty("pendingOrsIds").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task ForAReprocessor_HasNoSitesButListsItsRequests()
    {
        var factory = Factory();
        using var client = FrontendClient(factory);
        var registration = await SeedRegistration(factory, kind: WasteProcessingKind.Reprocessor);
        await SeedOrs(factory, Ors(registration.EntityId, "001", "Not An Exporter's"));
        var request = Request(1, ("001", ChangeItemStatus.Submitted));
        await SeedRequests(factory, request);

        var view = await GetView(client);

        view.GetProperty("sites").GetArrayLength().Should().Be(0);
        RequestIds(view).Should().Equal(request.RequestId);
    }

    // RA-659: every request of the registration and material, whichever accreditation (if any) it holds and whatever
    // its year: a registration has no year.
    [Fact]
    public async Task ListsEveryRequestOfThatRegistrationAndMaterial_NewestFirst()
    {
        var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var older = Request(1, ("001", ChangeItemStatus.Approved));
        var newer = Request(2, ("002", ChangeItemStatus.Rejected));
        var accreditations = Request(3, ("001", ChangeItemStatus.Submitted));
        accreditations.ApplicationId = ObjectId.GenerateNewId().ToString();
        var lastYears = Request(4, ("001", ChangeItemStatus.Submitted));
        lastYears.Year = Year - 1;
        var otherRegistrations = Request(5, ("001", ChangeItemStatus.Submitted));
        otherRegistrations.RegistrationId = FakeOrganisationPersistence.Reg50002.ToString();
        var otherMaterials = Request(6, ("001", ChangeItemStatus.Submitted));
        otherMaterials.MaterialType = MaterialType.Glass;
        var otherOrgs = Request(7, ("001", ChangeItemStatus.Submitted));
        otherOrgs.OrganisationId = "50011";
        await SeedRequests(factory, older, newer, accreditations, lastYears, otherRegistrations, otherMaterials, otherOrgs);

        var view = await GetView(client);

        RequestIds(view).Should().Equal(lastYears.RequestId, accreditations.RequestId, newer.RequestId, older.RequestId);
    }

    // The same active-item rule as the accreditation view: an item not yet decided holds its site; granted,
    // refused and withdrawn ones do not. A registration-only draft is the active request.
    [Fact]
    public async Task PendingStatusesFollowTheActiveItemRule()
    {
        var factory = Factory();
        using var client = FrontendClient(factory);
        var registration = await SeedRegistration(factory);
        await SeedOrs(
            factory,
            Ors(registration.EntityId, "001", "Queried"),
            Ors(registration.EntityId, "002", "Granted"),
            Ors(registration.EntityId, "003", "Drafted"),
            Ors(registration.EntityId, "004", "Untouched")
        );
        var submitted = Request(1, ("001", ChangeItemStatus.Queried), ("002", ChangeItemStatus.Approved));
        var draft = Request(2, ("003", ChangeItemStatus.InProgress));
        await SeedRequests(factory, submitted, draft);

        var view = await GetView(client);

        view.GetProperty("sites")
            .EnumerateArray()
            .Select(s => (
                s.GetProperty("orsId").GetString(),
                s.GetProperty("pendingRequestId").GetString(),
                s.GetProperty("pendingRequestStatus").GetString()
            ))
            .Should()
            .Equal(
                ("001", submitted.RequestId, "Submitted"),
                ("002", null, null),
                ("003", draft.RequestId, "InProgress"),
                ("004", null, null)
            );
        view.GetProperty("pendingOrsIds").EnumerateArray().Select(e => e.GetString()).Should().BeEquivalentTo("001", "003");
        view.GetProperty("activeRequest").GetProperty("requestId").GetString().Should().Be(draft.RequestId);
        var item = view.GetProperty("requests")[1].GetProperty("sites")[0];
        item.GetProperty("status").GetString().Should().Be("Queried");
        item.GetProperty("changeType").GetString().Should().Be("update-overseas-site");
    }

    // ---------------------------------------------------------------- RA-659 the registration's draft

    private static readonly string DraftPath = $"{Path}/requests/current";
    private static readonly string SubmitPath = $"{Path}/requests/current/submit";

    private static object Declaration => new { fullName = "Jane Smith", jobTitle = "Director" };

    // A complete registration-only draft: one new ORS, which belongs to no accreditation and costs nothing.
    private static AccreditationChangeRequest NewOrsDraft() =>
        new()
        {
            OrganisationId = Org,
            ApplicationId = null,
            RegistrationId = RegistrationId,
            MaterialType = MaterialType.Plastic,
            Year = Year,
            Sites =
            [
                new ChangeRequestSite
                {
                    ChangeType = AccreditationChangeRequest.AddNewOverseasSiteChangeType,
                    SiteId = 9,
                    OrsId = "009",
                    SiteName = "New Site",
                    Selected = false,
                    Answers = new ChangeRequestSiteAnswers
                    {
                        SiteName = "New Site",
                        AddressLine1 = "1 Rua Nova",
                        TownOrCity = "Porto",
                        Country = "Portugal",
                        Coordinates = "41.1579, -8.6291",
                        ContactName = "Rui Costa",
                        ContactEmail = "rui@example.com",
                        OperationCodes = ["R3"],
                    },
                },
            ],
        };

    [Fact]
    public async Task GetDraft_ReturnsTheRegistrationsDraft()
    {
        var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var draft = NewOrsDraft();
        await SeedRequests(factory, Request(1, ("001", ChangeItemStatus.Submitted)), draft);

        var view = await GetView(client, DraftPath);

        view.GetProperty("requestId").GetString().Should().Be(draft.RequestId);
        var item = view.GetProperty("sites").EnumerateArray().Should().ContainSingle().Subject;
        item.GetProperty("changeType").GetString().Should().Be("add-new-overseas-site");
        item.GetProperty("accreditationApplicationId").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task GetDraft_NoDraft_Returns404()
    {
        var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedRequests(factory, Request(1, ("001", ChangeItemStatus.Submitted)));

        (await client.GetAsync(DraftPath, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // The registration's draft is reached only as the registration view is: not for another material.
    [Fact]
    public async Task GetDraft_ForAnotherMaterial_Returns404()
    {
        var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedRequests(factory, NewOrsDraft());

        (await client.GetAsync(DraftPath.Replace("/plastic/", "/glass/"), Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    // A draft holding no accreditation is sent with the registration as its applicant, and costs nothing, so needs
    // no payment reference. Its item carries no accreditation application id.
    [Fact]
    public async Task Submit_RegistrationOnlyDraft_SendsTheRegistrationAsTheApplicantWithNoPaymentReference()
    {
        var baseFactory = Factory();
        var caseWorking = Substitute.For<ICaseWorkingApiAdapter>();
        ChangeRequestApplicant? sentApplicant = null;
        caseWorking
            .SubmitChangeRequestAsync(
                Arg.Any<AccreditationChangeRequest>(),
                Arg.Do<ChangeRequestApplicant>(applicant => sentApplicant = applicant),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ChangeRequestSubmissionResult([new SiteWorkItemResult(9, "IYC-ORS-2026-00001", Guid.NewGuid())], ["SUB-2026-0001"]));
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton(caseWorking))
        );
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var draft = NewOrsDraft();
        await SeedRequests(factory, draft);

        var response = await client.PostAsJsonAsync(SubmitPath, Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        sentApplicant.Should().BeEquivalentTo(
            new ChangeRequestApplicant(null, "Delta Green Ltd", "R26EX0500030001PL", null, "exporter", 50003)
        );
        var stored = (await factory.Services.GetRequiredService<IChangeRequestPersistence>()
            .ListForRegistrationAsync(Org, RegistrationId, MaterialType.Plastic, Ct)).Single();
        stored.RequestId.Should().Be(draft.RequestId);
        stored.Status.Should().Be(ChangeRequestStatus.Submitted);
        stored.PaymentReference.Should().BeNull();
        stored.Sites.Single().CaseManagementReference.Should().Be("IYC-ORS-2026-00001");
        stored.AccreditationApplicationIdOf(stored.Sites.Single()).Should().BeNull();
    }

    // All or nothing: Case Management failing reopens the draft, as the accreditation's submit does.
    [Fact]
    public async Task Submit_CaseManagementFails_Returns503AndReopensTheDraft()
    {
        var baseFactory = Factory();
        var caseWorking = Substitute.For<ICaseWorkingApiAdapter>();
        caseWorking
            .SubmitChangeRequestAsync(
                Arg.Any<AccreditationChangeRequest>(),
                Arg.Any<ChangeRequestApplicant>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new HttpRequestException("down", null, HttpStatusCode.InternalServerError));
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton(caseWorking))
        );
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedRequests(factory, NewOrsDraft());

        var response = await client.PostAsJsonAsync(SubmitPath, Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var stored = await factory.Services.GetRequiredService<IChangeRequestPersistence>()
            .GetDraftForRegistrationAsync(Org, RegistrationId, MaterialType.Plastic, Ct);
        stored!.Status.Should().Be(ChangeRequestStatus.InProgress);
        stored.Sites.Single().Status.Should().Be(ChangeItemStatus.InProgress);
    }

    [Fact]
    public async Task Submit_NoDraft_Returns404()
    {
        var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);

        (await client.PostAsJsonAsync(SubmitPath, Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Submit_MissingDeclaration_Returns400AndStaysInProgress()
    {
        var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedRequests(factory, NewOrsDraft());

        var response = await client.PostAsJsonAsync(SubmitPath, new { fullName = "", jobTitle = "" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await factory.Services.GetRequiredService<IChangeRequestPersistence>()
            .GetDraftForRegistrationAsync(Org, RegistrationId, MaterialType.Plastic, Ct))
            .Should()
            .NotBeNull();
    }

    [Fact]
    public async Task Submit_RegistrationNotApproved_Returns409()
    {
        var baseFactory = Factory();
        using var factory = baseFactory.WithReExRegistrationStatus("cancelled");
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedRequests(factory, NewOrsDraft());

        (await client.PostAsJsonAsync(SubmitPath, Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task UnknownRegistration_Returns404()
    {
        var factory = Factory();
        using var client = FrontendClient(factory);

        (await client.GetAsync(Path, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // RA-885: ReEx's status decides, whatever the domain model's copy says.
    [Theory]
    [InlineData("created")]
    [InlineData("rejected")]
    [InlineData("cancelled")]
    public async Task RegistrationNotApprovedInReEx_Returns409(string reExStatus)
    {
        var baseFactory = Factory();
        using var factory = baseFactory.WithReExRegistrationStatus(reExStatus);
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);

        (await client.GetAsync(Path, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    // RA-885: approved in ReEx after the seed copied Created.
    [Fact]
    public async Task RegistrationApprovedInReEx_StoredAsCreated_ReturnsTheView()
    {
        var baseFactory = Factory();
        using var factory = baseFactory.WithReExRegistrationStatus("approved");
        using var client = FrontendClient(factory);
        await SeedRegistration(factory, RegistrationStatus.Created);

        (await client.GetAsync(Path, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // RA-885: a status ReEx doesn't have, or none, is bad data from the master and fails, whatever the domain model's
    // copy says: that copy is what goes stale, so it never passes the Approved gate in ReEx's place.
    [Theory]
    [InlineData("suspended", RegistrationStatus.Approved)]
    [InlineData("suspended", RegistrationStatus.Created)]
    [InlineData(null, RegistrationStatus.Approved)]
    public async Task ReExStatusMissingOrUnrecognised_Returns500(string? reExStatus, RegistrationStatus stored)
    {
        var baseFactory = Factory();
        using var factory = baseFactory.WithReExRegistrationStatus(reExStatus);
        using var client = FrontendClient(factory);
        await SeedRegistration(factory, stored);

        (await client.GetAsync(Path, Ct)).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    // Fails closed: with no answer from ReEx on whether the organisation holds the registration there is no view,
    // 502 for an upstream failure and 503 for any other, as the accreditation application endpoints answer.
    [Theory]
    [InlineData(ReExErrorKind.ServerError, HttpStatusCode.BadGateway)]
    [InlineData(ReExErrorKind.Timeout, HttpStatusCode.BadGateway)]
    [InlineData(ReExErrorKind.AuthError, HttpStatusCode.ServiceUnavailable)]
    [InlineData(ReExErrorKind.ClientError, HttpStatusCode.ServiceUnavailable)]
    public async Task ReExFailing_FailsTheView(ReExErrorKind kind, HttpStatusCode expected)
    {
        var baseFactory = Factory();
        using var factory = baseFactory.WithReExFailing(kind);
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);

        (await client.GetAsync(Path, Ct)).StatusCode.Should().Be(expected);
    }

    // An ORS without a numeric ORS id cannot be keyed as a site, so it is left out, but not silently: a warning
    // says how many were left out for which registration, and nothing about the sites themselves.
    [Fact]
    public async Task AnOrsWithoutANumericOrsId_IsLeftOutWithAWarning()
    {
        var logs = new CapturingLoggerFactory();
        var baseFactory = Factory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<ILoggerFactory>(logs))
        );
        using var client = FrontendClient(factory);
        var registration = await SeedRegistration(factory);
        await SeedOrs(
            factory,
            Ors(registration.EntityId, "003", "Braga Reciclagem"),
            Ors(registration.EntityId, "ORS-X", "Unkeyable Site")
        );

        var view = await GetView(client);

        view.GetProperty("sites").EnumerateArray().Select(s => s.GetProperty("orsId").GetString())
            .Should()
            .Equal("003");
        var warning = logs.Entries.Should()
            .ContainSingle(e => e.LogLevel == LogLevel.Warning && e.Message.Contains("numeric ORS id"))
            .Subject;
        warning.Message.Should().Contain("Left 1 ").And.Contain(RegistrationId).And.NotContain("Unkeyable");
    }

    // As the registration status endpoint: the URL's organisation must hold the registration.
    [Fact]
    public async Task ForAnOrganisationThatDoesNotHoldTheRegistration_Returns404()
    {
        var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);

        (await client.GetAsync(Path.Replace($"/{Org}/", "/50011/"), Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("glass")]
    [InlineData("not-a-material")]
    public async Task ForAnotherMaterial_Returns404(string material)
    {
        var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);

        (await client.GetAsync(Path.Replace("/plastic", $"/{material}"), Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task MaterialIsCaseInsensitive()
    {
        var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);

        await GetView(client, Path.Replace("/plastic", "/Plastic"));
    }

    [Fact]
    public async Task InYearChangesFlagOff_Returns404()
    {
        var factory = Factory(inYearChangesEnabled: false);
        using var client = FrontendClient(factory);

        (await client.GetAsync(Path, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task WithoutTheFrontendSecret_IsRejected()
    {
        var factory = Factory();
        using var client = factory.CreateClient();

        (await client.GetAsync(Path, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
