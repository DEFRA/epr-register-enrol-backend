using System.Net;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.Test.Auth;
using MongoDB.Bson;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Utils.Mongo;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using static EprRegisterEnrolBackend.Test.TestSupport.ProblemAssertions;

namespace EprRegisterEnrolBackend.Test.AdminApi;

// RA-931: GET /admin/operator-journey/model-comparisons, driven the way the admin service calls it (signed, through the
// real host outside Development) over a real ephemeral Mongo. What it compares is ModelComparisonServiceTests' job;
// these check the request, the errors and the envelope.
public class ModelComparisonEndpointTests : IClassFixture<ModelComparisonEndpointTests.Fixture>
{
    private const string AdminClientId = "epr-register-enrol-admin";
    private const string AdminSecret = "admin-integration-secret";
    private const string ReExClientId = "epr-backend";
    private const string ReExSecret = "reex-integration-secret";
    private const string Path = "/admin/operator-journey/model-comparisons";

    private readonly Fixture _fixture;

    public ModelComparisonEndpointTests(Fixture fixture) => _fixture = fixture;

    public sealed class Fixture : IAsyncLifetime
    {
        private readonly MongoIntegrationFixture _mongo;
        private EphemeralMongoTestFactory? _expanded;
        private EphemeralMongoTestFactory? _notExpanded;

        public Fixture(MongoIntegrationFixture mongo) => _mongo = mongo;

        public HttpClient Client { get; private set; } = null!;

        public HttpClient NotExpandedClient { get; private set; } = null!;

        public AccreditationApplicationModel Seeded { get; } =
            Test.DomainModel.Reconciliation.ApplicationReconcilerTests.Application(
                ApplicationStatus.Started,
                new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc)
            );

        // A migrated application of another organisation whose Legacy copy has lost a registration value and a personal
        // one, so the response carries model-only fields with their evidence.
        public AccreditationApplicationModel Migrated { get; } = MigratedApplication();

