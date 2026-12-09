using System.Net;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AdminApi.OperatorJourney;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using EprRegisterEnrolBackend.Test.Auth;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using EprRegisterEnrolBackend.Utils.Mongo;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static EprRegisterEnrolBackend.Test.TestSupport.ProblemAssertions;

namespace EprRegisterEnrolBackend.Test.AdminApi;

// RA-754: every version of an Operator journey record, and one stored document by its _id (AC07 to AC10),
// driven the way the admin service calls it (signed, through the real host outside Development) over a
// real ephemeral Mongo. Each versioned type has a record with three versions written out of order, a
// record with one version, and another record's versions that must never be listed. Every test only reads
// that seeded world (the tests that need a stored version that is wrong insert one of their own under a new
// id), so the class shares one host and one database for all of its tests (see Fixture), and its tests run
// one at a time, so the shared log can be cleared before each request.
public class OperatorJourneyVersionsEndpointTests : IClassFixture<OperatorJourneyVersionsEndpointTests.Fixture>
{
    private const string AdminClientId = "epr-register-enrol-admin";
    private const string AdminSecret = "admin-integration-secret";
    private const string ReExClientId = "epr-backend";
    private const string ReExSecret = "reex-integration-secret";
    private const string Base = "/admin/operator-journey";
    private const string ValidToWhileCurrent = "9999-12-31T23:59:59.999Z";

