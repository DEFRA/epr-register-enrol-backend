using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApi;
using EprRegisterEnrolBackend.AdminApi;
using EprRegisterEnrolBackend.TestData;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Endpoints;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.CdpUploader.Config;
using EprRegisterEnrolBackend.CdpUploader.Services;
using EprRegisterEnrolBackend.Config;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.Organisation.Endpoints;
using EprRegisterEnrolBackend.OrsIdAlignment;
using EprRegisterEnrolBackend.Payments;
using EprRegisterEnrolBackend.ReEx;
using EprRegisterEnrolBackend.ReEx.Config;
using EprRegisterEnrolBackend.Registrations;
using EprRegisterEnrolBackend.StubPersistence.Endpoints;
using EprRegisterEnrolBackend.StubPersistence.Services;
using EprRegisterEnrolBackend.Utils;
using EprRegisterEnrolBackend.Utils.Health;
using EprRegisterEnrolBackend.Utils.Http;
using EprRegisterEnrolBackend.Utils.Logging;
using EprRegisterEnrolBackend.Utils.Mongo;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using MongoDB.Driver;
using MongoDB.Driver.Authentication.AWS;
using Serilog;

var app = CreateWebApplication(args);
await app.RunAsync();
return;

[ExcludeFromCodeCoverage]
static WebApplication CreateWebApplication(string[] args)
{
    var builder = WebApplication.CreateBuilder(args);
    ConfigureBuilder(builder);

    // Suppress the "Server: Kestrel" response header. It's a minor
    // fingerprinting aid with no direct exploit path, but there's no
    // reason to advertise the server stack (pentest 2026-08-08, L4).
    builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

    var app = builder.Build();
    return SetupApplication(app);
}

