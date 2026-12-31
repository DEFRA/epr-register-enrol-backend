using System.Net;
using System.Text.Json;
using EprRegisterEnrolBackend.AdminApi.OperatorJourney;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static EprRegisterEnrolBackend.Test.TestSupport.ProblemAssertions;

namespace EprRegisterEnrolBackend.Test.AdminApi;

// RA-823: the migration conflicts record type of the Operator journey search, and the read of one conflict for the
// conflict page. Driven the way the admin service calls it (signed, through the real host outside Development) over a
// real ephemeral Mongo. Every test only reads the seeded world (the ones that need a broken stored conflict insert and
// remove their own), so the class shares one host and one database, and its tests run one at a time, so the shared log
// can be cleared before each request.
public class OperatorJourneyMigrationConflictEndpointTests
    : IClassFixture<OperatorJourneyMigrationConflictEndpointTests.Fixture>
{
    private const string AdminClientId = "epr-register-enrol-admin";
    private const string AdminSecret = "admin-integration-secret";
    private const string ReExClientId = "epr-backend";
    private const string ReExSecret = "reex-integration-secret";
    private const string Path = "/admin/operator-journey/migration-conflicts";

    private readonly Fixture _fixture;

    public OperatorJourneyMigrationConflictEndpointTests(Fixture fixture) => _fixture = fixture;

    private World _world => _fixture.World;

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
                "admin_oj_conflicts",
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

        // The same app and database, with the query time limit hit (Ephemeral Mongo can't be made to run slowly).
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

    private Task<HttpResponseMessage> Get(string path, string clientId = AdminClientId, string secret = AdminSecret) =>
        _fixture.Client.SendAsync(ServiceClientSigner.Request(HttpMethod.Get, path, clientId, secret), Ct);

    private async Task<JsonElement> Page(string query)
    {
        var response = await Get($"{Path}{query}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
    }

    private async Task<List<ObjectId>> Ids(string query) =>
        (await Page(query))
            .GetProperty("items")
            .EnumerateArray()
            .Select(i => ObjectId.Parse(i.GetProperty("id").GetString()))
            .ToList();

    private static JsonElement Row(JsonElement page, ObjectId id) =>
        page.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id.ToString());

    // ---- AC01: with no search or filters, every recorded conflict ----

    [Fact]
    public async Task NoSearchOrFilters_ListsEveryRecordedConflict()
    {
        var page = await Page("?limit=100");

        page.GetProperty("totalItems").GetInt32().Should().Be(_world.All.Count);
        (await Ids("?limit=100")).Should().BeEquivalentTo(_world.All.Select(c => c.Id));
    }

    // ---- AC04: the rows, most recently recorded first ----

    [Fact]
    public async Task Rows_AreMostRecentlyRecordedFirst_ThenByIdWhenRecordedTogether()
    {
        var expected = _world.All.OrderByDescending(c => c.RecordedAt).ThenByDescending(c => c.Id).Select(c => c.Id);

        (await Ids("?limit=100")).Should().Equal(expected);
        // Recorded at the same moment, the later id comes first.
        (await Ids("?limit=100")).IndexOf(_world.Blank.Id).Should().BeLessThan((await Ids("?limit=100")).IndexOf(_world.Renumbered.Id));
    }

    [Fact]
    public async Task ARow_ShowsTheKind_TheIds_TheSite_TheNumberOfApplications_AndWhenItWasRecorded()
    {
        var row = Row(await Page("?limit=100"), _world.OrsDetails.Id);

        row.EnumerateObject()
            .Select(p => p.Name)
            .Should()
            .BeEquivalentTo(
                "id",
                "kind",
                "reExRegistrationId",
                "registrationId",
                "orsId",
                "siteNumber",
                "applicationCount",
                "recordedAt"
            );
        row.GetProperty("kind").GetString().Should().Be("OrsDetailsDiffer");
        row.GetProperty("reExRegistrationId").GetString().Should().Be(World.ReExRegistrationA);
        row.GetProperty("registrationId").GetString().Should().Be(_world.RegistrationA.ToString());
        row.GetProperty("orsId").GetString().Should().Be("ORS-0001");
        row.GetProperty("siteNumber").GetString().Should().Be("001");
        row.GetProperty("applicationCount").GetInt32().Should().Be(3);
        row.GetProperty("recordedAt").GetString().Should().Be("2026-11-01T14:00:00Z");
    }

    // AC04 "(where held)": what a conflict does not hold is null, and a ReEx registration id is sent as stored,
    // blank when the Legacy application held none: never made up.
    [Fact]
    public async Task WhatAConflictDoesNotHold_IsNull_AndABlankReExRegistrationId_IsSentAsStored()
    {
        var row = Row(await Page("?limit=100"), _world.Blank.Id);

        row.GetProperty("reExRegistrationId").GetString().Should().Be("");
        row.GetProperty("registrationId").ValueKind.Should().Be(JsonValueKind.Null);
        row.GetProperty("orsId").ValueKind.Should().Be(JsonValueKind.Null);
        row.GetProperty("siteNumber").ValueKind.Should().Be(JsonValueKind.Null);
    }

    // The applications concerned are those listed plus the one whose values were kept, which a details conflict
    // does not list; each once.
    [Theory]
    [InlineData(nameof(World.OrsDetails), 3)] // two listed, and a winner not listed
    [InlineData(nameof(World.Duplicates), 2)] // two listed, no winner
    [InlineData(nameof(World.Renumbered), 1)] // the winner is also listed: counted once
    [InlineData(nameof(World.NumberDiffers), 1)] // a winner only
    [InlineData(nameof(World.NumberMissing), 0)] // neither
    public async Task TheNumberOfApplications_CountsTheListedOnesAndTheKeptOne_EachOnce(string conflict, int count)
    {
        var row = Row(await Page("?limit=100"), _world.Named(conflict).Id);

        row.GetProperty("applicationCount").GetInt32().Should().Be(count);
    }

    // ---- AC02: a search by any of the IDs finds every conflict that names it ----

    [Theory]
    [InlineData("{ReExA}", "OrsDetails,Duplicates")]
    [InlineData("{ReExA}&searchFields=reExRegistrationId", "OrsDetails,Duplicates")]
    [InlineData("{RegistrationA}", "OrsDetails,Duplicates")]
    [InlineData("{RegistrationB}&searchFields=registrationId", "Renumbered,NumberDiffers")]
    [InlineData("{ApplicationA1}", "OrsDetails,Duplicates")] // kept on one, listed on the other
    [InlineData("{ApplicationA3}&searchFields=applicationId", "OrsDetails")]
    [InlineData("{ApplicationB2}&searchFields=applicationId", "NumberDiffers")] // kept only
    [InlineData("{ApplicationB1}", "Renumbered")]
    [InlineData("ORS-0001", "OrsDetails")]
    [InlineData("ORS-0002&searchFields=orsId", "Renumbered")]
    [InlineData("{Renumbered}&searchFields=id", "Renumbered")]
    [InlineData("{Renumbered}", "Renumbered")]
    public async Task ASearchByAnId_FindsEveryConflictThatNamesIt_NewestFirst(string q, string expected)
    {
        var ids = await Ids($"?q={_world.Resolve(q)}");

        ids.Should().Equal(expected.Split(',').Select(name => _world.Named(name).Id));
    }

    [Theory]
    [InlineData("{ApplicationA1}&searchFields=registrationId")]
    [InlineData("{RegistrationA}&searchFields=applicationId")]
    [InlineData("{RegistrationA}&searchFields=id")]
    [InlineData("{ReExA}&searchFields=orsId")]
    [InlineData("ORS-0001&searchFields=reExRegistrationId")]
    public async Task ASearch_OnlyLooksInTheFieldsItNames(string q)
    {
        (await Ids($"?q={_world.Resolve(q)}")).Should().BeEmpty();
    }

    // An ID is matched whole and exactly: part of one, or one in another case, names nothing.
    [Theory]
    [InlineData("ORS-000")]
    [InlineData("ors-0001")]
    [InlineData("R25ER500112")]
    [InlineData("r25er5001120018pl")]
    [InlineData("{NothingNamesThis}")]
    public async Task AnIdNoConflictNames_IsAnEmptyPage_NotAnError(string q)
    {
        var page = await Page($"?q={_world.Resolve(q)}");

        page.GetProperty("totalItems").GetInt32().Should().Be(0);
        page.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    // An ObjectId is the same id in upper or lower case hex; the text ids keep their case (above).
    [Theory]
    [InlineData("{ApplicationB2}", "NumberDiffers")]
    [InlineData("{ApplicationA3}&searchFields=applicationId", "OrsDetails")]
    [InlineData("{RegistrationB}&searchFields=registrationId", "Renumbered,NumberDiffers")]
    [InlineData("{Renumbered}&searchFields=id", "Renumbered")]
    public async Task AnObjectIdInUpperCase_FindsTheSameConflicts(string q, string expected)
    {
        var resolved = _world.Resolve(q);
        var id = resolved.Split('&')[0];
        var upper = id.ToUpperInvariant() + resolved[id.Length..];
        upper.Should().NotBe(resolved);

        var ids = await Ids($"?q={upper}");

        ids.Should().Equal(expected.Split(',').Select(name => _world.Named(name).Id));
    }

    [Fact]
    public async Task ATrimmedSearch_IsTheSameSearch()
    {
        (await Ids($"?q=%20{World.ReExRegistrationA}%20"))
            .Should()
            .Equal(_world.OrsDetails.Id, _world.Duplicates.Id);
    }

    // ---- AC03: any of the selected kinds ----

    [Theory]
    [InlineData("kind=OrsIdMissing", "Blank")]
    [InlineData("kind=OrsDetailsDiffer&kind=DuplicateLiveApplications", "OrsDetails,Duplicates")]
    [InlineData("kind=OrsIdMissing&kind=OrsIdMissing", "Blank")]
    [InlineData("kind=InterimSiteRenumbered&q={RegistrationB}", "Renumbered")]
    [InlineData("kind=AccreditationNumberDiffers&q={RegistrationA}", "")]
    [InlineData("kind=SiteApprovalDatesDiffer", "")]
    public async Task AKindFilter_ListsTheConflictsOfAnyOfTheSelectedKinds(string query, string expected)
    {
        var ids = await Ids($"?{_world.Resolve(query)}");

        ids.Should().Equal(expected.Length == 0 ? [] : expected.Split(',').Select(name => _world.Named(name).Id));
    }

    [Fact]
    public async Task AKindFilter_CountsEveryMatch()
    {
        var page = await Page("?kind=ReExDetailsDiffer");

        page.GetProperty("totalItems").GetInt32().Should().Be(World.BulkCount);
    }

    // ---- AC06: 50 a page, with the total ----

    [Fact]
    public async Task MoreThan50Matches_Are50APage_WithTheTotal()
    {
        var first = await Page("");
        var second = await Page("?pageNumber=2");

        first.GetProperty("pageNumber").GetInt32().Should().Be(1);
        first.GetProperty("limit").GetInt32().Should().Be(50);
        first.GetProperty("totalItems").GetInt32().Should().Be(_world.All.Count);
        first.GetProperty("items").GetArrayLength().Should().Be(50);
        second.GetProperty("pageNumber").GetInt32().Should().Be(2);
        second.GetProperty("totalItems").GetInt32().Should().Be(_world.All.Count);
        second.GetProperty("items").GetArrayLength().Should().Be(_world.All.Count - 50);
        (await Ids("")).Concat(await Ids("?pageNumber=2")).Should().Equal(await Ids("?limit=100"));
    }

    [Fact]
    public async Task APageBeyondTheLast_IsEmpty_WithTheTotal()
    {
        var page = await Page("?pageNumber=3");

        page.GetProperty("items").GetArrayLength().Should().Be(0);
        page.GetProperty("totalItems").GetInt32().Should().Be(_world.All.Count);
    }

    [Fact]
    public async Task ALimitOf100_IsTaken()
    {
        (await Page("?limit=100")).GetProperty("items").GetArrayLength().Should().Be(_world.All.Count);
    }

    // ---- AC05: one conflict, as stored, for the conflict page ----

    [Fact]
    public async Task AConflict_IsReadAsStored_WithItsRegistration_ItsApplications_AndTheOneKept()
    {
        var response = await Get($"{Path}/{_world.OrsDetails.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        body.GetProperty("_id").GetProperty("$oid").GetString().Should().Be(_world.OrsDetails.Id.ToString());
        body.GetProperty("kind").GetString().Should().Be("OrsDetailsDiffer");
        body.GetProperty("reExRegistrationId").GetString().Should().Be(World.ReExRegistrationA);
        body.GetProperty("registrationId").GetProperty("$oid").GetString().Should().Be(_world.RegistrationA.ToString());
        body.GetProperty("winnerApplicationId")
            .GetProperty("$oid")
            .GetString()
            .Should()
            .Be(_world.ApplicationA1.ToString());
        body.GetProperty("applicationIds")
            .EnumerateArray()
            .Select(a => a.GetProperty("$oid").GetString())
            .Should()
            .Equal(_world.ApplicationA2.ToString(), _world.ApplicationA3.ToString());
        body.GetProperty("orsId").GetString().Should().Be("ORS-0001");
        body.GetProperty("siteNumber").GetString().Should().Be("001");
        body.GetProperty("recordedAt").GetProperty("$date").GetString().Should().Be("2026-11-01T14:00:00Z");
    }

    // As stored: what the conflict does not hold is left out, never filled in, and a blank ReEx id stays blank.
    [Fact]
    public async Task AConflictHoldingNoRegistrationOrWinner_IsReadWithoutThem()
    {
        var response = await Get($"{Path}/{_world.Blank.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        body.EnumerateObject()
            .Select(p => p.Name)
            .Should()
            .BeEquivalentTo("_id", "kind", "reExRegistrationId", "applicationIds", "recordedAt");
        body.GetProperty("reExRegistrationId").GetString().Should().Be("");
    }

    [Fact]
    public async Task AConflictNobodyRecorded_IsRecordNotFound()
    {
        await AssertProblem(
            await Get($"{Path}/{ObjectId.GenerateNewId()}"),
            HttpStatusCode.NotFound,
            "record_not_found"
        );
    }

    [Theory]
    [InlineData("not-an-id")]
    [InlineData("6650f1c2a4b3d2e1f0a9b8c")]
    [InlineData("6650f1c2a4b3d2e1f0a9b8c7a")]
    [InlineData("6650f1c2a4b3d2e1f0a9b8zz")]
    [InlineData("%206650f1c2a4b3d2e1f0a9b8c7")]
    public async Task AMalformedId_Is400_AndIsLoggedAtWarning_WithoutTheValue(string id)
    {
        _fixture.Logs.Clear();

        await AssertProblem(await Get($"{Path}/{id}"), HttpStatusCode.BadRequest, "invalid_id");

        var warning = _fixture.Logs.Entries.Should()
            .ContainSingle(e => e.LogLevel == LogLevel.Warning && e.Message.StartsWith("Admin Operator journey read ("))
            .Subject;
        warning.Properties["Code"].Should().Be("invalid_id");
        warning.Properties["RecordTypePath"].Should().Be("migration-conflicts");
        warning.Message.Should().NotContain(Uri.UnescapeDataString(id).Trim());
    }

    [Fact]
    public async Task AReadWithAQueryParameter_Is400()
    {
        await AssertProblem(
            await Get($"{Path}/{_world.OrsDetails.Id}?kind=OrsDetailsDiffer"),
            HttpStatusCode.BadRequest,
            "unknown_parameter"
        );
    }

    // Conflicts are not versioned: one document per conflict.
    [Fact]
    public async Task AConflictsVersions_AreNotVersioned()
    {
        await AssertProblem(
            await Get($"{Path}/{_world.OrsDetails.Id}/versions"),
            HttpStatusCode.NotFound,
            "not_versioned"
        );
    }

    // ---- what a direct API call could send ----

    [Theory]
    [InlineData("kind=orsDetailsDiffer")]
    [InlineData("kind=ORSDETAILSDIFFER")]
    [InlineData("kind=0")]
    [InlineData("kind=")]
    [InlineData("kind=%20OrsIdMissing")]
    [InlineData("kind=NotAKind")]
    [InlineData("kind=OrsIdMissing&kind=NotAKind")]
    public async Task AnUnknownKind_Is400_AndIsLoggedAtWarning_WithoutTheValue(string query)
    {
        _fixture.Logs.Clear();

        await AssertProblem(await Get($"{Path}?{query}"), HttpStatusCode.BadRequest, "invalid_kind");

        var warning = _fixture.Logs.Entries.Should()
            .ContainSingle(e => e.LogLevel == LogLevel.Warning && e.Message.StartsWith("Admin Operator journey search ("))
            .Subject;
        warning.Properties["Code"].Should().Be("invalid_kind");
        warning.Properties["RecordTypePath"].Should().Be("migration-conflicts");
        warning.Message.Should().NotContain("NotAKind");
        _fixture.Logs.Entries.Should().NotContain(e => e.LogLevel >= LogLevel.Error);
    }

    [Theory]
    [InlineData("limit=101", "invalid_limit")]
    [InlineData("limit=0", "invalid_limit")]
    [InlineData("limit=fifty", "invalid_limit")]
    [InlineData("pageNumber=0", "invalid_page_number")]
    [InlineData("pageNumber=-1", "invalid_page_number")]
    [InlineData("pageNumber=one", "invalid_page_number")]
    [InlineData("q=a&q=b", "invalid_q")]
    [InlineData("q=ORS%0A0001", "invalid_q")]
    [InlineData("searchFields=applicationIds", "invalid_search_fields")]
    [InlineData("searchFields=winnerApplicationId", "invalid_search_fields")]
    [InlineData("searchFields=kind", "invalid_search_fields")]
    [InlineData("searchFields=ReExRegistrationId", "invalid_search_fields")]
    [InlineData("registrationId=6650f1c2a4b3d2e1f0a9b8c7", "unknown_parameter")]
    [InlineData("applicationId=6650f1c2a4b3d2e1f0a9b8c7", "unknown_parameter")]
    [InlineData("Kind=OrsIdMissing", "unknown_parameter")]
    [InlineData("status=Approved", "unknown_parameter")]
    public async Task ABadParameter_Is400_WithItsCode(string query, string code)
    {
        await AssertProblem(await Get($"{Path}?{query}"), HttpStatusCode.BadRequest, code);
    }

    [Fact]
    public async Task AQOver100Characters_Is400()
    {
        await AssertProblem(await Get($"{Path}?q={new string('a', 101)}"), HttpStatusCode.BadRequest, "invalid_q");
    }

    [Theory]
    [InlineData("")]
    [InlineData("/{0}")]
    [InlineData("/{0}/versions")]
    public async Task AnotherKnownClient_Is403(string route)
    {
        var response = await Get($"{Path}{string.Format(route, _world.OrsDetails.Id)}", ReExClientId, ReExSecret);

        await AssertProblem(response, HttpStatusCode.Forbidden, "forbidden");
    }

    [Theory]
    [InlineData("")]
    [InlineData("/{0}")]
    public async Task AnUnsignedRequest_Is401(string route)
    {
        var response = await _fixture.Client.GetAsync($"{Path}{string.Format(route, _world.OrsDetails.Id)}", Ct);

        await AssertProblem(response, HttpStatusCode.Unauthorized, "missing_header");
    }

    [Theory]
    [InlineData("")]
    [InlineData("?q=ORS-0001&kind=OrsDetailsDiffer")]
    [InlineData("/{0}")]
    public async Task AQueryTheDatabaseStopped_Is503_AsAProblem(string route)
    {
        var response = await _fixture
            .TimingOutClient()
            .SendAsync(
                ServiceClientSigner.Request(
                    HttpMethod.Get,
                    $"{Path}{string.Format(route, _world.OrsDetails.Id)}",
                    AdminClientId,
                    AdminSecret
                ),
                Ct
            );

        await AssertProblem(response, HttpStatusCode.ServiceUnavailable, "query_timeout");
        response.Headers.RetryAfter.Should().NotBeNull();
    }

    // ---- a stored conflict the row can't be built from fails loudly ----

    // Every writer sets the kind, the ReEx registration id and when it was recorded. A stored conflict without one,
    // or with a kind this service doesn't know, fails the search and is logged at Error: never listed as the first
    // kind, the year 1 or a made-up id.
    [Theory]
    [InlineData("kind", null)]
    [InlineData("kind", "NotAKind")]
    [InlineData("recordedAt", null)]
    [InlineData("reExRegistrationId", null)]
    public async Task AStoredConflictMissingARequiredValue_FailsTheSearch_AndIsLoggedAsAnError(
        string element,
        string? value
    )
    {
        var broken = new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() },
            { "kind", "OrsIdMissing" },
            { "reExRegistrationId", "R25ER5009999999PL" },
            { "applicationIds", new BsonArray() },
            { "recordedAt", new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
        };
        if (value is null)
            broken.Remove(element);
        else
            broken[element] = value;
        var conflicts = _fixture.Mongo.GetCollection<BsonDocument>(DomainModelCollections.MigrationConflicts);
        await conflicts.InsertOneAsync(broken, cancellationToken: Ct);
        _fixture.Logs.Clear();
        try
        {
            var response = await Get($"{Path}?limit=100");

            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
            _fixture.Logs.Entries.Should().Contain(e => e.LogLevel == LogLevel.Error);
        }
        finally
        {
            await conflicts.DeleteOneAsync(new BsonDocument("_id", broken["_id"]), Ct);
        }
    }

    // Only the admin read is strict. The migration and the live dual-write read their own conflicts back too, and an
    // older stored conflict without a value the admin search requires must never stop them.
    [Theory]
    [InlineData("recordedAt")]
    [InlineData("reExRegistrationId")]
    public async Task AStoredConflictMissingAValueTheAdminRequires_StillReadsForTheMigration(string element)
    {
        var applicationId = ObjectId.GenerateNewId();
        var older = new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() },
            { "kind", "SeededDetailsDiffer" },
            { "reExRegistrationId", "R25ER5009999998PL" },
            { "applicationIds", new BsonArray { applicationId } },
            { "recordedAt", new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
        };
        older.Remove(element);
        var conflicts = _fixture.Mongo.GetCollection<BsonDocument>(DomainModelCollections.MigrationConflicts);
        await conflicts.InsertOneAsync(older, cancellationToken: Ct);
        try
        {
            var persistence = new MigrationConflictPersistence(_fixture.Mongo, NullLoggerFactory.Instance);
            using var session = await _fixture.Mongo.GetClient().StartSessionAsync(cancellationToken: Ct);

            (await persistence.ExistsAsync(MigrationConflictKind.SeededDetailsDiffer, applicationId, session, Ct))
                .Should()
                .BeTrue();
            (await persistence.ForApplicationAsync(applicationId, session, Ct))
                .Select(c => c.Kind)
                .Should()
                .Equal(MigrationConflictKind.SeededDetailsDiffer);
        }
        finally
        {
            await conflicts.DeleteOneAsync(new BsonDocument("_id", older["_id"]), Ct);
        }
    }

    // Mongo stopping a query after its MaxTime, on the search's count and the read's find.
    private static IMongoDbClientFactory TimingOutMongo()
    {
        var conflicts = Substitute.For<IMongoCollection<MigrationConflict>>();
        conflicts
            .CountDocumentsAsync(
                Arg.Any<FilterDefinition<MigrationConflict>>(),
                Arg.Any<CountOptions>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(TimeoutException());
        var documents = Substitute.For<IMongoCollection<BsonDocument>>();
        documents
            .FindAsync(
                Arg.Any<FilterDefinition<BsonDocument>>(),
                Arg.Any<FindOptions<BsonDocument, BsonDocument>>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(TimeoutException());
        var mongo = Substitute.For<IMongoDbClientFactory>();
        mongo.GetCollection<MigrationConflict>(Arg.Any<string>()).Returns(conflicts);
        mongo.GetCollection<BsonDocument>(Arg.Any<string>()).Returns(documents);
        return mongo;
    }

    private static MongoExecutionTimeoutException TimeoutException() =>
        (MongoExecutionTimeoutException)
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MongoExecutionTimeoutException));

    // Six conflicts the tests name, two of them recorded at the same moment, and 50 older ones, so there is more
    // than one page of 50.
    internal sealed class World
    {
        public const string ReExRegistrationA = "R25ER5001120018PL";
        public const string ReExRegistrationB = "R25ER5001120019PL";
        public const int BulkCount = 50;

        private static readonly DateTime T0 = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);

        public ObjectId RegistrationA { get; } = ObjectId.GenerateNewId();
        public ObjectId RegistrationB { get; } = ObjectId.GenerateNewId();
        public ObjectId ApplicationA1 { get; } = ObjectId.GenerateNewId();
        public ObjectId ApplicationA2 { get; } = ObjectId.GenerateNewId();
        public ObjectId ApplicationA3 { get; } = ObjectId.GenerateNewId();
        public ObjectId ApplicationB1 { get; } = ObjectId.GenerateNewId();
        public ObjectId ApplicationB2 { get; } = ObjectId.GenerateNewId();
        public ObjectId ApplicationC1 { get; } = ObjectId.GenerateNewId();
        public ObjectId NothingNamesThis { get; } = ObjectId.GenerateNewId();

        public MigrationConflict OrsDetails { get; }
        public MigrationConflict Duplicates { get; }
        public MigrationConflict Renumbered { get; }
        public MigrationConflict Blank { get; }
        public MigrationConflict NumberDiffers { get; }
        public MigrationConflict NumberMissing { get; }
        public List<MigrationConflict> All { get; }

        public World()
        {
            OrsDetails = Conflict(
                MigrationConflictKind.OrsDetailsDiffer,
                ReExRegistrationA,
                RegistrationA,
                [ApplicationA2, ApplicationA3],
                ApplicationA1,
                T0.AddHours(5),
                "ORS-0001",
                "001"
            );
            Duplicates = Conflict(
                MigrationConflictKind.DuplicateLiveApplications,
                ReExRegistrationA,
                RegistrationA,
                [ApplicationA1, ApplicationA2],
                null,
                T0.AddHours(4)
            );
            // Generated before Blank, so Blank's id is the later one of the two recorded together.
            Renumbered = Conflict(
                MigrationConflictKind.InterimSiteRenumbered,
                ReExRegistrationB,
                RegistrationB,
                [ApplicationB1],
                ApplicationB1,
                T0.AddHours(3),
                "ORS-0002",
                "002"
            );
            Blank = Conflict(MigrationConflictKind.OrsIdMissing, "", null, [ApplicationC1], null, T0.AddHours(3));
            NumberDiffers = Conflict(
                MigrationConflictKind.AccreditationNumberDiffers,
                ReExRegistrationB,
                RegistrationB,
                [],
                ApplicationB2,
                T0.AddHours(2)
            );
            NumberMissing = Conflict(
                MigrationConflictKind.AccreditationNumberMissing,
                "R25ER5001120020PL",
                null,
                [],
                null,
                T0.AddHours(1)
            );
            All =
            [
                OrsDetails,
                Duplicates,
                Renumbered,
                Blank,
                NumberDiffers,
                NumberMissing,
                .. Enumerable
                    .Range(1, BulkCount)
                    .Select(i =>
                        Conflict(
                            MigrationConflictKind.ReExDetailsDiffer,
                            $"R25ER9{i:D9}PL",
                            null,
                            [ObjectId.GenerateNewId()],
                            null,
                            T0.AddMinutes(-i)
                        )
                    ),
            ];
        }

        public Task SeedAsync(IMongoDbClientFactory mongo) =>
            mongo
                .GetCollection<MigrationConflict>(DomainModelCollections.MigrationConflicts)
                .InsertManyAsync(All, cancellationToken: Ct);

        public MigrationConflict Named(string name) =>
            (MigrationConflict)typeof(World).GetProperty(name)!.GetValue(this)!;

        // The query with each {Name} swapped for that seeded id, or {ReExA} for ReEx registration A.
        public string Resolve(string query)
        {
            query = query.Replace("{ReExA}", ReExRegistrationA);
            foreach (var property in typeof(World).GetProperties())
            {
                var value = property.GetValue(this);
                var id = value switch
                {
                    ObjectId objectId => objectId.ToString(),
                    MigrationConflict conflict => conflict.Id.ToString(),
                    _ => null,
                };
                if (id is not null)
                    query = query.Replace($"{{{property.Name}}}", id);
            }

            return query;
        }

        private static MigrationConflict Conflict(
            MigrationConflictKind kind,
            string reExRegistrationId,
            ObjectId? registrationId,
            List<ObjectId> applicationIds,
            ObjectId? winner,
            DateTime recordedAt,
            string? orsId = null,
            string? siteNumber = null
        ) =>
            new()
            {
                Id = ObjectId.GenerateNewId(),
                Kind = kind,
                ReExRegistrationId = reExRegistrationId,
                RegistrationId = registrationId,
                ApplicationIds = applicationIds,
                WinnerApplicationId = winner,
                RecordedAt = recordedAt,
                OrsId = orsId,
                SiteNumber = siteNumber,
            };
    }
}