    private static readonly DateTime T0 = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);

    private readonly Fixture _fixture;

    public OperatorJourneyVersionsEndpointTests(Fixture fixture) => _fixture = fixture;

    private World _world => _fixture.World;

    private CapturingLoggerFactory _logs => _fixture.Logs;

    // The host, its Mongo database, the seeded world and the captured log, started once for the class: a host
    // per test would start the app's startup work against the shared mongod over and over, and a database per
    // test would pile up there. The log is the host's own, so a test that asserts an Error clears it first.
    public sealed class Fixture : IAsyncLifetime
    {
        private readonly MongoIntegrationFixture _mongo;
        private EphemeralMongoTestFactory? _baseFactory;
        private WebApplicationFactory<Program>? _factory;
        private WebApplicationFactory<Program>? _timingOutFactory;

        public Fixture(MongoIntegrationFixture mongo) => _mongo = mongo;

        internal World World { get; } = new();

        public CapturingLoggerFactory Logs { get; } = new();

        public HttpClient Client { get; private set; } = null!;

        public IMongoDbClientFactory Mongo => _baseFactory!.Services.GetRequiredService<IMongoDbClientFactory>();

        public async ValueTask InitializeAsync()
        {
            _baseFactory = new EphemeralMongoTestFactory(
                _mongo,
                "admin_oj_versions",
                Environments.Production,
                new Dictionary<string, string?>
                {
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
            _factory = _baseFactory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services => services.AddSingleton<ILoggerFactory>(Logs))
            );
            Client = _factory.CreateClient();
            await World.SeedAsync(Mongo);
        }

        // The same app and database, but with the query time limit hit (Ephemeral Mongo can't be made to run
        // slowly, so the store is given a Mongo that stops every query). Started by the first test that needs it.
        public HttpClient TimingOutClient()
        {
            _timingOutFactory ??= _baseFactory!.WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services =>
                    services.AddSingleton(sp => new OperatorJourneyStore(
                        TimingOutMongo(),
                        sp.GetRequiredService<IOptions<ServiceClientsConfig>>()
                    ))
                )
            );
            return _timingOutFactory.CreateClient();
        }

        // The seeded database is dropped so it doesn't pile up on the shared mongod.
        public ValueTask DisposeAsync()
        {
            Mongo.GetClient().DropDatabase(_baseFactory!.DatabaseName);
            Client.Dispose();
            _timingOutFactory?.Dispose();
            _factory?.Dispose();
            _baseFactory.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IMongoDbClientFactory Mongo => _fixture.Mongo;

    private Task<HttpResponseMessage> Get(string path, string clientId = AdminClientId, string secret = AdminSecret) =>
        _fixture.Client.SendAsync(ServiceClientSigner.Request(HttpMethod.Get, path, clientId, secret), Ct);

    private async Task<JsonElement> Json(string path)
    {
        var response = await Get(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
    }

    // For the tests that assert the Error a refusal leaves: the log is cleared before the request, so what is left
    // is what this request logged. The class's tests run one at a time, so no other test's request is in it.
    private async Task<(HttpResponseMessage Response, CapturingLoggerFactory Logs)> GetLogged(string path)
    {
        _logs.Clear();
        var response = await Get(path);
        await response.Content.ReadAsStringAsync(Ct);
        return (response, _logs);
    }

    private static CapturingLoggerFactory.Entry TheError(CapturingLoggerFactory logs, string startsWith) =>
        TheEntry(logs, LogLevel.Error, startsWith);

    // A caller's mistake (a malformed id, a query parameter) leaves a Warning: a trail, but not the Error the 5xx and
    // Errors alert fires on (docs/monitoring.md).
    private static CapturingLoggerFactory.Entry TheWarning(CapturingLoggerFactory logs, string startsWith) =>
        TheEntry(logs, LogLevel.Warning, startsWith);

    private static CapturingLoggerFactory.Entry TheEntry(CapturingLoggerFactory logs, LogLevel level, string startsWith)
    {
        var entry = logs.Entries.Should().ContainSingle(e => e.LogLevel == level && e.Message.StartsWith(startsWith)).Subject;
        // Nothing the endpoints log about this request is an Error unless it is the one the test names.
        if (level != LogLevel.Error)
            logs.Entries.Should().NotContain(e => e.LogLevel >= LogLevel.Error && e.Message.StartsWith("Admin Operator journey"));
        return entry;
    }

    public static TheoryData<string> VersionedTypes =>
        ["accreditations", "applications", "registrations", "overseas-sites"];

    public static TheoryData<string> AllTypes =>
        ["accreditations", "applications", "registrations", "overseas-sites", "organisations"];

    // ---- AC08: every version, newest first, the current one marked ----

    [Theory]
    [MemberData(nameof(VersionedTypes))]
    public async Task EveryVersionOfARecord_IsListedNewestFirst_WithTheCountAndTheCurrentOneMarked(string type)
    {
        var record = _world.Records[type];

        var body = await Json($"{Base}/{type}/{record.EntityId}/versions");

        body.GetProperty("entityId").GetString().Should().Be(record.EntityId.ToString());
        body.GetProperty("totalVersions").GetInt32().Should().Be(3);
        var items = body.GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("version").GetInt64()).Should().Equal(3, 2, 1);
        items.Select(i => i.GetProperty("id").GetString()).Should().Equal(record.VersionIdsNewestFirst.Select(i => i.ToString()));
        items.Select(i => i.GetProperty("isCurrent").GetBoolean()).Should().Equal(true, false, false);
        items.Select(i => i.GetProperty("validFrom").GetString()).Should().Equal(
            "2026-11-01T12:00:00.000Z",
            "2026-11-01T11:00:00.000Z",
            "2026-11-01T10:00:00.000Z"
        );
        items.Select(i => i.GetProperty("validTo").GetString()).Should().Equal(
            ValidToWhileCurrent,
            "2026-11-01T12:00:00.000Z",
            "2026-11-01T11:00:00.000Z"
        );
        items.Select(i => i.GetProperty("status").GetString()).Should().Equal(record.StatusesNewestFirst);
    }

    [Fact]
    public async Task AVersionsLastChange_SaysWhyAndByWhomItWasWritten()
    {
        var items = (await Json($"{Base}/accreditations/{_world.Records["accreditations"].EntityId}/versions"))
            .GetProperty("items");

        var current = items[0].GetProperty("lastChange");
        current.GetProperty("reason").GetString().Should().Be("Suspended");
        current.GetProperty("changedBy").GetString().Should().Be("Sam Support");
        current.GetProperty("correlationId").GetString().Should().Be("corr-3");
        current.GetProperty("applicationId").GetString().Should().Be(World.ApprovingApplication.ToString());
        current.GetProperty("details").GetProperty("orsId").GetString().Should().Be("ORS-0001");
        // Nothing recorded is null, not made up.
        var first = items[2].GetProperty("lastChange");
        first.GetProperty("reason").GetString().Should().Be("ReExImport");
        first.GetProperty("changedBy").ValueKind.Should().Be(JsonValueKind.Null);
        first.GetProperty("correlationId").ValueKind.Should().Be(JsonValueKind.Null);
        first.GetProperty("applicationId").ValueKind.Should().Be(JsonValueKind.Null);
        first.GetProperty("details").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task ARecordWithOneVersion_ListsThatOneAsCurrent()
    {
        var body = await Json($"{Base}/accreditations/{_world.SingleVersionAccreditation}/versions");

        body.GetProperty("totalVersions").GetInt32().Should().Be(1);
        var only = body.GetProperty("items").EnumerateArray().Single();
        only.GetProperty("version").GetInt64().Should().Be(1);
        only.GetProperty("isCurrent").GetBoolean().Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(VersionedTypes))]
    public async Task AnotherRecordsVersions_AreNotListed(string type)
    {
        var body = await Json($"{Base}/{type}/{_world.Records[type].OtherEntityId}/versions");

        body.GetProperty("totalVersions").GetInt32().Should().Be(2);
        body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString())
            .Should().BeEquivalentTo(_world.Records[type].OtherVersionIds.Select(i => i.ToString()));
    }

    // ---- AC07, AC09: one stored document, as stored ----

    [Theory]
    [MemberData(nameof(VersionedTypes))]
    public async Task OneVersionIsReadByItsId_AsTheRawDocumentInRelaxedExtendedJson(string type)
    {
        var record = _world.Records[type];

        foreach (var (versionId, version) in record.VersionIdsNewestFirst.Select((id, i) => (id, 3 - i)))
        {
            var response = await Get($"{Base}/{type}/{versionId}");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
            body.GetProperty("_id").GetProperty("$oid").GetString().Should().Be(versionId.ToString());
            body.GetProperty("entityId").GetProperty("$oid").GetString().Should().Be(record.EntityId.ToString());
            body.GetProperty("version").GetInt64().Should().Be(version);
            body.GetProperty("isCurrent").GetBoolean().Should().Be(version == 3);
            body.GetProperty("validFrom").GetProperty("$date").GetString().Should().NotBeNullOrEmpty();
            body.GetProperty("validTo").GetProperty("$date").GetString().Should().NotBeNullOrEmpty();
            body.GetProperty("lastChange").GetProperty("reason").GetString().Should().NotBeNullOrEmpty();
        }
    }

    [Fact]
    public async Task TheCurrentValidTo_IsReadBackAsTheSentinelDate()
    {
        var record = _world.Records["registrations"];

        var body = await Json($"{Base}/registrations/{record.VersionIdsNewestFirst[0]}");

        body.GetProperty("validTo").GetProperty("$date").GetString().Should().Be(ValidToWhileCurrent);
    }

    [Fact]
    public async Task AFieldTheModelDoesNotKnow_IsReturnedAsStored()
    {
        var body = await Json($"{Base}/registrations/{_world.UnmappedRegistrationVersion}");

        body.GetProperty("someFutureField").GetProperty("nested").GetInt32().Should().Be(7);
        body.GetProperty("registrationNumber").GetString().Should().Be("R25UNMAPPED");
    }

    [Fact]
    public async Task AnOrganisation_IsReadByItsId_WithNoVersionFields()
    {
        var body = await Json($"{Base}/organisations/{_world.Organisation}");

        body.GetProperty("_id").GetProperty("$oid").GetString().Should().Be(_world.Organisation.ToString());
        body.GetProperty("name").GetString().Should().Be("Harbourside Plastics Ltd");
        body.GetProperty("organisationNumber").GetInt32().Should().Be(500112);
        body.TryGetProperty("version", out _).Should().BeFalse();
        body.TryGetProperty("isCurrent", out _).Should().BeFalse();
    }

    // ---- AC10: organisations are not versioned ----

    [Fact]
    public async Task AnOrganisationHasNoVersionsToList_NotAnEmptyList()
    {
        await AssertProblem(
            await Get($"{Base}/organisations/{_world.Organisation}/versions"),
            HttpStatusCode.NotFound,
            "not_versioned"
        );
    }

    // A query parameter is refused before the type is checked, on the organisations route too.
    [Fact]
    public async Task AQueryParameterOnTheOrganisationVersionsRoute_Is400_BeforeNotVersioned()
    {
        var (response, logs) = await GetLogged($"{Base}/organisations/{_world.Organisation}/versions?q=x");

        await AssertProblem(response, HttpStatusCode.BadRequest, "unknown_parameter");
        TheWarning(logs, "Admin Operator journey read").Properties["Code"].Should().Be("unknown_parameter");
    }

    // ---- AC04: a record that does not exist is a 404 the caller can tell from a failure ----

    [Theory]
    [MemberData(nameof(AllTypes))]
    public async Task AnIdNothingHas_IsRecordNotFound(string type)
    {
        await AssertProblem(
            await Get($"{Base}/{type}/{ObjectId.GenerateNewId()}"),
            HttpStatusCode.NotFound,
            "record_not_found"
        );
    }

    [Theory]
    [MemberData(nameof(VersionedTypes))]
    public async Task AnEntityIdWithNoVersions_IsRecordNotFound_NotAnEmptyList(string type)
    {
        await AssertProblem(
            await Get($"{Base}/{type}/{ObjectId.GenerateNewId()}/versions"),
            HttpStatusCode.NotFound,
            "record_not_found"
        );
    }

    [Fact]
    public async Task AnIdFromAnotherCollection_IsNotFoundHere_NeverThatRecordsDocument()
    {
        // A registration's version id and entity id, asked of the accreditation routes; an organisation's id too.
        var registration = _world.Records["registrations"];
        foreach (var id in new[] { registration.VersionIdsNewestFirst[0], registration.EntityId, _world.Organisation })
        {
            await AssertProblem(await Get($"{Base}/accreditations/{id}"), HttpStatusCode.NotFound, "record_not_found");
            await AssertProblem(await Get($"{Base}/accreditations/{id}/versions"), HttpStatusCode.NotFound, "record_not_found");
        }

        await AssertProblem(
            await Get($"{Base}/organisations/{_world.Records["accreditations"].VersionIdsNewestFirst[0]}"),
            HttpStatusCode.NotFound,
            "record_not_found"
        );
    }

    // RA-824: applicationVersions holds every application type, and this record type is all of them, as the search lists
    // them: an ORS change application is read by its document id and its entity id, as an accreditation application is.
    [Fact]
    public async Task AnApplicationOfAnyType_IsFound_ByItsDocumentIdAndItsEntityId()
    {
        foreach (var versionId in _world.OrsChangeApplicationVersions)
        {
            var stored = await Json($"{Base}/applications/{versionId}");
            stored.GetProperty("applicationType").GetString().Should().Be("OrsChange");
            stored.GetProperty("_id").GetProperty("$oid").GetString().Should().Be(versionId.ToString());
        }

        var versions = await Json($"{Base}/applications/{_world.OrsChangeApplicationEntity}/versions");
        versions.GetProperty("totalVersions").GetInt32().Should().Be(2);
        versions.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString())
            .Should().Equal(_world.OrsChangeApplicationVersions.AsEnumerable().Reverse().Select(id => id.ToString()));
    }

    [Fact]
    public async Task AnAccreditationApplication_IsFound_BesideTheOtherTypesInTheSameCollection()
    {
        var record = _world.Records["applications"];

        (await Json($"{Base}/applications/{record.VersionIdsNewestFirst[0]}"))
            .GetProperty("applicationType").GetString().Should().Be("Accreditation");
        (await Json($"{Base}/applications/{record.EntityId}/versions"))
            .GetProperty("totalVersions").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task AnEntityId_IsNotADocumentId_AndADocumentId_IsNotAnEntityId()
    {
        var record = _world.Records["accreditations"];

        await AssertProblem(await Get($"{Base}/accreditations/{record.EntityId}"), HttpStatusCode.NotFound, "record_not_found");
        await AssertProblem(
            await Get($"{Base}/accreditations/{record.VersionIdsNewestFirst[0]}/versions"),
            HttpStatusCode.NotFound,
            "record_not_found"
        );
    }

    // ---- what a direct call could send ----

    [Theory]
    [InlineData("not-an-id")]
    [InlineData("6650f1c2a4b3d2e1f0a9b8c")] // 23 characters
    [InlineData("6650f1c2a4b3d2e1f0a9b8c77")] // 25 characters
    [InlineData("6650f1c2a4b3d2e1f0a9b8cg")] // not hex
    [InlineData("%206650f1c2a4b3d2e1f0a9b8c7")] // padded
    [InlineData("%20")]
    public async Task AMalformedId_Is400_AndLoggedAsAWarning_WithoutTheValue(string id)
    {
        foreach (var path in new[] { $"{Base}/registrations/{id}", $"{Base}/registrations/{id}/versions" })
        {
            var (response, logs) = await GetLogged(path);

            await AssertProblem(response, HttpStatusCode.BadRequest, "invalid_id");
            var error = TheWarning(logs, "Admin Operator journey read");
            error.Properties["RecordTypePath"].Should().Be("registrations");
            error.Properties["Code"].Should().Be("invalid_id");
            error.Message.Should().NotContain("not-an-id");
        }
    }

    [Theory]
    [InlineData("?q=x")]
    [InlineData("?limit=5")]
    [InlineData("?includeOlder=true")]
    public async Task AQueryParameter_Is400_AndLoggedAsAWarning(string query)
    {
        foreach (var path in new[]
        {
            $"{Base}/overseas-sites/{ObjectId.GenerateNewId()}{query}",
            $"{Base}/overseas-sites/{ObjectId.GenerateNewId()}/versions{query}",
        })
        {
            var (response, logs) = await GetLogged(path);

            await AssertProblem(response, HttpStatusCode.BadRequest, "unknown_parameter");
            TheWarning(logs, "Admin Operator journey read").Properties["Code"].Should().Be("unknown_parameter");
        }
    }

    [Fact]
    public async Task ANotFound_IsNotLoggedAtWarningOrAbove()
    {
        var (response, logs) = await GetLogged($"{Base}/accreditations/{ObjectId.GenerateNewId()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        logs.Entries.Should().NotContain(e => e.LogLevel >= LogLevel.Warning && e.Message.StartsWith("Admin Operator journey"));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("DELETE")]
    public async Task AnyMethodButGet_Is405(string method)
    {
        var id = _world.Records["accreditations"].EntityId;
        foreach (var path in new[] { $"{Base}/accreditations/{id}", $"{Base}/accreditations/{id}/versions" })
        {
            var response = await _fixture.Client.SendAsync(
                ServiceClientSigner.Request(new HttpMethod(method), path, AdminClientId, AdminSecret),
                Ct
            );

            await AssertProblem(response, HttpStatusCode.MethodNotAllowed, "method_not_allowed");
        }
    }

    [Theory]
    [MemberData(nameof(AllTypes))]
    public async Task AnotherKnownClient_Is403(string type)
    {
        var id = _world.Records.TryGetValue(type, out var record) ? record.EntityId : _world.Organisation;
        foreach (var path in new[] { $"{Base}/{type}/{id}", $"{Base}/{type}/{id}/versions" })
            await AssertProblem(await Get(path, ReExClientId, ReExSecret), HttpStatusCode.Forbidden, "forbidden");
    }

    [Theory]
    [MemberData(nameof(AllTypes))]
    public async Task AnUnsignedRequest_Is401(string type)
    {
        var id = ObjectId.GenerateNewId();
        foreach (var path in new[] { $"{Base}/{type}/{id}", $"{Base}/{type}/{id}/versions" })
            await AssertProblem(await _fixture.Client.GetAsync(path, Ct), HttpStatusCode.Unauthorized, "missing_header");
    }

    // ---- stored versions the list can't be built from fail loudly ----

    [Theory]
    [InlineData("version", "version")]
    [InlineData("validFrom", "validFrom")]
    [InlineData("validTo", "validTo")]
    [InlineData("isCurrent", "isCurrent")]
    [InlineData("status", "status")]
    [InlineData("lastChange", "lastChange")]
    [InlineData("lastChange.reason", "lastChange.reason")]
    public async Task AVersionMissingAValueTheListNeeds_Is500_AndLoggedAsAnError_NeverListedWithOneMadeUp(
        string missing,
        string named
    )
    {
        var entityId = await World.SeedBrokenAsync(Mongo, document =>
        {
            if (missing == "lastChange.reason")
                document["lastChange"].AsBsonDocument.Remove("reason");
            else
                document.Remove(missing);
        });

        var (response, logs) = await GetLogged($"{Base}/accreditations/{entityId}/versions");

        await AssertProblem(response, HttpStatusCode.InternalServerError, "invalid_stored_record");
        var error = TheError(logs, "Admin Operator journey versions");
        error.Properties["EntityId"].Should().Be(entityId.ToString());
        error.Properties["VersionId"].Should().NotBeNull();
        error.Properties["Problem"]!.ToString().Should().Contain(named);
    }

    [Theory]
    [InlineData("version", "text")]
    [InlineData("validFrom", "2026-11-01")]
    [InlineData("isCurrent", "yes")]
    [InlineData("status", 3)]
    [InlineData("status", "")]
    public async Task AVersionValueOfTheWrongType_Is500_AndLoggedAsAnError(string element, object value)
    {
        var entityId = await World.SeedBrokenAsync(Mongo, document => document[element] = BsonValue.Create(value));

        var (response, logs) = await GetLogged($"{Base}/accreditations/{entityId}/versions");

        await AssertProblem(response, HttpStatusCode.InternalServerError, "invalid_stored_record");
        TheError(logs, "Admin Operator journey versions").Properties["Problem"]!.ToString().Should().Contain(element);
    }

    [Theory]
    [InlineData("changedBy")]
    [InlineData("correlationId")]
    [InlineData("applicationId")]
    [InlineData("details")]
    public async Task AnOptionalChangeValueOfTheWrongType_Is500_NotDropped(string element)
    {
        var entityId = await World.SeedBrokenAsync(Mongo, document => document["lastChange"].AsBsonDocument[element] = 12);

        var (response, logs) = await GetLogged($"{Base}/accreditations/{entityId}/versions");

        await AssertProblem(response, HttpStatusCode.InternalServerError, "invalid_stored_record");
        TheError(logs, "Admin Operator journey versions").Properties["Problem"]!.ToString().Should().Contain(element);
    }

    [Fact]
    public async Task AVersionWhoseIdIsNotAnObjectId_Is500_AndLoggedAsAnError_NotAPlain500()
    {
        var entityId = await World.SeedWrongIdAsync(Mongo);

        var (response, logs) = await GetLogged($"{Base}/accreditations/{entityId}/versions");

        await AssertProblem(response, HttpStatusCode.InternalServerError, "invalid_stored_record");
        var error = TheError(logs, "Admin Operator journey versions");
        error.Properties["EntityId"].Should().Be(entityId.ToString());
        error.Properties["Problem"]!.ToString().Should().Contain("_id");
    }

    [Fact]
    public async Task ARecordWithNoCurrentVersion_Is500_AndLoggedAsAnError()
    {
        var entityId = await World.SeedBrokenAsync(Mongo, document => document["isCurrent"] = false);

        var (response, logs) = await GetLogged($"{Base}/accreditations/{entityId}/versions");

        await AssertProblem(response, HttpStatusCode.InternalServerError, "invalid_stored_record");
        var error = TheError(logs, "Admin Operator journey versions");
        error.Properties["EntityId"].Should().Be(entityId.ToString());
        error.Properties["Problem"]!.ToString().Should().Contain("no current version");
    }

    [Fact]
    public async Task ARecordWithTwoCurrentVersions_Is500_AndLoggedAsAnError()
    {
        var entityId = await World.SeedTwoCurrentAsync(Mongo);

        var (response, logs) = await GetLogged($"{Base}/accreditations/{entityId}/versions");

        await AssertProblem(response, HttpStatusCode.InternalServerError, "invalid_stored_record");
        TheError(logs, "Admin Operator journey versions").Properties["Problem"]!.ToString().Should().Contain("2 current versions");
    }

    // ---- query time limit ----

    [Theory]
    [InlineData("accreditations/{0}")]
    [InlineData("accreditations/{0}/versions")]
    [InlineData("organisations/{0}")]
    public async Task AReadTheDatabaseStopped_Is503_AsAProblem(string route)
    {
        var client = _fixture.TimingOutClient();

        var response = await client.SendAsync(
            ServiceClientSigner.Request(
                HttpMethod.Get,
                $"{Base}/{string.Format(route, ObjectId.GenerateNewId())}",
                AdminClientId,
                AdminSecret
            ),
            Ct
        );

        await AssertProblem(response, HttpStatusCode.ServiceUnavailable, "query_timeout");
    }

    // Mongo stopping a query after its MaxTime. Ephemeral Mongo can't be made to run slowly, so this one is faked.
    private static IMongoDbClientFactory TimingOutMongo()
    {
        var collection = Substitute.For<IMongoCollection<BsonDocument>>();
        collection
            .FindAsync(
                Arg.Any<FilterDefinition<BsonDocument>>(),
                Arg.Any<FindOptions<BsonDocument, BsonDocument>>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(TimeoutException());
        var mongo = Substitute.For<IMongoDbClientFactory>();
        mongo.GetCollection<BsonDocument>(Arg.Any<string>()).Returns(collection);
        return mongo;
    }

    private static MongoExecutionTimeoutException TimeoutException() =>
        (MongoExecutionTimeoutException)
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MongoExecutionTimeoutException));

    // One record of each versioned type with three versions, another record with two, and what each test needs besides.
    internal sealed class World
    {
        public static readonly ObjectId ApprovingApplication = ObjectId.GenerateNewId();

        public ObjectId Organisation { get; } = ObjectId.GenerateNewId();
        public ObjectId SingleVersionAccreditation { get; } = ObjectId.GenerateNewId();
        public ObjectId UnmappedRegistrationVersion { get; } = ObjectId.GenerateNewId();
        public ObjectId OrsChangeApplicationEntity { get; } = ObjectId.GenerateNewId();
        public List<ObjectId> OrsChangeApplicationVersions { get; } = [ObjectId.GenerateNewId(), ObjectId.GenerateNewId()];
        public Dictionary<string, Record> Records { get; } = [];

        public sealed record Record(
            ObjectId EntityId,
            IReadOnlyList<ObjectId> VersionIdsNewestFirst,
            IReadOnlyList<string> StatusesNewestFirst,
            ObjectId OtherEntityId,
            IReadOnlyList<ObjectId> OtherVersionIds
        );

        private static ChangeInfo[] Changes => [
            new() { Reason = ChangeReason.ReExImport },
            new() { Reason = ChangeReason.TonnageBandChanged, ChangedBy = "dev-seed" },
            new()
            {
                Reason = ChangeReason.Suspended,
                ChangedBy = "Sam Support",
                CorrelationId = "corr-3",
                ApplicationId = ApprovingApplication,
                Details = new Dictionary<string, string> { ["orsId"] = "ORS-0001" },
            },
        ];

        public async Task SeedAsync(IMongoDbClientFactory mongo)
        {
            await mongo
                .GetCollection<OrganisationEntity>(DomainModelCollections.Organisations)
                .InsertOneAsync(
                    new OrganisationEntity
                    {
                        Id = Organisation,
                        ReExOrganisationId = "reex-org-a",
                        OrganisationNumber = 500112,
                        Name = "Harbourside Plastics Ltd",
                        ContactDetails = new ContactPerson { FullName = "Jo Bloggs", Email = "jo.bloggs@example.com" },
                        UpdatedAt = T0,
                    }
                );

            Records["accreditations"] = await SeedAsync<AccreditationEntity>(
                mongo,
                DomainModelCollections.AccreditationVersions,
                () => new AccreditationEntity(),
                (e, v) =>
                {
                    e.AccreditationNumber = "A27ER5001120018PL";
                    e.Status = v == 3 ? AccreditationStatus.Suspended : AccreditationStatus.Approved;
                    e.Year = 2027;
                },
                e => e.Status.ToString()
            );
            Records["applications"] = await SeedAsync<ApplicationEntity>(
                mongo,
                DomainModelCollections.ApplicationVersions,
                () => new ApplicationEntity { ReExOrganisationId = "reex-org-a", Details = new AccreditationDetails { Kind = AccreditationKind.New, Year = 2027 } },
                (e, v) =>
                {
                    e.Status = v == 1 ? ApplicationStatus.Submitted : v == 2 ? ApplicationStatus.Queried : ApplicationStatus.Approved;
                },
                e => e.Status.ToString()
            );
            Records["registrations"] = await SeedAsync<RegistrationEntity>(
                mongo,
                DomainModelCollections.RegistrationVersions,
                () => new RegistrationEntity(),
                (e, v) =>
                {
                    e.OrganisationId = Organisation;
                    e.RegistrationNumber = "R25ER5001120018PL";
                    e.Status = v == 1 ? RegistrationStatus.Created : RegistrationStatus.Approved;
                    e.Material = MaterialType.Plastic;
                },
                e => e.Status.ToString()
            );
            Records["overseas-sites"] = await SeedAsync<OverseasSiteEntity>(
                mongo,
                DomainModelCollections.OverseasSiteVersions,
                () => new OverseasSiteEntity(),
                (e, v) =>
                {
                    e.OrsId = "ORS-0001";
                    e.Status = v == 1 ? OverseasSiteStatus.Proposed : OverseasSiteStatus.Active;
                    e.Country = "Netherlands";
                },
                e => e.Status.ToString()
            );

            // A record with one version.
            var single = new AccreditationEntity
            {
                Id = ObjectId.GenerateNewId(),
                EntityId = SingleVersionAccreditation,
                Version = 1,
                IsCurrent = true,
                ValidFrom = T0,
                AccreditationNumber = "A27SINGLE",
                LastChange = new ChangeInfo { Reason = ChangeReason.Migration },
            };
            await mongo
                .GetCollection<AccreditationEntity>(DomainModelCollections.AccreditationVersions)
                .InsertOneAsync(single);

            // An ORS-change application: another application type in the same collection, stored as raw as it would be.
            await mongo
                .GetCollection<BsonDocument>(DomainModelCollections.ApplicationVersions)
                .InsertManyAsync(
                    OrsChangeApplicationVersions.Select((id, i) =>
                        Stored(OrsChangeApplicationEntity, i + 1, current: i == 1).Set("_id", id).Set("applicationType", "OrsChange")
                    )
                );

            // A stored document with a field the model doesn't know, as a newer deployment would write it.
            await mongo
                .GetCollection<BsonDocument>(DomainModelCollections.RegistrationVersions)
                .InsertOneAsync(
                    new BsonDocument
                    {
                        { "_id", UnmappedRegistrationVersion },
                        { "entityId", ObjectId.GenerateNewId() },
                        { "version", 1L },
                        { "validFrom", T0 },
                        { "validTo", VersionSentinel.ValidTo },
                        { "isCurrent", true },
                        { "lastChange", new BsonDocument("reason", "Migration") },
                        { "registrationNumber", "R25UNMAPPED" },
                        { "someFutureField", new BsonDocument("nested", 7) },
                    }
                );
        }

        // Three versions written out of order, so the order the list returns is the version order, plus another record's two.
        private static async Task<Record> SeedAsync<T>(
            IMongoDbClientFactory mongo,
            string collection,
            Func<T> create,
            Action<T, int> fill,
            Func<T, string> status
        )
            where T : VersionedEntityBase
        {
            var records = mongo.GetCollection<T>(collection);
            var entityId = ObjectId.GenerateNewId();
            var versions = Enumerable.Range(1, 3).Select(v => Version(create, entityId, v, 3, Changes[v - 1], fill)).ToList();
            await records.InsertManyAsync([versions[1], versions[2], versions[0]]);

            var otherId = ObjectId.GenerateNewId();
            var other = new[] { Version(create, otherId, 1, 2, Changes[0], fill), Version(create, otherId, 2, 2, Changes[1], fill) };
            await records.InsertManyAsync(other);

            return new Record(
                entityId,
                versions.AsEnumerable().Reverse().Select(v => v.Id).ToList(),
                versions.AsEnumerable().Reverse().Select(status).ToList(),
                otherId,
                other.Select(v => v.Id).ToList()
            );
        }

        private static T Version<T>(Func<T> create, ObjectId entityId, int version, int of, ChangeInfo change, Action<T, int> fill)
            where T : VersionedEntityBase
        {
            var entity = create();
            entity.Id = ObjectId.GenerateNewId();
            entity.EntityId = entityId;
            entity.Version = version;
            entity.ValidFrom = T0.AddHours(version);
            entity.ValidTo = version == of ? VersionSentinel.ValidTo : T0.AddHours(version + 1);
            entity.IsCurrent = version == of;
            entity.LastChange = change;
            fill(entity, version);
            return entity;
        }

        private static BsonDocument Stored(ObjectId entityId, int version, bool current) =>
            new()
            {
                { "_id", ObjectId.GenerateNewId() },
                { "entityId", entityId },
                { "version", (long)version },
                { "validFrom", T0.AddHours(version) },
                { "validTo", current ? VersionSentinel.ValidTo : T0.AddHours(version + 1) },
                { "isCurrent", current },
                { "status", "Approved" },
                { "lastChange", new BsonDocument("reason", "Migration") },
            };

        /// <summary>An accreditation whose current version <paramref name="break"/>s a stored value (its first version is whole).</summary>
        public static async Task<ObjectId> SeedBrokenAsync(IMongoDbClientFactory mongo, Action<BsonDocument> @break)
        {
            var entityId = ObjectId.GenerateNewId();
            var current = Stored(entityId, 2, current: true);
            @break(current);
            await mongo
                .GetCollection<BsonDocument>(DomainModelCollections.AccreditationVersions)
                .InsertManyAsync([Stored(entityId, 1, current: false), current]);
            return entityId;
        }

        /// <summary>An accreditation with a version whose <c>_id</c> is text, not an ObjectId.</summary>
        public static async Task<ObjectId> SeedWrongIdAsync(IMongoDbClientFactory mongo)
        {
            var entityId = ObjectId.GenerateNewId();
            await mongo
                .GetCollection<BsonDocument>(DomainModelCollections.AccreditationVersions)
                .InsertOneAsync(Stored(entityId, 1, current: true).Set("_id", "not-an-object-id"));
            return entityId;
        }

        public static async Task<ObjectId> SeedTwoCurrentAsync(IMongoDbClientFactory mongo)
        {
            var entityId = ObjectId.GenerateNewId();
            await mongo
                .GetCollection<BsonDocument>(DomainModelCollections.AccreditationVersions)
                .InsertManyAsync([Stored(entityId, 1, current: true), Stored(entityId, 2, current: true)]);
            return entityId;
        }
    }
}