[ExcludeFromCodeCoverage]
static void ConfigureBuilder(WebApplicationBuilder builder)
{
    builder.Configuration.AddEnvironmentVariables();

    // Load certificates into Trust Store - Note must happen before Mongo and Http client connections.
    builder.Services.AddCustomTrustStore();

    // Configure logging to use the CDP Platform standards.
    builder.Services.AddHttpContextAccessor();
    builder.Host.UseSerilog(CdpLogging.Configuration);

    // Default HTTP Client. Used (among other things) for the Registration & Accreditation
    // service BE -> ManagementBe submit call (HttpCaseWorkingApiAdapter.SubmitApplicationAsync).
    // Without an explicit Timeout this defaults to .NET's 100s, which can leave the
    // Registration & Accreditation service BE still waiting long after the Registration &
    // Accreditation service FE's own ~20s submit-call budget has already given up, producing a
    // false-failure page for the operator (RA-311). 15s keeps this comfortably under that
    // budget with margin; it is a principled starting point, not measured Case Management
    // service BE latency.
    builder
        .Services.AddHttpClient(
            "DefaultClient",
            client => client.Timeout = TimeSpan.FromSeconds(15)
        )
        .AddHttpMessageHandler<TraceHeaderHandler>();

    // Proxy HTTP Client
    builder.Services.AddTransient<ProxyHttpMessageHandler>();
    builder
        .Services.AddHttpClient("proxy")
        .ConfigurePrimaryHttpMessageHandler<ProxyHttpMessageHandler>();

    // Propagate trace header. RA-720: our own handler, as ASP.NET's header propagation throws on a call made outside a
    // request, such as the card payment follow-up.
    builder.Services.AddTransient<TraceHeaderHandler>();

    // Set up the MongoDB client. Config and credentials are injected automatically at runtime.
    // Guard against duplicate registration when the factory is instantiated multiple times in tests.
    try
    {
        MongoClientSettings.Extensions.AddAWSAuthentication();
    }
    catch (ArgumentException)
    { /* already registered */
    }
    builder.Services.Configure<MongoConfig>(builder.Configuration.GetSection("Mongo"));
    builder.Services.AddSingleton<IMongoDbClientFactory, MongoDbClientFactory>();

    builder.Services.AddExceptionHandler<ExceptionLoggingHandler>();
    builder.Services.AddProblemDetails();

    // Add healthcheck, this is required for the platform to know your service is alive.
    // "ready" is a separate tag/endpoint (see SetupApplication) — required config gaps
    // (RA-441) degrade readiness, not liveness, so a broken deploy is visible without
    // making ECS crash-loop a task that would otherwise serve its working endpoints fine.
    builder
        .Services.AddHealthChecks()
        .AddCheck<RequiredConfigHealthCheck>("required-config", tags: ["ready"])
        // RA-448: keeps /health/ready unhealthy until the counter backfill completes,
        // so the platform doesn't route real traffic to the number-generation
        // endpoint before the eight R-* pools are seeded (see RegulatoryNumberSequenceBackfillService).
        .AddCheck<RegulatoryNumberBackfillHealthCheck>(
            "regulatory-number-backfill",
            tags: ["ready"]
        );
    // Swagger/OpenAPI
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen();

    // Allow enum values to be serialised/deserialised by name (e.g. "Wood") rather than index.
    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.Converters.Add(
            new System.Text.Json.Serialization.JsonStringEnumConverter()
        )
    );
    builder.Services.AddValidatorsFromAssemblyContaining<Program>();
    FeatureFlags.EnsureInYearChangesHasDualWrite(builder.Configuration, builder.Environment);
    FeatureFlags.EnsureReadFromModelHasItsPrerequisites(builder.Configuration, builder.Environment);
    FeatureFlags.EnsureLegacyWritesCutHasItsPrerequisites(builder.Configuration);
    // RA-492: in-year change requests (add registered ORS to a granted accreditation). Registered only
    // with the in-year changes flag, like the routes that use them, so with it off the change-request
    // collection and its indexes are never touched.
    if (builder.Configuration.GetValue<bool>(FeatureFlags.InYearChangesEnabledKey))
    {
        builder.Services.AddSingleton<IChangeRequestPersistence, ChangeRequestPersistence>();
        // RA-697: one-off backfill of the item id and status of change requests stored before RA-697.
        // Off by default; Enabled alone is a dry run (logs, writes nothing) - see the class comment.
        builder.Services.Configure<ChangeRequestItemBackfillOptions>(
            builder.Configuration.GetSection(ChangeRequestItemBackfillOptions.SectionName)
        );
        builder.Services.AddHostedService<ChangeRequestItemBackfill>();
        // RA-600: GOV.UK Pay card payments for submitted change requests, and the payments collection.
        builder.Services.AddPayments(builder.Configuration);
        builder.Services.AddInYearCharges(builder.Configuration);
    }
    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
    );

    // Accreditation Application
    builder.Services.AddSingleton<AccreditationApplicationPersistence>();
    builder.Services.AddSingleton<IAccreditationApplicationPersistence>(sp =>
        sp.GetRequiredService<AccreditationApplicationPersistence>()
    );
    // RA-740: the admin API always searches the Legacy collection. Registered on its own, so the cut,
    // which replaces IAccreditationApplicationPersistence with the model-backed one, leaves it there.
    builder.Services.AddSingleton<ILegacyApplicationSearch>(sp =>
        sp.GetRequiredService<AccreditationApplicationPersistence>()
    );
    // RA-750: and reads one Legacy application, raw, for the same reason; RA-751: and the statuses of
    // the Legacy applications linked to a page of work items.
    builder.Services.AddSingleton<ILegacyApplicationRead>(sp =>
        sp.GetRequiredService<AccreditationApplicationPersistence>()
    );
    // RA-753: the admin API's Operator journey search reads the domain-model collections directly.
    builder.Services.AddSingleton<EprRegisterEnrolBackend.AdminApi.OperatorJourney.OperatorJourneyStore>();

    // Domain model (docs/analysis/register-enrol-domain-model-design.md). Each phase is behind a
    // DomainModel:* flag, off by default; phase 1 "Expand" adds the domain-model-schema readiness check.
    builder.Services.AddDomainModel(builder.Configuration);
    // RA-425: the domain model's registration versions, readable whatever the Expand flag, for the
    // registration status endpoint and the dev seeds.
    builder.Services.AddRegistrationVersionStore();
    // RA-697: and their ORS versions, for the registration-only change requests view and the dev seed.
    builder.Services.AddOverseasSiteVersionStore();
    // RA-659: the ORS ids a registration has given out, read by both ORS id allocators. The change-request store
    // exists only with in-year changes on.
    builder.Services.AddSingleton(sp => new RegistrationOrsIds(
        sp.GetRequiredService<IAccreditationApplicationPersistence>(),
        sp.GetService<IChangeRequestPersistence>(),
        sp.GetRequiredService<RegistrationVersionStore>(),
        sp.GetRequiredService<OverseasSiteVersionStore>()
    ));
    // RA-867: Re/Ex's correction of a registration's ORS IDs.
    builder.Services.AddOrsIdAlignment();

    // RA-448: registration/accreditation number generation
    builder.Services.AddSingleton<
        IRegulatoryNumberSequenceCounterPersistence,
        RegulatoryNumberSequenceCounterPersistence
    >();
    builder.Services.AddSingleton<IRegulatoryNumberGenerator, RegulatoryNumberGenerator>();
    builder.Services.AddSingleton<IAccreditationSequenceRandom, AccreditationSequenceRandom>();
    builder.Services.AddScoped<AccreditationNumberIssuer>();
    // RA-928: whether a year can be started, for the seed and the re-accreditation offer, and
    // the offer itself.
    builder.Services.AddScoped<ReaccreditationRule>();
    builder.Services.AddScoped<ReaccreditationOffers>();
    builder.Services.AddSingleton<
        IRegulatoryNumberBackfillStatus,
        RegulatoryNumberBackfillStatus
    >();

    // RA-469: audit trail for the regulator-facing recycling-operations PATCH endpoint (AC15/AC19).
    builder.Services.AddSingleton<
        IRecyclingOperationsAuditPersistence,
        RecyclingOperationsAuditPersistence
    >();
    // Launch blocker (AC4): must run in every environment, not just Development -
    // seeds the counters so the first number this endpoint issues doesn't collide
    // with one already in the real register. Idempotent, safe on every startup.
    builder.Services.AddHostedService<RegulatoryNumberSequenceBackfillService>();

    // Build the Mongo-backed persistences' indexes at startup (off the request
    // path) rather than on whichever request first resolves the singleton.
    builder.Services.AddHostedService<MongoIndexInitializerService>();

    // RA-785: corrects one accreditation number (issued wrongly, or changed at the regulator's
    // request), given in config, so a correction needs no release. Off by default; Mode DryRun
    // logs and writes nothing - see the class comment.
    builder.Services.Configure<AccreditationNumberCorrectionOptions>(
        builder.Configuration.GetSection(AccreditationNumberCorrectionOptions.SectionName)
    );
    builder.Services.AddHostedService<AccreditationNumberCorrectionMigration>();

    // RA-764: one-off rename of organisation 500069 on its 2027 accreditation data.
    // Off by default; Enabled alone is a dry run (logs, writes nothing) - see the class comment.
    builder.Services.Configure<OrganisationNameCorrectionOptions>(
        builder.Configuration.GetSection(OrganisationNameCorrectionOptions.SectionName)
    );
    builder.Services.AddHostedService<OrganisationNameCorrectionMigration>();

    // RA-883: one-off correction of organisation 500038's registered address on its applications and
    // its domain model organisation. Off by default; Enabled alone is a dry run (logs, writes
    // nothing) - see the class comment.
    builder.Services.Configure<OrganisationAddressCorrectionOptions>(
        builder.Configuration.GetSection(OrganisationAddressCorrectionOptions.SectionName)
    );
    builder.Services.AddHostedService<OrganisationAddressCorrectionMigration>();

    // RA-816: one-off re-read from ReEx of the status of registrations stored as Created.
    // Off by default; Enabled alone is a dry run (logs, writes nothing) - see the class comment.
    builder.Services.Configure<RegistrationStatusBackfillOptions>(
        builder.Configuration.GetSection(RegistrationStatusBackfillOptions.SectionName)
    );
    builder.Services.AddHostedService<RegistrationStatusBackfillMigration>();

    // RA-930: one-off import of the 2027 accreditations approved off service, from ReEx, with their
    // pre-approved cases. Off by default; Enabled alone is a dry run (reads ReEx, logs, writes
    // nothing) - see the class comment.
    builder.Services.Configure<OffServiceAccreditationImportOptions>(
        builder.Configuration.GetSection(OffServiceAccreditationImportOptions.SectionName)
    );
    builder.Services.AddHostedService<OffServiceAccreditationImportMigration>();

    // RA-794: read-only audit and gated correction of wrongly-defaulted overseas-site isNewSite.
    // Both off by default (Diagnostics:Ra292*) - see docs/diagnostics/ra-794-isnewsite-correction.md.
    builder.Services.AddHostedService<IsNewSiteAudit>();
    builder.Services.AddHostedService<IsNewSiteCorrectionMigration>();

    // RA-646: fixed test accreditations for other teams to read in dev, test and ext-test.
    // Off unless TestData:SeedOnStartup is set, which only those environments do.
    builder.Services.Configure<TestDataConfig>(
        builder.Configuration.GetSection(TestDataConfig.SectionName)
    );
    builder.Services.AddSingleton<GrantedAccreditations>();
    builder.Services.AddSingleton<RegistrationApplications>();
    builder.Services.AddSingleton<AccreditationApiTestDataSeeder>();
    builder.Services.AddHostedService<AccreditationApiTestDataSeedingService>();

    // RA-651: logs, at Error, any approved accreditation the accreditation API cannot serve.
    builder.Services.Configure<AccreditationApiMonitoringConfig>(
        builder.Configuration.GetSection(AccreditationApiMonitoringConfig.SectionName)
    );
    builder.Services.AddHostedService<UnservableAccreditationCheckService>();

    // CDP Uploader
    builder.Services.Configure<CdpUploaderConfig>(builder.Configuration.GetSection("CdpUploader"));
    builder.Services.Configure<AppConfig>(builder.Configuration.GetSection("App"));
    builder.Services.AddSingleton<ICdpUploaderService, CdpUploaderService>();
    builder.Services.AddSingleton<IPendingUploadService, PendingUploadService>();

    // CaseManagement inbound auth: verifies pushes from ManagementBe (RA-311 OBE-2).
    // SharedSecret is deliberately NOT part of the CaseManagementAuth__* section —
    // CDP's secrets naming convention is a flat UPPER_SNAKE_CASE name, not the
    // nested Section__Property form non-secret config uses — so it's sourced from
    // AUTH_SHARED_SECRET__MANAGEMENT_BE instead, extending the same AUTH_SHARED_SECRET__*
    // per-caller family ManagementBe itself uses for its own inbound callers
    // (AUTH_SHARED_SECRET__MANAGEMENT_FE / AUTH_SHARED_SECRET__BACKEND) — this service
    // has exactly one known caller (ManagementBe) today, but naming by caller rather
    // than by feature keeps room to add another without renaming this one.
    //
    // Config-key form, NOT the literal env var name: EnvironmentVariablesConfigurationProvider
    // rewrites "__" to ":" while loading, so the real env var
    // AUTH_SHARED_SECRET__MANAGEMENT_BE is stored under config key
    // "AUTH_SHARED_SECRET:MANAGEMENT_BE" — a GetValue call using the literal
    // double-underscore string never matches it (see ManagementBe's own
    // ClientIdAuthentication BuildClientSecrets for the same gotcha).
    // epr-register-enrol-backend-0i1: nonce replay protection moved from IMemoryCache to a
    // Mongo-backed store (CaseManagementAuthNonceStore) so it survives a restart and is shared
    // across instances - AddMemoryCache() is no longer needed anywhere in this service.
    // E2E test organisations (RA-000): off by default; throws at startup if switched on in CDP prod.
    var testOrganisationsConfig =
        builder.Configuration.GetSection(TestOrganisationsConfig.SectionName).Get<TestOrganisationsConfig>()
        ?? new TestOrganisationsConfig();
    TestOrganisationsConfig.EnsureNotEnabledInProduction(
        testOrganisationsConfig.Enabled,
        TestOrganisationsConfig.ReadCdpEnvironment()
    );
    CurrentYear.EnsureNotSetInProduction(builder.Configuration, TestOrganisationsConfig.ReadCdpEnvironment());

    builder.Services.AddSingleton<ICaseManagementAuthNonceStore, CaseManagementAuthNonceStore>();
    builder.Services.Configure<CaseManagementAuthConfig>(config =>
    {
        builder.Configuration.GetSection("CaseManagementAuth").Bind(config);
        config.SharedSecret = builder.Configuration.GetValue<string>(
            "AUTH_SHARED_SECRET:MANAGEMENT_BE"
        );
    });
    // Frontend inbound auth: verifies calls from epr-register-enrol-frontend, the only
    // caller of the ReEx-backed organisation endpoints. Same flat-env-var convention as
    // CaseManagementAuth above — sourced from AUTH_SHARED_SECRET__FRONTEND, not a nested
    // FrontendAuth__* key.
    // AUTH_SHARED_SECRET__MGMT_TESTS: a second accepted Bearer, for the
    // epr-register-enrol-mgmt-tests E2E suite driving the operator journey API directly (RA-000).
    // Bound only when TestOrganisations__Enabled is on, so setting the secret alone never opens a
    // second way in, and prod can never have it (EnsureNotEnabledInProduction above).
    builder.Services.Configure<FrontendAuthConfig>(config =>
    {
        config.SharedSecret = builder.Configuration.GetValue<string>("AUTH_SHARED_SECRET:FRONTEND");
        config.MgmtTestsSharedSecret = testOrganisationsConfig.Enabled
            ? builder.Configuration.GetValue<string>("AUTH_SHARED_SECRET:MGMT_TESTS")
            : null;
    });

    builder
        .Services.AddAuthentication()
        .AddScheme<CaseManagementAuthenticationOptions, CaseManagementAuthenticationHandler>(
            CaseManagementAuthenticationHandler.SchemeName,
            _ => { }
        )
        .AddScheme<FrontendAuthenticationOptions, FrontendAuthenticationHandler>(
            FrontendAuthenticationHandler.SchemeName,
            _ => { }
        )
        .AddScheme<ServiceClientAuthenticationOptions, ServiceClientAuthenticationHandler>(
            ServiceClientAuthenticationHandler.SchemeName,
            _ => { }
        );
    // Service clients (for example ReEx) read this backend's data with client-id plus HMAC auth,
    // the same scheme ManagementBe uses, but with one client id and secret per consumer. The
    // client ids are non-secret config (ServiceClients__Clients__N__*); each secret is a CDP
    // secret named AUTH_SHARED_SECRET__<NAME>, plus AUTH_SHARED_SECRET__<NAME>_NEXT during rotation.
    builder.Services.Configure<ServiceClientsConfig>(
        builder.Configuration.GetSection(ServiceClientsConfig.SectionName)
    );
    builder.Services.AddSingleton<IServiceClientRegistry, ServiceClientRegistry>();
    builder.Services.AddSingleton<ServiceClientRateLimiter>();
    builder.Services.AddSingleton<IAuthorizationHandler, ReadOnlyMethodHandler>();
    builder.Services.AddAuthorization(options => options.AddServiceClientPolicies());

    // CaseWorking: config-driven stub/real switch (default: stub). SharedSecret
    // is deliberately NOT part of the CaseWorking__* section — CDP's secrets
    // naming convention is a flat UPPER_SNAKE_CASE name (e.g. AUTH_SHARED_SECRET,
    // NOTIFY_API_KEY), not the nested Section__Property form non-secret config
    // uses, so it's sourced from CASE_MANAGEMENT_API_SHARED_SECRET instead.
    builder.Services.Configure<CaseWorkingApiConfig>(config =>
    {
        builder.Configuration.GetSection("CaseWorking").Bind(config);
        config.SharedSecret = builder.Configuration.GetValue<string>(
            "CASE_MANAGEMENT_API_SHARED_SECRET"
        );
    });
    var caseWorkingConfig = new CaseWorkingApiConfig();
    builder.Configuration.GetSection("CaseWorking").Bind(caseWorkingConfig);
    caseWorkingConfig.SharedSecret = builder.Configuration.GetValue<string>(
        "CASE_MANAGEMENT_API_SHARED_SECRET"
    );
    if (caseWorkingConfig.UseStub)
        builder.Services.AddSingleton<ICaseWorkingApiAdapter, StubCaseWorkingApiAdapter>();
    else
        builder.Services.AddSingleton<ICaseWorkingApiAdapter, HttpCaseWorkingApiAdapter>();

    // ReEx API client (org + overseas-sites)
    builder.Services.AddReExClients(builder.Configuration);

    // IReExApiAdapter: stub / real / e2e- test-organisation composite (see ReExApiAdapterRegistration).
    builder.Services.AddReExApiAdapter(
        builder.Configuration,
        builder.Environment,
        testOrganisationsConfig.Enabled
    );

    if (builder.Environment.IsDevelopment())
        ConfigureDevelopmentServices(builder);
}