        private static AccreditationApplicationModel MigratedApplication()
        {
            var application = Test.DomainModel.Reconciliation.ApplicationReconcilerTests.Application(
                ApplicationStatus.Started,
                new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc)
            );
            application.OrganisationId = "6512a0f0c0ffee00000000b1";
            application.OrgId = 600600;
            application.RegistrationId = "6512a0f0c0ffee00000000b2";
            application.RegistrationReference = "R27EX7777777P";
            application.AccreditationReference = "A2027EX6006000001PL";
            application.ApplicationReference = "APP-MIGRATED";
            return application;
        }

        private IMongoDbClientFactory Mongo => _expanded!.Services.GetRequiredService<IMongoDbClientFactory>();

        public async ValueTask InitializeAsync()
        {
            _expanded = Factory("admin_model_compare", expand: true);
            _notExpanded = Factory("admin_model_compare_off", expand: false);
            Client = _expanded.CreateClient();
            NotExpandedClient = _notExpanded.CreateClient();
            await new AccreditationApplicationPersistence(Mongo, NullLoggerFactory.Instance).CreateAsync(Seeded);
            await SeedMigratedAsync();
        }

        private async Task SeedMigratedAsync()
        {
            var logs = NullLoggerFactory.Instance;
            var clock = new TestClock(new DateTime(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc));
            var applications = new AccreditationApplicationPersistence(Mongo, logs);
            var stores = new ApplicationGroupStores(
                new OrganisationPersistence(Mongo, logs),
                new RegistrationPersistence(Mongo, logs, clock),
                new OverseasSitePersistence(Mongo, logs, clock),
                new ApplicationVersionPersistence(Mongo, logs, clock),
                new AccreditationPersistence(Mongo, logs, clock),
                new MigrationConflictPersistence(Mongo, logs),
                new InterimSiteRenumberingPersistence(Mongo, logs)
            );
            var id = (await applications.CreateAsync(Migrated))!.Id!.Value;
            var migrator = new ApplicationGroupMigrator(applications, stores, clock);
            await InsertRaceRetry.RunInTransactionAsync(
                Mongo,
                (session, token) => migrator.EnsureMigratedAsync(id, session, token),
                _ => { },
                TestContext.Current.CancellationToken
            );
            var blanked = new BsonDocument
            {
                { "permitNumbers", new BsonArray() },
                { "submitterContactDetails", BsonNull.Value },
            };
            await Mongo
                .GetCollection<BsonDocument>("accreditationApplications")
                .UpdateOneAsync(
                    new BsonDocument("_id", id),
                    new BsonDocument("$set", blanked),
                    cancellationToken: TestContext.Current.CancellationToken
                );
        }

        private EphemeralMongoTestFactory Factory(string database, bool expand) =>
            new(
                _mongo,
                database,
                Environments.Production,
                new Dictionary<string, string?>
                {
                    ["DomainModel:ExpandEnabled"] = expand ? "true" : "false",
                    ["ServiceClients:Clients:0:Name"] = "reex",
                    ["ServiceClients:Clients:0:ClientId"] = ReExClientId,
                    ["ServiceClients:Clients:1:Name"] = "admin",
                    ["ServiceClients:Clients:1:ClientId"] = AdminClientId,
                    ["AUTH_SHARED_SECRET:REEX"] = ReExSecret,
                    ["AUTH_SHARED_SECRET:ADMIN"] = AdminSecret,
                    ["AUTH_SHARED_SECRET:MANAGEMENT_BE"] = "integration-management-be-secret",
                    ["AUTH_SHARED_SECRET:FRONTEND"] = "integration-frontend-secret",
                    ["CaseWorking:UseStub"] = "true",
                }
            );

        public ValueTask DisposeAsync()
        {
            Mongo.GetClient().DropDatabase(_expanded!.DatabaseName);
            Client.Dispose();
            NotExpandedClient.Dispose();
            _expanded.Dispose();
            _notExpanded!.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<HttpResponseMessage> Get(
        string query,
        HttpClient? client = null,
        string clientId = AdminClientId,
        string secret = AdminSecret
    ) =>
        (client ?? _fixture.Client).SendAsync(
            ServiceClientSigner.Request(HttpMethod.Get, $"{Path}{query}", clientId, secret),
            Ct
        );

    [Fact]
    public async Task Get_ByApplicationId_ReturnsItsGroupWithTheLookupNamed()
    {
        var id = _fixture.Seeded.Id!.Value.ToString();

        var response = await Get($"?applicationId={id}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        body.GetProperty("lookupBy").GetString().Should().Be("applicationId");
        body.GetProperty("lookupValue").GetString().Should().Be(id);
        body.GetProperty("applicationsLeftOut").GetInt32().Should().Be(0);
        var application = body.GetProperty("groups")[0].GetProperty("applications")[0];
        application.GetProperty("applicationId").GetString().Should().Be(id);
        application.GetProperty("outcome").GetString().Should().Be("notMigrated");
    }

    [Fact]
    public async Task Get_AMigratedApplication_SendsTheEvidenceWithExplicitNullsAndNoPersonalValue()
    {
        var response = await Get($"?applicationId={_fixture.Migrated.Id!.Value}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var text = await response.Content.ReadAsStringAsync(Ct);
        var body = JsonDocument.Parse(text).RootElement;
        body.GetProperty("legacyState").GetString().Should().NotBeNullOrEmpty();
        var application = body.GetProperty("groups")[0].GetProperty("applications")[0];
        application.GetProperty("outcome").GetString().Should().Be("withDifferences");
        application.GetProperty("unreadableKind").ValueKind.Should().Be(JsonValueKind.Null);
        application.GetProperty("conflictsUnreadableKind").ValueKind.Should().Be(JsonValueKind.Null);
        application.GetProperty("conflicts").ValueKind.Should().Be(JsonValueKind.Array);
        var modelOnly = application.GetProperty("modelOnly").EnumerateArray().ToList();

        var permits = modelOnly.Single(f => f.GetProperty("path").GetString() == "permitNumbers");
        permits.GetProperty("level").GetString().Should().Be("registration");
        var history = permits.GetProperty("registrationHistory");
        history.GetProperty("firstSet").GetProperty("reason").GetString().Should().Be("Migration");
        history.GetProperty("laterChanges").ValueKind.Should().Be(JsonValueKind.Array);
        permits.GetProperty("organisationSource").ValueKind.Should().Be(JsonValueKind.Null);
        permits.GetProperty("siblings").ValueKind.Should().Be(JsonValueKind.Array);

        var contact = modelOnly.Single(f => f.GetProperty("path").GetString() == "submitterContactDetails");
        contact.GetProperty("personal").GetBoolean().Should().BeTrue();
        contact.GetProperty("modelValue").ValueKind.Should().Be(JsonValueKind.Null);
        contact.GetProperty("registrationHistory").ValueKind.Should().Be(JsonValueKind.Null);
        contact.GetProperty("organisationSource").GetProperty("versioned").GetBoolean().Should().BeFalse();
        contact.GetProperty("organisationSource").TryGetProperty("importedAt", out _).Should().BeTrue();

        var difference = application.GetProperty("differences").EnumerateArray().First();
        difference.TryGetProperty("legacyValue", out _).Should().BeTrue();
        difference.TryGetProperty("modelValue", out _).Should().BeTrue();
        text.Should().NotContain("Org Submitter").And.NotContain("org@example.com");
    }

    [Theory]
    [InlineData("?registrationNumber=R27EX1234567P")]
    [InlineData("?accreditationNumber=A2027EX5005000001PL")]
    [InlineData("?organisationNumber=500500")]
    public async Task Get_ByEachOtherIdentifier_FindsTheSeededApplication(string query)
    {
        var response = await Get(query);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        body.GetProperty("groups")
            .EnumerateArray()
            .SelectMany(g => g.GetProperty("applications").EnumerateArray())
            .Select(a => a.GetProperty("applicationId").GetString())
            .Should()
            .Contain(_fixture.Seeded.Id!.Value.ToString());
    }

    [Theory]
    [InlineData("", "one_identifier_required")]
    [InlineData("?applicationId=6650f1c2a4b3d2e1f0a9b8c7&organisationNumber=1", "one_identifier_required")]
    [InlineData("?organisationNumber=1&organisationNumber=2", "one_identifier_required")]
    [InlineData("?orgId=500500", "unknown_parameter")]
    [InlineData("?applicationId=not-an-id", "invalid_id")]
    [InlineData("?organisationNumber=five", "invalid_organisation_number")]
    [InlineData("?registrationNumber=", "invalid_identifier")]
    public async Task Get_ABadRequest_IsRefusedWithItsCode(string query, string code) =>
        await AssertProblem(await Get(query), HttpStatusCode.BadRequest, code);

    [Fact]
    public async Task Get_AnIdentifierLongerThanTheLimit_IsRefused() =>
        await AssertProblem(
            await Get($"?registrationNumber={new string('R', 101)}"),
            HttpStatusCode.BadRequest,
            "invalid_identifier"
        );

    [Fact]
    public async Task Get_WithTheDomainModelOff_SaysThereIsNothingToCompareWith() =>
        await AssertProblem(
            await Get("?organisationNumber=500500", _fixture.NotExpandedClient),
            HttpStatusCode.NotFound,
            "domain_model_off"
        );

    [Fact]
    public async Task Get_ByAClientOtherThanTheAdminService_IsForbidden() =>
        await AssertProblem(
            await Get("?organisationNumber=500500", clientId: ReExClientId, secret: ReExSecret),
            HttpStatusCode.Forbidden,
            "forbidden"
        );
}