[ExcludeFromCodeCoverage]
static void ConfigureDevelopmentServices(WebApplicationBuilder builder)
{
    builder.Services.AddHostedService<EprRegisterEnrolBackend.CdpUploader.Services.DevScanAutoCompleteService>();
    builder.Services.AddSingleton<IStubApplicationPersistence, StubApplicationPersistence>();

    // RA-690: local manual-testing data. Opt-in as well as Development-only, because the
    // test hosts run as Development too; the local compose stack sets it.
    // RA-425: the same flag gives Delta Green's registration an Approved domain model version.
    if (builder.Configuration.GetValue<bool>(DevAccreditationHistorySeedService.ConfigKey))
    {
        builder.Services.AddHostedService<DevAccreditationHistorySeedService>();
        builder.Services.AddHostedService<DevRegistrationSeedService>();
    }

    // RA-425: the dedicated exporters (orgs 50018, 50019 for RA-492, 50020 to 50022 for RA-697, 50025 for RA-682, 50026 to 50029 for RA-765, 50050 for RA-812 and 50051 for RA-932). Also seedable on their own,
    // for the fe-tests stack, whose other specs must not see the Delta Green data above. The same check
    // decides whether the stub ReEx registry has the orgs (see ReExApiAdapterRegistration).
    if (DevExporterAccreditationSeedService.IsEnabled(builder.Configuration, builder.Environment))
    {
        builder.Services.AddHostedService<DevExporterAccreditationSeedService>();
        // RA-697: their change requests, which need the in-year change store registered above.
        if (builder.Configuration.GetValue<bool>(FeatureFlags.InYearChangesEnabledKey))
            builder.Services.AddHostedService<DevChangeRequestSeedService>();
    }
}

[ExcludeFromCodeCoverage]
static WebApplication SetupApplication(WebApplication app)
{
    var startupLogger = app.Services.GetRequiredService<ILogger<Program>>();
    var cdpConfig = app
        .Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<CdpUploaderConfig>>()
        .Value;
    var appCfg = app
        .Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<AppConfig>>()
        .Value;

    if (string.IsNullOrWhiteSpace(cdpConfig.Url))
        startupLogger.LogWarning(
            "CDP_UPLOADER_URL (CdpUploader:Url) is not configured — file uploads will fail at runtime."
        );
    if (string.IsNullOrWhiteSpace(appCfg.BaseUrl))
        startupLogger.LogWarning(
            "APP_BASE_URL (App:BaseUrl) is not configured — CDP callback and status URLs will be incorrect."
        );

    var reExConfig = app
        .Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ReExConfig>>()
        .Value;
    if (string.IsNullOrWhiteSpace(reExConfig.BaseUrl))
        startupLogger.LogWarning(
            "ReExApi__BaseUrl is not configured — ReEx API calls will fail at runtime."
        );

    var reExCreds = app
        .Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ReExCredentials>>()
        .Value;
    if (string.IsNullOrWhiteSpace(reExCreds.Username))
        startupLogger.LogWarning(
            "REEX_API_BASIC_AUTH_USERNAME is not configured — ReEx API calls will be unauthenticated."
        );
    if (string.IsNullOrWhiteSpace(reExCreds.Password))
        startupLogger.LogWarning(
            "REEX_API_BASIC_AUTH_PASSWORD is not configured — ReEx API calls will be unauthenticated."
        );

    var caseWorkingCfg = app
        .Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<CaseWorkingApiConfig>>()
        .Value;
    if (!caseWorkingCfg.UseStub && string.IsNullOrWhiteSpace(caseWorkingCfg.Url))
        startupLogger.LogWarning(
            "CaseWorking__Url is not configured — case working API calls will fail at runtime."
        );
    if (
        !app.Environment.IsDevelopment()
        && !caseWorkingCfg.UseStub
        && string.IsNullOrWhiteSpace(caseWorkingCfg.SharedSecret)
    )
        startupLogger.LogWarning(
            "CASE_MANAGEMENT_API_SHARED_SECRET is not configured — outbound case working API calls will be unsigned."
        );
    var govPayCfg = app
        .Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<GovPayConfig>>()
        .Value;
    if (string.IsNullOrWhiteSpace(govPayCfg.FrontendBaseUrl))
        startupLogger.LogWarning(
            "GovPay__FrontendBaseUrl is not configured — GOV.UK Pay will refuse every card payment's return URL."
        );
    // RA-860: one key per agency's GOV.UK Pay service; a service without one takes no card payments.
    foreach (var service in PaymentRules.CardRegulatorCodes.Where(s => govPayCfg.ApiKeyFor(s) is null))
        startupLogger.LogWarning(
            "{Secret} is not configured — {Service} card payments are not offered and cannot be checked.",
            GovPayConfig.ApiKeySecretName(service),
            service
        );
    // RA-891: card payments are turned on one agency at a time. A Warning, so it shows where the default level is
    // Warning, as in prod. Worded apart from the missing-key line, which the Card payment key missing alert matches.
    if (startupLogger.IsEnabled(LogLevel.Warning))
        foreach (
            var service in PaymentRules.CardRegulatorCodes.Where(s => !govPayCfg.CardPaymentsEnabled.GetValueOrDefault(s))
        )
            startupLogger.LogWarning(
                "{Setting} is false — {Service} card payments are turned off.",
                $"GovPay__CardPaymentsEnabled__{service}",
                service
            );
    if (!app.Environment.IsDevelopment() && caseWorkingCfg.UseStub)
        startupLogger.LogWarning(
            "CaseWorking__UseStub is still true outside Development — case working submissions will be stubbed, not sent."
        );

    var caseManagementAuthCfg = app
        .Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<CaseManagementAuthConfig>>()
        .Value;
    if (
        !app.Environment.IsDevelopment()
        && string.IsNullOrWhiteSpace(caseManagementAuthCfg.SharedSecret)
    )
        startupLogger.LogWarning(
            "AUTH_SHARED_SECRET__MANAGEMENT_BE is not configured — inbound CaseManagement-authenticated requests will be rejected."
        );

    var frontendAuthCfg = app
        .Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<FrontendAuthConfig>>()
        .Value;
    if (!app.Environment.IsDevelopment() && string.IsNullOrWhiteSpace(frontendAuthCfg.SharedSecret))
        startupLogger.LogWarning(
            "AUTH_SHARED_SECRET__FRONTEND is not configured — inbound Frontend-authenticated requests will be rejected."
        );
    if (
        string.IsNullOrWhiteSpace(frontendAuthCfg.MgmtTestsSharedSecret)
        && !string.IsNullOrWhiteSpace(app.Configuration.GetValue<string>("AUTH_SHARED_SECRET:MGMT_TESTS"))
    )
        startupLogger.LogWarning(
            "AUTH_SHARED_SECRET__MGMT_TESTS is set but TestOrganisations__Enabled is not true — the mgmt-tests Bearer will be rejected."
        );

    // Resolved at startup so a bad ServiceClients config (a client with no id, a duplicate id)
    // stops the service starting, and a client with no secret is reported before its first request.
    var configuredServiceClients = app.Services
        .GetRequiredService<IServiceClientRegistry>()
        .All;
    startupLogger.LogInformation(
        "Service clients with a secret: {Count} ({Names})",
        configuredServiceClients.Count,
        string.Join(", ", configuredServiceClients.Select(client => client.Name))
    );

    app.UseExceptionHandler();
    app.UseRouting();
    // RA-702: a 404 or 405 under /v1 (and RA-740 /admin) in the service API's problem format, like its other errors.
    app.UseServiceApiProblems();
    // No app.UseAuthentication(): CaseManagement is the only scheme registered, so ASP.NET Core
    // treats it as the implicit default and this middleware would eagerly run
    // CaseManagementAuthenticationHandler against every request — including /health — logging a
    // "Missing x-cdp-client-id header" warning on every liveness probe. Nothing reads
    // HttpContext.User outside the two case-management endpoints below, and their authorization
    // policy already names the scheme explicitly via AddAuthenticationSchemes, so
    // UseAuthorization() authenticates them directly without needing the default-scheme pass.
    app.UseAuthorization();

    // Plain liveness probe — this is the CDP/ECS-facing endpoint (see Dockerfile), so it
    // must reflect only "is the process up", never application config state. A config gap
    // belongs on /health/ready instead: failing liveness on it would crash-loop a task that
    // would otherwise serve its working endpoints fine (RA-441).
    app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false })
        .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get, HttpMethods.Head }));
    app.MapHealthChecks(
            "/health/ready",
            new HealthCheckOptions
            {
                Predicate = check => check.Tags.Contains("ready"),
                ResponseWriter = WriteReadinessResponse,
            }
        )
        .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get, HttpMethods.Head }));

    // Enable Swagger UI so the API can be explored in the browser
    app.UseSwagger();
    app.UseSwaggerUI();

    // ReEx-backed organisation endpoints (live ReEx lookups, e.g. Defra org link)
    app.UseReExOrganisationEndpoints();
    // Accreditation application endpoints
    app.UseAccreditationApplicationEndpoints();
    // Service client (ReEx) read-only endpoints: accreditations by year, and their overseas sites
    app.UseAccreditationApiEndpoints();
    // RA-740: the admin service client's read-only API, under /admin
    app.UseAdminApiEndpoints();
    // RA-867: the one write under /admin, for Re/Ex's client only, beside the read-only admin group.
    app.UseOrsIdAlignmentEndpoints();
    // The in-year changes journey, behind a flag, off by default, until it ships (unmapped, its routes
    // return 404): RA-425's current registration status, for the frontend's material dashboard pages,
    // and RA-492's change requests against a granted accreditation.
    if (app.Configuration.GetValue<bool>(FeatureFlags.InYearChangesEnabledKey))
    {
        app.UseRegistrationStatusEndpoints();
        app.UseAccreditationChangeEndpoints();
        // RA-659: the registration-keyed change requests: the registration's draft, its new ORSs and its submission.
        app.UseRegistrationChangeEndpoints();
        // RA-495: Case Management's status pushes for the work items change requests raise.
        app.UseChangeRequestStatusEndpoints();
        // RA-600: pay a submitted change request through GOV.UK Pay.
        app.UsePaymentEndpoints();
    }

    if (app.Environment.IsDevelopment())
    {
        app.UseStubApplicationEndpoints();
    }

    return app;
}

// Surfaces which config keys are missing (names only — RequiredConfigHealthCheck never
// puts secret values in a description) instead of the framework default's bare "Unhealthy"
// body, which hid the whole point of the check from anyone curling /health/ready (RA-441).
// Suppresses the description on any entry that threw — HealthCheckService puts the
// exception message there, and this endpoint is unauthenticated, so a future check
// throwing must never turn into exception details being exposed on it.
static Task WriteReadinessResponse(HttpContext context, HealthReport report)
{
    context.Response.ContentType = "application/json";
    var payload = new
    {
        status = report.Status.ToString(),
        checks = report.Entries.Select(entry => new
        {
            name = entry.Key,
            status = entry.Value.Status.ToString(),
            description = entry.Value.Exception is null ? entry.Value.Description : null,
        }),
    };
    return context.Response.WriteAsync(JsonSerializer.Serialize(payload));
}
