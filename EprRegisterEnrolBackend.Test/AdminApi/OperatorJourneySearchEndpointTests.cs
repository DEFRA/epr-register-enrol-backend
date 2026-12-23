using System.Net;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AdminApi.OperatorJourney;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.Test.Auth;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using EprRegisterEnrolBackend.Utils.Mongo;
using FluentAssertions;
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

// RA-753: the Operator journey search, driven the way the admin service calls it (signed, through the
// real host outside Development) over a real ephemeral Mongo seeded with a small domain model: two
// organisations with a registration each, one with none, and an older version of several records that
// must never show. The class shares one host and one seeded database (a host per test starts the app's
// startup work against the shared mongod over and over); every test starts from the seeded database, so
// what one test adds is gone before the next.
public class OperatorJourneySearchEndpointTests
    : IClassFixture<OperatorJourneySearchEndpointTests.Fixture>,
        IAsyncLifetime
{
    private const string AdminClientId = "epr-register-enrol-admin";
    private const string AdminSecret = "admin-integration-secret";
    private const string ReExClientId = "epr-backend";
    private const string ReExSecret = "reex-integration-secret";
    private const string Base = "/admin/operator-journey";

    private static readonly DateTime T0 = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);

    // RA-497 T6: AccreditationA was moved to its band by an in-year upgrade approved on this date; AccreditationB has
    // kept the band it was approved on.
    private static readonly DateTime BandUpgradedOn = new(2027, 6, 10, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime AccreditationBApprovedAt = new(2026, 3, 2, 14, 30, 0, DateTimeKind.Utc);

    private readonly Fixture _fixture;

    public OperatorJourneySearchEndpointTests(Fixture fixture) => _fixture = fixture;

    private EphemeralMongoTestFactory Factory => _fixture.Factory;

    private HttpClient Client => _fixture.Client;

    public ValueTask InitializeAsync() => new(_fixture.Snapshot.RestoreAsync());

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public sealed class Fixture : IAsyncLifetime
    {
        private readonly MongoIntegrationFixture _mongo;

        public Fixture(MongoIntegrationFixture mongo) => _mongo = mongo;

        public EphemeralMongoTestFactory Factory { get; private set; } = null!;

        public HttpClient Client { get; private set; } = null!;

        internal World World { get; } = new();

        public DatabaseSnapshot Snapshot { get; private set; } = null!;

        public async ValueTask InitializeAsync()
        {
            Factory = new EphemeralMongoTestFactory(
                _mongo,
                "admin_oj_search",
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
            Client = Factory.CreateClient();
            await World.SeedAsync(Factory.Services.GetRequiredService<IMongoDbClientFactory>());
            Snapshot = await DatabaseSnapshot.CaptureAsync(Factory, Factory.DatabaseName);
        }

        // Disposing the factory drops the seeded database, so it doesn't pile up on the shared mongod.
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IMongoDbClientFactory Mongo => Factory.Services.GetRequiredService<IMongoDbClientFactory>();

    private Task<HttpResponseMessage> Get(string path, string clientId = AdminClientId, string secret = AdminSecret) =>
        Client.SendAsync(ServiceClientSigner.Request(HttpMethod.Get, path, clientId, secret), Ct);

    private async Task<JsonElement> Page(string path)
    {
        var response = await Get(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
    }

    private async Task<List<string>> Ids(string path) =>
        (await Page(path)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToList();

    public static TheoryData<string> Paths =>
        ["accreditations", "applications", "registrations", "organisations", "overseas-sites"];

    // ---- AC01, AC09, AC11: every current record, newest first, a page at a time ----

    [Theory]
    [InlineData("accreditations", 2)]
    [InlineData("applications", 6)]
    [InlineData("registrations", 3)]
    [InlineData("organisations", 4)]
    [InlineData("overseas-sites", 2)]
    public async Task WithNoSearchOrFilters_EveryCurrentRecordIsListed_WithTheDefaults(string type, int current)
    {
        var body = await Page($"{Base}/{type}");

        body.GetProperty("pageNumber").GetInt32().Should().Be(1);
        body.GetProperty("limit").GetInt32().Should().Be(50);
        body.GetProperty("totalItems").GetInt32().Should().Be(current);
        body.GetProperty("items").GetArrayLength().Should().Be(current);
    }

    [Fact]
    public async Task OlderVersions_AreNeverSearchedOrListed()
    {
        (await Ids($"{Base}/registrations?q=R24OLD")).Should().BeEmpty();
        (await Ids($"{Base}/accreditations?q=A26OLD")).Should().BeEmpty();
        (await Ids($"{Base}/accreditations?status=Cancelled")).Should().BeEmpty();
        (await Ids($"{Base}/overseas-sites?country=France")).Should().BeEmpty();
        (await Ids($"{Base}/applications?status=Withdrawn")).Should().BeEmpty();
    }

    // ---- RA-824 AC01: applications of every type, narrowed to the types asked for ----

    [Fact]
    public async Task WithNoApplicationType_EveryApplicationType_IsListed()
    {
        var items = (await Page($"{Base}/applications")).GetProperty("items").EnumerateArray().ToList();

        items.Select(i => i.GetProperty("applicationType").GetString())
            .Should().BeEquivalentTo(["AnnualCharge", "NewRegistration", "TonnageChange", "OrsChange", "Accreditation", "Accreditation"]);
    }

    [Theory]
    [InlineData("applicationType=Accreditation", "DraftApplicationB,ApplicationA")]
    [InlineData("applicationType=OrsChange", "OrsChangeApplication")]
    [InlineData("applicationType=TonnageChange", "TonnageChangeApplication")]
    [InlineData("applicationType=NewRegistration", "NewRegistrationApplication")]
    [InlineData("applicationType=AnnualCharge", "AnnualChargeApplication")]
    [InlineData("applicationType=OrsChange&applicationType=AnnualCharge", "AnnualChargeApplication,OrsChangeApplication")]
    [InlineData("applicationType=Accreditation&applicationType=NewRegistration", "NewRegistrationApplication,DraftApplicationB,ApplicationA")]
    [InlineData("applicationType=TonnageChange&applicationType=TonnageChange", "TonnageChangeApplication")]
    [InlineData(
        "applicationType=Accreditation&applicationType=OrsChange&applicationType=TonnageChange&applicationType=NewRegistration&applicationType=AnnualCharge",
        "AnnualChargeApplication,NewRegistrationApplication,TonnageChangeApplication,OrsChangeApplication,DraftApplicationB,ApplicationA"
    )]
    public async Task ApplicationTypes_ListTheApplicationsOfAnyOfThoseTypes_NewestFirst(string query, string expected)
    {
        (await Ids($"{Base}/applications?{query}")).Should().Equal(_fixture.World.IdsOf(expected));
    }

    // RA-755's exact links back match an application of any type.
    [Fact]
    public async Task TheLinkFilters_MatchApplicationsOfEveryType()
    {
        (await Ids($"{Base}/applications?registrationId={_fixture.World.RegistrationA}"))
            .Should().Equal(_fixture.World.IdsOf("AnnualChargeApplication,OrsChangeApplication,ApplicationA"));
        (await Ids($"{Base}/applications?registrationId={_fixture.World.RegistrationB}"))
            .Should().Equal(_fixture.World.IdsOf("TonnageChangeApplication"));
        (await Ids($"{Base}/applications?reExOrganisationId=reex-org-b"))
            .Should().Equal(_fixture.World.IdsOf("TonnageChangeApplication,DraftApplicationB"));
        (await Ids($"{Base}/applications?reExOrganisationId=reex-org-d"))
            .Should().Equal(_fixture.World.IdsOf("NewRegistrationApplication"));
        (await Ids($"{Base}/applications?caseManagementWorkItemId={World.TonnageChangeWorkItem}"))
            .Should().Equal(_fixture.World.IdsOf("TonnageChangeApplication"));
        (await Ids($"{Base}/applications?registrationId={_fixture.World.RegistrationA}&applicationType=OrsChange"))
            .Should().Equal(_fixture.World.IdsOf("OrsChangeApplication"));
    }

    // RA-824 AC03: material and nation are the linked registration's, so
    // each filter takes NotKnown, which finds the applications it cannot otherwise match instead of dropping them: those
    // with no registration yet (in the world: a draft accreditation application, whose registration is not migrated)
    // and, for nation, one whose registration holds none, seeded here.
    private async Task<string> SeedApplicationWhoseRegistrationHoldsNoNationAsync()
    {
        var application = ObjectId.GenerateNewId();
        var registration = ObjectId.GenerateNewId();
        await Mongo
            .GetCollection<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
            .InsertOneAsync(
                World.Registration(registration, _fixture.World.OrganisationA, "R25ER5001120020PA", RegistrationStatus.Created, MaterialType.Paper, null, T0.AddHours(13), current: true, version: 1),
                cancellationToken: Ct
            );
        await Mongo
            .GetCollection<ApplicationEntity>(DomainModelCollections.ApplicationVersions)
            .InsertOneAsync(
                World.Typed(application, registration, "reex-org-a", "AP27AC500112NNPA", ApplicationStatus.Submitted, T0.AddHours(13), new AnnualChargeDetails { ChargeYear = 2027 }),
                cancellationToken: Ct
            );
        return application.ToString();
    }

    [Theory]
    // Alone: the applications with no registration, and for nation also the one whose registration holds none.
    [InlineData("material=NotKnown", "DraftApplicationB")]
    [InlineData("nation=NotKnown", "NoNation,DraftApplicationB")]
    [InlineData("material=NotKnown&material=NotKnown", "DraftApplicationB")]
    // With real values: either (RA-753 AC07).
    [InlineData("material=Plastic&material=NotKnown", "AnnualChargeApplication,OrsChangeApplication,DraftApplicationB,ApplicationA")]
    [InlineData("nation=Scotland&nation=NotKnown", "NoNation,TonnageChangeApplication,DraftApplicationB")]
    // Both filters: both must hold, as for any two filters.
    [InlineData("material=NotKnown&nation=NotKnown", "DraftApplicationB")]
    [InlineData("material=Paper&nation=NotKnown", "NoNation")]
    // Real values alone still match only through a registration that holds one.
    [InlineData("material=Paper", "NoNation")]
    [InlineData("nation=England", "AnnualChargeApplication,OrsChangeApplication,ApplicationA")]
    // A new registration's registration holds its material and nation from the start, so real values find it.
    [InlineData("material=Wood&nation=NorthernIreland", "NewRegistrationApplication")]
    public async Task NotKnown_FindsTheApplicationsMaterialOrNationCannotOtherwiseMatch(string query, string expected)
    {
        var noNation = await SeedApplicationWhoseRegistrationHoldsNoNationAsync();
        var ids = expected
            .Split(',')
            .Select(name => name == "NoNation" ? noNation : _fixture.World.IdsOf(name).Single())
            .ToList();

        (await Ids($"{Base}/applications?{query}")).Should().Equal(ids);
    }

    // Every material or nation leaves them out: only NotKnown finds them, and a search without either still does.
    [Fact]
    public async Task EveryRealMaterialOrNation_LeavesOutTheApplicationsWithNone_AndNoFilterFindsThem()
    {
        var noNation = await SeedApplicationWhoseRegistrationHoldsNoNationAsync();
        var everyMaterial = string.Join("&", Enum.GetNames<MaterialType>().Select(m => $"material={m}"));
        var everyNation = string.Join("&", Enum.GetNames<Nation>().Select(n => $"nation={n}"));
        var unlinked = _fixture.World.IdsOf("DraftApplicationB");

        (await Ids($"{Base}/applications?{everyMaterial}")).Should().NotBeEmpty().And.NotContain(unlinked);
        (await Ids($"{Base}/applications?{everyNation}")).Should().NotBeEmpty().And.NotContain(unlinked).And.NotContain(noNation);
        (await Ids($"{Base}/applications")).Should().Contain(unlinked).And.Contain(noNation);
    }

    // An application naming a registration with no current version is broken stored data. NotKnown takes it rather
    // than leave it out, so the search fails loudly, as any search that reaches it does.
    [Theory]
    [InlineData("material=NotKnown")]
    [InlineData("nation=NotKnown")]
    public async Task NotKnown_TakesAnApplicationNamingNoCurrentRegistration_SoItsBrokenLinkFailsLoudly(string query)
    {
        await Mongo
            .GetCollection<ApplicationEntity>(DomainModelCollections.ApplicationVersions)
            .InsertOneAsync(
                World.Application(ObjectId.GenerateNewId(), ObjectId.GenerateNewId(), "reex-org-a", "AP27EA500112UMPL", ApplicationStatus.Submitted, 2027, null, T0.AddHours(14), current: true, version: 1),
                cancellationToken: Ct
            );

        await AssertProblem(await Get($"{Base}/applications?{query}"), HttpStatusCode.InternalServerError, "invalid_stored_record");
    }

    // A details type the row does not know fails loudly rather than show a row that guesses.
    [Fact]
    public void AnApplicationWithDetailsOfAnUnknownType_CannotBeShownAsARow()
    {
        var application = new ApplicationEntity { ReExOrganisationId = "reex-org-a", Details = new UnknownDetails() };

        var act = () => ApplicationRecordType.AccreditationNumberAndYear(application);

        act.Should().Throw<InvalidOperationException>().WithMessage("*UnknownDetails*");
    }

    private sealed class UnknownDetails : ApplicationDetails
    {
        public override ApplicationType ApplicationType => ApplicationType.Accreditation;

        public override string? ExclusivityKey(ApplicationEntity application) => null;

        public override bool ReleasesExclusivityKeyOnApproval() => false;
    }

    [Theory]
    [InlineData("applicationType=Accreditation&year=2027", "ApplicationA")]
    [InlineData("applicationType=Accreditation&year=2026&year=2027", "DraftApplicationB,ApplicationA")]
    [InlineData("applicationType=Accreditation&applicationType=Accreditation&year=2026", "DraftApplicationB")]
    public async Task Year_FiltersAccreditationApplications_WhenAccreditationIsTheOnlyType(string query, string expected)
    {
        (await Ids($"{Base}/applications?{query}")).Should().Equal(_fixture.World.IdsOf(expected));
    }

    // RA-824 AC03: the accreditation year is an accreditation application's own. With any other type, or with none
    // (every type), it would silently drop those records, so the search is refused instead.
    [Theory]
    [InlineData("year=2027")]
    [InlineData("year=2027&applicationType=OrsChange")]
    [InlineData("year=2027&applicationType=AnnualCharge")]
    [InlineData("year=2027&applicationType=Accreditation&applicationType=TonnageChange")]
    [InlineData("applicationType=NewRegistration&year=2026&q=500112")]
    public async Task Year_WithAnyTypeButAccreditation_OrWithNone_Is400_AndLoggedAtWarning(string query)
    {
        var logs = new CapturingLoggerFactory();
        using var factory = Factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<ILoggerFactory>(logs))
        );
        using var client = factory.CreateClient();

        var response = await client.SendAsync(
            ServiceClientSigner.Request(HttpMethod.Get, $"{Base}/applications?{query}", AdminClientId, AdminSecret),
            Ct
        );

        var detail = await ProblemDetail(response, "year_needs_accreditation_only");
        detail.Should().Be(
            "year is the accreditation year, which only accreditation applications have. Send it with applicationType=Accreditation and no other applicationType, or leave year out."
        );
        var warning = logs.Entries.Should()
            .ContainSingle(e => e.LogLevel == LogLevel.Warning && e.Message.StartsWith("Admin Operator journey search ("))
            .Subject;
        warning.Properties["Code"].Should().Be("year_needs_accreditation_only");
        warning.Properties["RecordTypePath"].Should().Be("applications");
        logs.Entries.Should().NotContain(e => e.LogLevel >= LogLevel.Error);
    }

    [Theory]
    [InlineData("applicationType=accreditation")]
    [InlineData("applicationType=Reapply")]
    [InlineData("applicationType=0")]
    [InlineData("applicationType=")]
    [InlineData("applicationType=ORS%20change")]
    [InlineData("applicationType=Accreditation&applicationType=Legacy")]
    public async Task AnUnknownApplicationType_Is400_WithTheTypesItTakes(string query)
    {
        var detail = await ProblemDetail(await Get($"{Base}/applications?{query}"), "invalid_application_type");

        detail.Should().Be("applicationType must each be one of Accreditation, OrsChange, TonnageChange, NewRegistration, AnnualCharge.");
    }

    // A 400 problem with this code, and its detail.
    private static async Task<string?> ProblemDetail(HttpResponseMessage response, string code)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        body.GetProperty("code").GetString().Should().Be(code);
        return body.GetProperty("detail").GetString();
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task Rows_AreMostRecentlyChangedFirst(string type)
    {
        var items = (await Page($"{Base}/{type}")).GetProperty("items").EnumerateArray().ToList();

        var changed = items.Select(i => i.GetProperty("updatedAt").GetDateTime()).ToList();
        changed.Should().BeInDescendingOrder();
        changed.Distinct().Should().HaveCount(items.Count, "the seeded records were each changed at a different time");
    }

    [Fact]
    public async Task Paging_GivesThePageAskedFor_AndTheTotal_AndAnEmptyPagePastTheEnd()
    {
        var all = await Ids($"{Base}/organisations");

        var second = await Page($"{Base}/organisations?limit=1&pageNumber=2");
        second.GetProperty("totalItems").GetInt32().Should().Be(4);
        second.GetProperty("limit").GetInt32().Should().Be(1);
        second.GetProperty("items")[0].GetProperty("id").GetString().Should().Be(all[1]);

        var past = await Page($"{Base}/organisations?limit=100&pageNumber=2");
        past.GetProperty("totalItems").GetInt32().Should().Be(4);
        past.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    // ---- AC09: what each row carries ----

    [Fact]
    public async Task AnAccreditationRow_HasItsNumberStatusYearBandRegistrationAndOrganisation()
    {
        var item = (await Page($"{Base}/accreditations?q={_fixture.World.AccreditationA}&searchFields=id"))
            .GetProperty("items")[0];

        item.GetProperty("id").GetString().Should().Be(_fixture.World.AccreditationA.ToString());
        item.GetProperty("accreditationNumber").GetString().Should().Be("A27ER5001120018PL");
        item.GetProperty("status").GetString().Should().Be("Approved");
        item.GetProperty("year").GetInt32().Should().Be(2027);
        item.GetProperty("tonnageBand").GetString().Should().Be("up_to_5000");
        item.GetProperty("tonnageBandUpdatedAt").GetDateTime().Should().Be(BandUpgradedOn);
        item.GetProperty("registrationId").GetString().Should().Be(_fixture.World.RegistrationA.ToString());
        item.GetProperty("registrationNumber").GetString().Should().Be("R25ER5001120018PL");
        item.GetProperty("material").GetString().Should().Be("Plastic");
        AssertOrganisation(item, _fixture.World.OrganisationA, "Harbourside Plastics Ltd", 500112);
        item.GetProperty("updatedAt").GetDateTime().Should().Be(T0.AddHours(3));
    }

    // RA-497 T6 (RA-838 AC04): an accreditation whose band no in-year upgrade has changed was last given it when it
    // was approved.
    [Fact]
    public async Task AnAccreditationRow_WithNoBandUpgrade_HasItsApprovalAsTheBandsLastUpdate()
    {
        var item = (await Page($"{Base}/accreditations?q={_fixture.World.AccreditationB}&searchFields=id"))
            .GetProperty("items")[0];

        item.GetProperty("tonnageBand").GetString().Should().Be("over_10000");
        item.GetProperty("tonnageBandUpdatedAt").GetDateTime().Should().Be(AccreditationBApprovedAt);
    }

    [Fact]
    public async Task AnApplicationRow_HasItsReferenceStatusYearRegistrationAndOrganisation()
    {
        var items = (await Page($"{Base}/applications")).GetProperty("items");
        var submitted = items.EnumerateArray().Single(i => i.GetProperty("id").GetString() == _fixture.World.ApplicationA.ToString());

        submitted.GetProperty("applicationType").GetString().Should().Be("Accreditation");
        submitted.GetProperty("applicationReference").GetString().Should().Be("AP27EA500112ABPL");
        submitted.GetProperty("accreditationNumber").GetString().Should().Be("A27ER5001120018PL");
        submitted.GetProperty("status").GetString().Should().Be("Submitted");
        submitted.GetProperty("year").GetInt32().Should().Be(2027);
        submitted.GetProperty("registrationNumber").GetString().Should().Be("R25ER5001120018PL");
        submitted.GetProperty("material").GetString().Should().Be("Plastic");
        submitted.GetProperty("nation").GetString().Should().Be("England");
        AssertOrganisation(submitted, _fixture.World.OrganisationA, "Harbourside Plastics Ltd", 500112);

        // A draft has no reference and no registration yet: those are null, its organisation still shows.
        var draft = items.EnumerateArray().Single(i => i.GetProperty("id").GetString() == _fixture.World.DraftApplicationB.ToString());
        draft.GetProperty("applicationReference").ValueKind.Should().Be(JsonValueKind.Null);
        draft.GetProperty("registrationId").ValueKind.Should().Be(JsonValueKind.Null);
        draft.GetProperty("material").ValueKind.Should().Be(JsonValueKind.Null);
        draft.GetProperty("nation").ValueKind.Should().Be(JsonValueKind.Null);
        AssertOrganisation(draft, _fixture.World.OrganisationB, "Delta Green Recycling", 500390);
    }

    // RA-824 AC05: every type's row has its type, reference, status, organisation and last changed date. The reserved
    // accreditation number and the accreditation year are an accreditation application's own: null for the others.
    [Theory]
    [InlineData("OrsChangeApplication", "OrsChange", "AP27OC500112ABPL", "Submitted", "RegistrationA", 9)]
    [InlineData("TonnageChangeApplication", "TonnageChange", "AP27TC500390ABGL", "Queried", "RegistrationB", 10)]
    [InlineData("NewRegistrationApplication", "NewRegistration", null, "Saved", "RegistrationC", 11)]
    [InlineData("AnnualChargeApplication", "AnnualCharge", "AP27AC500112ABPL", "Approved", "RegistrationA", 12)]
    public async Task AnApplicationRowOfAnotherType_HasItsTypeReferenceStatusOrganisationAndLastChange_AndNoAccreditationNumberOrYear(
        string application,
        string type,
        string? reference,
        string status,
        string? registration,
        int changedHoursAfterT0
    )
    {
        var item = (await Page($"{Base}/applications")).GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == _fixture.World.IdsOf(application)[0]);

        item.GetProperty("applicationType").GetString().Should().Be(type);
        if (reference is null)
            item.GetProperty("applicationReference").ValueKind.Should().Be(JsonValueKind.Null);
        else
            item.GetProperty("applicationReference").GetString().Should().Be(reference);
        item.GetProperty("status").GetString().Should().Be(status);
        item.GetProperty("accreditationNumber").ValueKind.Should().Be(JsonValueKind.Null);
        item.GetProperty("year").ValueKind.Should().Be(JsonValueKind.Null);
        item.GetProperty("updatedAt").GetDateTime().Should().Be(T0.AddHours(changedHoursAfterT0));
        if (registration is null)
            item.GetProperty("registrationId").ValueKind.Should().Be(JsonValueKind.Null);
        else
            item.GetProperty("registrationId").GetString().Should().Be(_fixture.World.IdsOf(registration)[0]);
        switch (type)
        {
            case "TonnageChange":
                AssertOrganisation(item, _fixture.World.OrganisationB, "Delta Green Recycling", 500390);
                break;
            case "NewRegistration":
                AssertOrganisation(item, _fixture.World.OrganisationD, "Northgate Timber Ltd", 500777);
                break;
            default:
                AssertOrganisation(item, _fixture.World.OrganisationA, "Harbourside Plastics Ltd", 500112);
                break;
        }
    }

    [Fact]
    public async Task ARegistrationRow_HasItsNumberStatusMaterialNationTypeAndOrganisation()
    {
        var item = (await Page($"{Base}/registrations?q=R25ER")).GetProperty("items")[0];

        item.GetProperty("id").GetString().Should().Be(_fixture.World.RegistrationA.ToString());
        item.GetProperty("registrationNumber").GetString().Should().Be("R25ER5001120018PL");
        item.GetProperty("status").GetString().Should().Be("Approved");
        item.GetProperty("material").GetString().Should().Be("Plastic");
        item.GetProperty("nation").GetString().Should().Be("England");
        item.GetProperty("wasteProcessingType").GetString().Should().Be("Reprocessor");
        AssertOrganisation(item, _fixture.World.OrganisationA, "Harbourside Plastics Ltd", 500112);
    }

    [Fact]
    public async Task AnOrganisationRow_HasItsNameNumberAndRegistrationCount_AndNullsWhereNoneIsHeld()
    {
        var items = (await Page($"{Base}/organisations")).GetProperty("items").EnumerateArray().ToList();

        var harbourside = items.Single(i => i.GetProperty("id").GetString() == _fixture.World.OrganisationA.ToString());
        AssertOrganisation(harbourside, _fixture.World.OrganisationA, "Harbourside Plastics Ltd", 500112);
        harbourside.GetProperty("registrationCount").GetInt32().Should().Be(1);
        harbourside.TryGetProperty("status", out _).Should().BeFalse("an organisation has no status");

        var empty = items.Single(i => i.GetProperty("id").GetString() == _fixture.World.OrganisationC.ToString());
        empty.GetProperty("organisation").GetProperty("number").ValueKind.Should().Be(JsonValueKind.Null);
        empty.GetProperty("registrationCount").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task AnOverseasSiteRow_HasItsOrsIdNameCountryStatusRegistrationAndOrganisation()
    {
        var item = (await Page($"{Base}/overseas-sites?q=ORS-0001")).GetProperty("items")[0];

        item.GetProperty("orsId").GetString().Should().Be("ORS-0001");
        item.GetProperty("siteName").GetString().Should().Be("Rotterdam Polymer Works");
        item.GetProperty("country").GetString().Should().Be("Netherlands");
        item.GetProperty("status").GetString().Should().Be("Active");
        item.GetProperty("registrationNumber").GetString().Should().Be("R25ER5001120018PL");
        AssertOrganisation(item, _fixture.World.OrganisationA, "Harbourside Plastics Ltd", 500112);
    }

    // AC14: rows hold no contact details, addresses, users or submitter, though the stored records do.
    [Theory]
    [MemberData(nameof(Paths))]
    public async Task Rows_HoldNoPersonalDataBeyondTheOrganisationName(string type)
    {
        var raw = await (await Get($"{Base}/{type}")).Content.ReadAsStringAsync(Ct);

        raw.Should().NotContain(World.ContactEmail).And.NotContain(World.ContactName).And.NotContain("Quay Street");
    }

    private static void AssertOrganisation(JsonElement item, ObjectId id, string name, int number)
    {
        var organisation = item.GetProperty("organisation");
        organisation.GetProperty("id").GetString().Should().Be(id.ToString());
        organisation.GetProperty("name").GetString().Should().Be(name);
        organisation.GetProperty("number").GetInt32().Should().Be(number);
    }

    // ---- AC03 to AC06: what q finds ----

    [Theory]
    [InlineData("accreditations", "A27ER5001120018PL")]
    [InlineData("accreditations", "R25ER5001120018PL")]
    [InlineData("accreditations", "500112")]
    [InlineData("applications?applicationType=Accreditation&", "AP27EA500112ABPL")]
    [InlineData("applications?applicationType=Accreditation&", "A27ER5001120018PL")]
    [InlineData("applications?applicationType=Accreditation&", "R25ER5001120018PL")]
    [InlineData("applications?applicationType=Accreditation&", "500112")]
    [InlineData("registrations", "R25ER5001120018PL")]
    [InlineData("registrations", "500112")]
    [InlineData("organisations", "500112")]
    [InlineData("overseas-sites", "ORS-0001")]
    [InlineData("overseas-sites", "R25ER5001120018PL")]
    [InlineData("overseas-sites", "500112")]
    public async Task AKnownReferenceOrNumber_FindsOnlyItsRecords(string type, string q)
    {
        var body = await Page($"{Base}/{type}{(type.EndsWith('&') ? "" : "?")}q={q}");

        body.GetProperty("totalItems").GetInt32().Should().Be(1);
        body.GetProperty("items")[0].GetProperty("organisation").GetProperty("number").GetInt32().Should().Be(500112);
    }

    // RA-824 AC04: an AP reference, registration number or organisation number finds the matching applications of
    // every type selected (no type is every type), newest first.
    [Theory]
    [InlineData("q=AP27EA500112ABPL", "ApplicationA")]
    [InlineData("q=AP27AC500112ABPL", "AnnualChargeApplication")]
    [InlineData("q=AP27TC500390ABGL", "TonnageChangeApplication")]
    [InlineData("q=A27ER5001120018PL", "ApplicationA")]
    [InlineData("q=R25ER5001120018PL", "AnnualChargeApplication,OrsChangeApplication,ApplicationA")]
    [InlineData("q=R25SR5003900021GL", "TonnageChangeApplication")]
    [InlineData("q=500112", "AnnualChargeApplication,OrsChangeApplication,ApplicationA")]
    [InlineData("q=500390", "TonnageChangeApplication,DraftApplicationB")]
    [InlineData("q=500112&applicationType=OrsChange&applicationType=AnnualCharge", "AnnualChargeApplication,OrsChangeApplication")]
    [InlineData("q=500112&applicationType=Accreditation", "ApplicationA")]
    [InlineData("q=500390&applicationType=OrsChange", "")]
    [InlineData("q=R25ER5001120018PL&searchFields=registrationNumber&applicationType=AnnualCharge", "AnnualChargeApplication")]
    [InlineData("q=AP27OC500112ABPL&searchFields=applicationReference", "OrsChangeApplication")]
    [InlineData("q=500112&searchFields=organisationNumber&applicationType=OrsChange", "OrsChangeApplication")]
    public async Task AReferenceOrNumber_FindsTheMatchingApplicationsOfEverySelectedType(string query, string expected)
    {
        (await Ids($"{Base}/applications?{query}")).Should().Equal(_fixture.World.IdsOf(expected));
    }

    [Fact]
    public async Task AKnownId_FindsThatRecord_InAnyCase()
    {
        (await Ids($"{Base}/accreditations?q={_fixture.World.AccreditationA}")).Should().Equal(_fixture.World.AccreditationA.ToString());
        (await Ids($"{Base}/applications?q={_fixture.World.ApplicationA.ToString().ToUpperInvariant()}"))
            .Should().Equal(_fixture.World.ApplicationA.ToString());
        (await Ids($"{Base}/registrations?q={_fixture.World.RegistrationB}")).Should().Equal(_fixture.World.RegistrationB.ToString());
        (await Ids($"{Base}/organisations?q={_fixture.World.OrganisationC}")).Should().Equal(_fixture.World.OrganisationC.ToString());
        (await Ids($"{Base}/overseas-sites?q={_fixture.World.SiteB}")).Should().Equal(_fixture.World.SiteB.ToString());
    }

    [Theory]
    [InlineData("accreditations", "27ER50011")]
    [InlineData("accreditations", "0011")]
    [InlineData("registrations", "25ER500")]
    [InlineData("applications", "27ea5001")]
    [InlineData("organisations", "0011")]
    [InlineData("overseas-sites", "ER5001120")]
    public async Task PartOfANumber_FindsEveryRecordWhoseNumberContainsIt(string type, string q)
    {
        var body = await Page($"{Base}/{type}?q={q}");

        body.GetProperty("totalItems").GetInt32().Should().Be(1);
        body.GetProperty("items")[0].GetProperty("organisation").GetProperty("number").GetInt32().Should().Be(500112);
    }

    [Theory]
    [InlineData("accreditations", 1)]
    [InlineData("applications", 2)]
    [InlineData("registrations", 1)]
    [InlineData("organisations", 1)]
    [InlineData("overseas-sites", 1)]
    public async Task PartOfAnOrganisationName_InAnyCase_FindsThatOrganisationsRecords(string type, int expected)
    {
        foreach (var q in new[] { "green", "GREEN", "Delta%20Gr", "dElTa" })
        {
            var items = (await Page($"{Base}/{type}?q={q}")).GetProperty("items").EnumerateArray().ToList();

            items.Should().HaveCount(expected, q);
            items.Should().OnlyContain(i => i.GetProperty("organisation").GetProperty("name").GetString() == "Delta Green Recycling");
        }
    }

    [Fact]
    public async Task UpperOrLowerCase_MakesNoDifferenceToANumberMatch()
    {
        (await Ids($"{Base}/accreditations?q=a27er")).Should().Equal(_fixture.World.AccreditationA.ToString());
        (await Ids($"{Base}/overseas-sites?q=ors-0002")).Should().Equal(_fixture.World.SiteB.ToString());
    }

    [Fact]
    public async Task SearchFields_LimitWhatQSearches()
    {
        (await Ids($"{Base}/accreditations?q=500112&searchFields=organisationName")).Should().BeEmpty();
        (await Ids($"{Base}/accreditations?q=500112&searchFields=organisationNumber")).Should().ContainSingle();
        (await Ids($"{Base}/accreditations?q=500112&searchFields=organisationName&searchFields=organisationNumber"))
            .Should().ContainSingle();
        // An id is only matched exactly, and only when id is searched.
        (await Ids($"{Base}/registrations?q={_fixture.World.RegistrationA}&searchFields=registrationNumber")).Should().BeEmpty();
        (await Ids($"{Base}/registrations?q={_fixture.World.RegistrationA.ToString()[..10]}&searchFields=id")).Should().BeEmpty();
    }

    [Theory]
    [InlineData(".*")]
    [InlineData("R25ER5001120018PL.")]
    [InlineData("(")]
    [InlineData("[a-z]")]
    [InlineData("\\d")]
    [InlineData("$")]
    public async Task QIsMatchedAsText_NeverAsAPattern(string q)
    {
        var body = await Page($"{Base}/registrations?q={Uri.EscapeDataString(q)}");

        body.GetProperty("totalItems").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task ANameHoldingPatternCharacters_IsFoundByThem()
    {
        (await Ids($"{Base}/organisations?q={Uri.EscapeDataString("(UK) Ltd.")}")).Should().Equal(_fixture.World.OrganisationC.ToString());
    }

    [Theory]
    [InlineData("?q=")]
    [InlineData("?q=%20%20")]
    public async Task AnEmptyQ_IsTheSameAsNone(string query)
    {
        (await Page($"{Base}/organisations{query}")).GetProperty("totalItems").GetInt32().Should().Be(4);
    }

    // ---- AC07, AC08: filters ----

    [Theory]
    [InlineData("accreditations?status=Approved", 1)]
    [InlineData("accreditations?status=Approved&status=Suspended", 2)]
    [InlineData("accreditations?year=2026", 1)]
    [InlineData("accreditations?year=2026&year=2027", 2)]
    [InlineData("accreditations?tonnageBand=over_10000", 1)]
    [InlineData("accreditations?tonnageBand=up_to_500", 0)]
    [InlineData("applications?status=Submitted&status=Saved", 4)]
    [InlineData("applications?status=Submitted&status=Saved&applicationType=Accreditation", 2)]
    [InlineData("applications?status=Approved", 1)]
    [InlineData("applications?applicationType=Accreditation&year=2027", 1)]
    [InlineData("applications?material=Plastic", 3)]
    [InlineData("applications?material=Glass", 1)]
    [InlineData("applications?material=Glass&applicationType=Accreditation", 0)]
    [InlineData("applications?nation=England&nation=Scotland", 4)]
    [InlineData("applications?nation=Scotland&applicationType=TonnageChange", 1)]
    [InlineData("registrations?status=Created", 2)]
    [InlineData("registrations?material=Glass&material=Plastic", 2)]
    [InlineData("registrations?nation=Scotland", 1)]
    [InlineData("registrations?nation=Wales", 0)]
    [InlineData("organisations?nation=Scotland", 1)]
    [InlineData("organisations?nation=England&nation=Scotland", 2)]
    [InlineData("organisations?hasRegistration=true", 3)]
    [InlineData("organisations?hasRegistration=false", 1)]
    [InlineData("organisations?hasRegistration=true&hasRegistration=false", 4)]
    [InlineData("overseas-sites?status=Proposed", 1)]
    [InlineData("overseas-sites?country=Germany&country=Netherlands", 2)]
    [InlineData("overseas-sites?country=germany", 0)]
    public async Task AFilter_MatchesAnyOfItsValues(string pathAndQuery, int expected)
    {
        (await Page($"{Base}/{pathAndQuery}")).GetProperty("totalItems").GetInt32().Should().Be(expected);
    }

    [Theory]
    [InlineData("accreditations?q=500112&status=Suspended", 0)]
    [InlineData("accreditations?q=500&status=Suspended&year=2026", 1)]
    [InlineData("accreditations?q=500&status=Suspended&year=2027", 0)]
    [InlineData("registrations?q=harbourside&nation=England", 1)]
    [InlineData("registrations?q=harbourside&nation=Scotland", 0)]
    [InlineData("organisations?q=delta&hasRegistration=false", 0)]
    [InlineData("overseas-sites?q=500390&country=Germany&status=Proposed", 1)]
    public async Task SearchAndFilters_MustAllMatch(string pathAndQuery, int expected)
    {
        (await Page($"{Base}/{pathAndQuery}")).GetProperty("totalItems").GetInt32().Should().Be(expected);
    }

    // ---- what a direct call could send ----

    [Theory]
    [InlineData("accreditations?limit=101", "invalid_limit")]
    [InlineData("accreditations?limit=0", "invalid_limit")]
    [InlineData("registrations?limit=ten", "invalid_limit")]
    [InlineData("organisations?pageNumber=0", "invalid_page_number")]
    [InlineData("organisations?pageNumber=-1", "invalid_page_number")]
    [InlineData("accreditations?status=approved", "invalid_status")]
    [InlineData("accreditations?status=0", "invalid_status")]
    [InlineData("accreditations?status=", "invalid_status")]
    [InlineData("accreditations?status=Submitted", "invalid_status")]
    [InlineData("applications?status=Suspended", "invalid_status")]
    [InlineData("registrations?status=Active", "invalid_status")]
    [InlineData("overseas-sites?status=Approved", "invalid_status")]
    [InlineData("accreditations?year=1999", "invalid_year")]
    [InlineData("accreditations?year=2027.5", "invalid_year")]
    [InlineData("applications?year=", "invalid_year")]
    [InlineData("accreditations?tonnageBand=UpTo500", "invalid_tonnage_band")]
    [InlineData("registrations?material=plastic", "invalid_material")]
    [InlineData("applications?nation=Ireland", "invalid_nation")]
    [InlineData("applications?material=notknown", "invalid_material")]
    [InlineData("registrations?material=NotKnown", "invalid_material")]
    [InlineData("registrations?nation=NotKnown", "invalid_nation")]
    [InlineData("organisations?nation=NotKnown", "invalid_nation")]
    [InlineData("applications?applicationType=Reapply", "invalid_application_type")]
    [InlineData("applications?year=2027", "year_needs_accreditation_only")]
    [InlineData("accreditations?applicationType=Accreditation", "unknown_parameter")]
    [InlineData("organisations?hasRegistration=yes", "invalid_has_registration")]
    [InlineData("organisations?hasRegistration=", "invalid_has_registration")]
    [InlineData("overseas-sites?country=", "invalid_country")]
    [InlineData("overseas-sites?country=Ger%0Amany", "invalid_country")]
    [InlineData("overseas-sites?country=%20%20", "invalid_country")]
    [InlineData("accreditations?searchFields=siteName", "invalid_search_fields")]
    [InlineData("organisations?searchFields=registrationNumber", "invalid_search_fields")]
    [InlineData("registrations?q=a&q=b", "invalid_q")]
    [InlineData("registrations?q=a%0Ab", "invalid_q")]
    [InlineData("accreditations?nation=England", "unknown_parameter")]
    [InlineData("organisations?status=Approved", "unknown_parameter")]
    [InlineData("registrations?Status=Approved", "unknown_parameter")]
    [InlineData("registrations?page=2", "unknown_parameter")]
    public async Task ABadParameter_Is400_WithItsCode(string pathAndQuery, string code)
    {
        var response = await Get($"{Base}/{pathAndQuery}");

        await AssertProblem(response, HttpStatusCode.BadRequest, code);
    }

    [Fact]
    public async Task SearchFieldsWithoutQ_AreStillChecked_ButAKnownOneLimitsNothing()
    {
        var all = await Ids($"{Base}/registrations");

        (await Ids($"{Base}/registrations?searchFields=registrationNumber")).Should().Equal(all).And.HaveCount(3);
        await AssertProblem(
            await Get($"{Base}/registrations?searchFields=siteName"),
            HttpStatusCode.BadRequest,
            "invalid_search_fields"
        );
    }

    // The last page number accepted is int.MaxValue; it is far past what Mongo can skip, so it is an empty page.
    [Theory]
    [InlineData("2147483647", HttpStatusCode.OK)]
    [InlineData("2147483648", HttpStatusCode.BadRequest)]
    public async Task ThePageNumberLimit_IsTheLargestWholeNumber_AndThatPageIsEmpty(
        string pageNumber,
        HttpStatusCode expected
    )
    {
        var path = $"{Base}/registrations?pageNumber={pageNumber}";
        if (expected == HttpStatusCode.BadRequest)
        {
            await AssertProblem(await Get(path), expected, "invalid_page_number");
            return;
        }

        var body = await Page(path);
        body.GetProperty("pageNumber").GetInt32().Should().Be(int.MaxValue);
        body.GetProperty("totalItems").GetInt32().Should().Be(3);
        body.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task AQOver100Characters_Is400()
    {
        var response = await Get($"{Base}/organisations?q={new string('a', 101)}");

        await AssertProblem(response, HttpStatusCode.BadRequest, "invalid_q");
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task AnotherKnownClient_Is403(string type)
    {
        var response = await Get($"{Base}/{type}", ReExClientId, ReExSecret);

        await AssertProblem(response, HttpStatusCode.Forbidden, "forbidden");
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task AnUnsignedRequest_Is401(string type)
    {
        var response = await Client.GetAsync($"{Base}/{type}", Ct);

        await AssertProblem(response, HttpStatusCode.Unauthorized, "missing_header");
    }

    // ---- broken stored links fail loudly ----

    [Fact]
    public async Task ARecordWhoseOrganisationIsMissing_Is500_AndLoggedAsAnError_NeverLeftOut()
    {
        await Mongo
            .GetCollection<OrganisationEntity>(DomainModelCollections.Organisations)
            .DeleteOneAsync(o => o.Id == _fixture.World.OrganisationB, Ct);
        var logs = new CapturingLoggerFactory();
        using var factory = Factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<ILoggerFactory>(logs))
        );
        using var client = factory.CreateClient();

        var response = await client.SendAsync(
            ServiceClientSigner.Request(HttpMethod.Get, $"{Base}/registrations", AdminClientId, AdminSecret),
            Ct
        );

        await AssertProblem(response, HttpStatusCode.InternalServerError, "invalid_stored_record");
        var error = logs.Entries.Should()
            .ContainSingle(e => e.LogLevel == LogLevel.Error && e.Message.StartsWith("Admin Operator journey search"))
            .Subject;
        error.Properties["RecordId"].Should().Be(_fixture.World.RegistrationB.ToString());
        error.Properties["LinkedId"].Should().Be(_fixture.World.OrganisationB.ToString());
    }

    [Theory]
    [InlineData("accreditations")]
    [InlineData("overseas-sites")]
    public async Task ARecordWhoseRegistrationIsMissing_Is500(string type)
    {
        await Mongo
            .GetCollection<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
            .DeleteManyAsync(r => r.EntityId == _fixture.World.RegistrationA, Ct);

        await AssertProblem(await Get($"{Base}/{type}"), HttpStatusCode.InternalServerError, "invalid_stored_record");
    }

    [Fact]
    public async Task AnApplicationWhoseOrganisationIsMissing_Is500()
    {
        await Mongo
            .GetCollection<OrganisationEntity>(DomainModelCollections.Organisations)
            .DeleteOneAsync(o => o.Id == _fixture.World.OrganisationB, Ct);

        await AssertProblem(
            await Get($"{Base}/applications"),
            HttpStatusCode.InternalServerError,
            "invalid_stored_record"
        );
    }

    // ---- query time limit ----

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task ASearchTheDatabaseStopped_Is503_AsAProblem(string type)
    {
        using var factory = Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddSingleton(sp => new OperatorJourneyStore(
                    TimingOutMongo(),
                    sp.GetRequiredService<IOptions<ServiceClientsConfig>>()
                ))
            )
        );
        using var client = factory.CreateClient();

        var response = await client.SendAsync(
            ServiceClientSigner.Request(HttpMethod.Get, $"{Base}/{type}", AdminClientId, AdminSecret),
            Ct
        );

        await AssertProblem(response, HttpStatusCode.ServiceUnavailable, "query_timeout");
    }

    // Mongo stopping a query after its MaxTime, on whichever collection is asked for first.
    private static IMongoDbClientFactory TimingOutMongo()
    {
        // Each collection is built before it is returned: NSubstitute can't configure one substitute inside another's Returns.
        var accreditations = TimingOut<AccreditationEntity>();
        var applications = TimingOut<ApplicationEntity>();
        var registrations = TimingOut<RegistrationEntity>();
        var organisations = TimingOut<OrganisationEntity>();
        var sites = TimingOut<OverseasSiteEntity>();
        var mongo = Substitute.For<IMongoDbClientFactory>();
        mongo.GetCollection<AccreditationEntity>(Arg.Any<string>()).Returns(accreditations);
        mongo.GetCollection<ApplicationEntity>(Arg.Any<string>()).Returns(applications);
        mongo.GetCollection<RegistrationEntity>(Arg.Any<string>()).Returns(registrations);
        mongo.GetCollection<OrganisationEntity>(Arg.Any<string>()).Returns(organisations);
        mongo.GetCollection<OverseasSiteEntity>(Arg.Any<string>()).Returns(sites);
        return mongo;
    }

    private static IMongoCollection<T> TimingOut<T>()
    {
        var collection = Substitute.For<IMongoCollection<T>>();
        collection
            .CountDocumentsAsync(Arg.Any<FilterDefinition<T>>(), Arg.Any<CountOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(TimeoutException());
        collection
            .DistinctAsync(
                Arg.Any<FieldDefinition<T, string?>>(),
                Arg.Any<FilterDefinition<T>>(),
                Arg.Any<DistinctOptions>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(TimeoutException());
        return collection;
    }

    private static MongoExecutionTimeoutException TimeoutException() =>
        (MongoExecutionTimeoutException)
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MongoExecutionTimeoutException));

    // ---- the country filter's values ----

    [Fact]
    public async Task OverseasSiteCountries_AreTheCurrentSitesDistinctCountries_AToZ()
    {
        var body = await Page($"{Base}/overseas-site-countries");

        body.GetProperty("items").EnumerateArray().Select(c => c.GetString()).Should().Equal("Germany", "Netherlands");
    }

    [Fact]
    public async Task OverseasSiteCountries_LeaveOutStoredCountriesTheFilterRefuses_AndLogEachAsAnError()
    {
        var tooLong = new string('a', 101);
        string[] refused = ["", "   ", tooLong, "Ger\nmany"];
        await Mongo
            .GetCollection<OverseasSiteEntity>(DomainModelCollections.OverseasSiteVersions)
            .InsertManyAsync(
                refused
                    .Append(new string('b', 100))
                    .Select(country => World.Site(
                        ObjectId.GenerateNewId(), _fixture.World.RegistrationA, "ORS-X", "Site X", country,
                        OverseasSiteStatus.Proposed, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), true, 1
                    )),
                cancellationToken: Ct
            );
        var logs = new CapturingLoggerFactory();
        using var factory = Factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<ILoggerFactory>(logs))
        );
        using var client = factory.CreateClient();

        var response = await client.SendAsync(
            ServiceClientSigner.Request(HttpMethod.Get, $"{Base}/overseas-site-countries", AdminClientId, AdminSecret),
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        body.GetProperty("items").EnumerateArray().Select(c => c.GetString())
            .Should().Equal("Germany", "Netherlands", new string('b', 100));
        var error = logs.Entries.Should()
            .ContainSingle(e => e.LogLevel == LogLevel.Error && e.Message.StartsWith("Admin Operator journey overseas site countries"))
            .Subject;
        error.Properties["Count"].Should().Be(refused.Length);
    }

    [Fact]
    public async Task OverseasSiteCountries_TakesNoParameters()
    {
        await AssertProblem(
            await Get($"{Base}/overseas-site-countries?status=Active"),
            HttpStatusCode.BadRequest,
            "unknown_parameter"
        );
    }

    [Fact]
    public async Task OverseasSiteCountries_IsForTheAdminClientOnly()
    {
        await AssertProblem(
            await Get($"{Base}/overseas-site-countries", ReExClientId, ReExSecret),
            HttpStatusCode.Forbidden,
            "forbidden"
        );
    }

    [Fact]
    public async Task OverseasSiteCountries_TheDatabaseStopped_Is503()
    {
        using var factory = Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddSingleton(sp => new OperatorJourneyStore(
                    TimingOutMongo(),
                    sp.GetRequiredService<IOptions<ServiceClientsConfig>>()
                ))
            )
        );
        using var client = factory.CreateClient();

        var response = await client.SendAsync(
            ServiceClientSigner.Request(HttpMethod.Get, $"{Base}/overseas-site-countries", AdminClientId, AdminSecret),
            Ct
        );

        await AssertProblem(response, HttpStatusCode.ServiceUnavailable, "query_timeout");
    }

    // The seeded domain model. Each record is changed at its own time, so the order is known.
    internal sealed class World
    {
        public const string ContactName = "Jo Bloggs";
        public const string ContactEmail = "jo.bloggs@example.com";

        public ObjectId OrganisationA { get; } = ObjectId.GenerateNewId();
        public ObjectId OrganisationB { get; } = ObjectId.GenerateNewId();
        public ObjectId OrganisationC { get; } = ObjectId.GenerateNewId();
        public ObjectId OrganisationD { get; } = ObjectId.GenerateNewId();
        public ObjectId RegistrationA { get; } = ObjectId.GenerateNewId();
        public ObjectId RegistrationB { get; } = ObjectId.GenerateNewId();
        public ObjectId RegistrationC { get; } = ObjectId.GenerateNewId();
        public ObjectId AccreditationA { get; } = ObjectId.GenerateNewId();
        public ObjectId AccreditationB { get; } = ObjectId.GenerateNewId();
        public ObjectId ApplicationA { get; } = ObjectId.GenerateNewId();
        public ObjectId DraftApplicationB { get; } = ObjectId.GenerateNewId();
        public ObjectId OrsChangeApplication { get; } = ObjectId.GenerateNewId();
        public ObjectId TonnageChangeApplication { get; } = ObjectId.GenerateNewId();
        public ObjectId NewRegistrationApplication { get; } = ObjectId.GenerateNewId();
        public ObjectId AnnualChargeApplication { get; } = ObjectId.GenerateNewId();
        public static readonly Guid TonnageChangeWorkItem = Guid.Parse("3f2504e0-4f89-41d3-9a0c-0305e82c3301");

        /// <summary>The ids of the comma-separated members named, in that order, as the rows give them.</summary>
        public IReadOnlyList<string> IdsOf(string names) =>
            names.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(name => ((ObjectId)typeof(World).GetProperty(name)!.GetValue(this)!).ToString())
                .ToList();
        public ObjectId SiteA { get; } = ObjectId.GenerateNewId();
        public ObjectId SiteB { get; } = ObjectId.GenerateNewId();

        private static ContactPerson Contact => new() { FullName = ContactName, Email = ContactEmail };

        public async Task SeedAsync(IMongoDbClientFactory mongo)
        {
            await mongo
                .GetCollection<OrganisationEntity>(DomainModelCollections.Organisations)
                .InsertManyAsync(
                [
                    new OrganisationEntity
                    {
                        Id = OrganisationA,
                        ReExOrganisationId = "reex-org-a",
                        OrganisationNumber = 500112,
                        Name = "Harbourside Plastics Ltd",
                        ContactDetails = Contact,
                        Address = new PostalAddress { Line1 = "1 Quay Street" },
                        UpdatedAt = T0.AddMinutes(1),
                    },
                    new OrganisationEntity
                    {
                        Id = OrganisationB,
                        ReExOrganisationId = "reex-org-b",
                        OrganisationNumber = 500390,
                        Name = "Delta Green Recycling",
                        UpdatedAt = T0.AddMinutes(2),
                    },
                    // No number yet, and pattern characters in its name.
                    new OrganisationEntity
                    {
                        Id = OrganisationC,
                        ReExOrganisationId = "reex-org-c",
                        Name = "Empty Holdings (UK) Ltd.",
                        UpdatedAt = T0.AddMinutes(3),
                    },
                    // Applying for its first registration.
                    new OrganisationEntity
                    {
                        Id = OrganisationD,
                        ReExOrganisationId = "reex-org-d",
                        OrganisationNumber = 500777,
                        Name = "Northgate Timber Ltd",
                        UpdatedAt = T0.AddMinutes(4),
                    },
                ]);

            await mongo
                .GetCollection<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
                .InsertManyAsync(
                [
                    Registration(RegistrationA, OrganisationA, "R24OLD5001120018PL", RegistrationStatus.Created, MaterialType.Plastic, Nation.England, T0, current: false, version: 1),
                    Registration(RegistrationA, OrganisationA, "R25ER5001120018PL", RegistrationStatus.Approved, MaterialType.Plastic, Nation.England, T0.AddHours(1), current: true, version: 2),
                    Registration(RegistrationB, OrganisationB, "R25SR5003900021GL", RegistrationStatus.Created, MaterialType.Glass, Nation.Scotland, T0.AddHours(2), current: true, version: 1),
                    // A new registration's, created when its journey starts: no number until it is approved.
                    Registration(RegistrationC, OrganisationD, null, RegistrationStatus.Created, MaterialType.Wood, Nation.NorthernIreland, T0.AddMinutes(150), current: true, version: 1),
                ]);

            await mongo
                .GetCollection<AccreditationEntity>(DomainModelCollections.AccreditationVersions)
                .InsertManyAsync(
                [
                    Accreditation(AccreditationA, RegistrationA, "A27ER5001120018PL", AccreditationStatus.Approved, 2027, TonnageBand.UpTo5000, T0.AddHours(3), current: true, version: 2, approvedAt: T0.AddDays(-200), bandUpdatedAt: BandUpgradedOn),
                    Accreditation(AccreditationA, RegistrationA, "A26OLD5001120018PL", AccreditationStatus.Cancelled, 2027, TonnageBand.UpTo500, T0.AddMinutes(30), current: false, version: 1),
                    Accreditation(AccreditationB, RegistrationB, "A26SR5003900021GL", AccreditationStatus.Suspended, 2026, TonnageBand.Over10000, T0.AddHours(4), current: true, version: 1, approvedAt: AccreditationBApprovedAt),
                ]);

            await mongo
                .GetCollection<ApplicationEntity>(DomainModelCollections.ApplicationVersions)
                .InsertManyAsync(
                [
                    Application(ApplicationA, RegistrationA, "reex-org-a", "AP27EA500112ABPL", ApplicationStatus.Submitted, 2027, "A27ER5001120018PL", T0.AddHours(5), current: true, version: 2),
                    Application(ApplicationA, RegistrationA, "reex-org-a", null, ApplicationStatus.Withdrawn, 2027, null, T0.AddMinutes(40), current: false, version: 1),
                    Application(DraftApplicationB, null, "reex-org-b", null, ApplicationStatus.Saved, 2026, null, T0.AddHours(6), current: true, version: 1),
                ]);

            // RA-824: an application of each other type, in the same collection.
            await mongo
                .GetCollection<ApplicationEntity>(DomainModelCollections.ApplicationVersions)
                .InsertManyAsync(
                [
                    Typed(OrsChangeApplication, RegistrationA, "reex-org-a", "AP27OC500112ABPL", ApplicationStatus.Submitted, T0.AddHours(9),
                        new OrsChangeDetails
                        {
                            TargetAccreditationId = AccreditationA,
                            OverseasSiteId = SiteA,
                            ChangeKinds = [OrsChangeKind.AddRegisteredSite],
                            Site = new ApplicationOverseasSiteEntry { SiteId = 1, OverseasSiteId = SiteA },
                        }),
                    Typed(TonnageChangeApplication, RegistrationB, "reex-org-b", "AP27TC500390ABGL", ApplicationStatus.Queried, T0.AddHours(10),
                        new TonnageChangeDetails { TargetAccreditationId = AccreditationB, FromBand = TonnageBand.Over10000, ToBand = TonnageBand.UpTo5000 },
                        TonnageChangeWorkItem),
                    Typed(NewRegistrationApplication, RegistrationC, "reex-org-d", null, ApplicationStatus.Saved, T0.AddHours(11), new NewRegistrationDetails()),
                    Typed(AnnualChargeApplication, RegistrationA, "reex-org-a", "AP27AC500112ABPL", ApplicationStatus.Approved, T0.AddHours(12),
                        new AnnualChargeDetails { ChargeYear = 2027 }),
                ]);

            await mongo
                .GetCollection<OverseasSiteEntity>(DomainModelCollections.OverseasSiteVersions)
                .InsertManyAsync(
                [
                    Site(SiteA, RegistrationA, "ORS-0001", "Rotterdam Polymer Works", "Netherlands", OverseasSiteStatus.Active, T0.AddHours(7), current: true, version: 2),
                    Site(SiteA, RegistrationA, "ORS-0001", "Rotterdam Polymer Works", "France", OverseasSiteStatus.Proposed, T0.AddMinutes(50), current: false, version: 1),
                    Site(SiteB, RegistrationB, "ORS-0002", "Hamburg Glashütte", "Germany", OverseasSiteStatus.Proposed, T0.AddHours(8), current: true, version: 1),
                ]);
        }

        public static RegistrationEntity Registration(
            ObjectId entityId, ObjectId organisationId, string? number, RegistrationStatus status,
            MaterialType material, Nation? nation, DateTime validFrom, bool current, long version
        ) =>
            new()
            {
                EntityId = entityId,
                Version = version,
                IsCurrent = current,
                ValidFrom = validFrom,
                OrganisationId = organisationId,
                RegistrationNumber = number,
                Status = status,
                Material = material,
                Nation = nation,
                WasteProcessingType = WasteProcessingKind.Reprocessor,
                ContactDetails = Contact,
            };

        private static AccreditationEntity Accreditation(
            ObjectId entityId, ObjectId registrationId, string number, AccreditationStatus status, int year,
            TonnageBand band, DateTime validFrom, bool current, long version, DateTime? approvedAt = null,
            DateTime? bandUpdatedAt = null
        ) =>
            new()
            {
                EntityId = entityId,
                Version = version,
                IsCurrent = current,
                ValidFrom = validFrom,
                RegistrationId = registrationId,
                AccreditationNumber = number,
                Status = status,
                Year = year,
                TonnageBand = band,
                ApprovedAt = approvedAt,
                TonnageBandUpdatedAt = bandUpdatedAt,
            };

        public static ApplicationEntity Application(
            ObjectId entityId, ObjectId? registrationId, string reExOrganisationId, string? reference,
            ApplicationStatus status, int year, string? reservedNumber, DateTime validFrom, bool current, long version
        ) =>
            new()
            {
                EntityId = entityId,
                Version = version,
                IsCurrent = current,
                ValidFrom = validFrom,
                RegistrationId = registrationId,
                ReExOrganisationId = reExOrganisationId,
                ApplicationReference = reference,
                Status = status,
                SubmittedBy = new Submitter { FullName = ContactName, JobTitle = "Director", Email = ContactEmail },
                Details = new AccreditationDetails
                {
                    Kind = AccreditationKind.New,
                    Year = year,
                    ReservedAccreditationNumber = reservedNumber,
                },
            };

        public static ApplicationEntity Typed(
            ObjectId entityId, ObjectId? registrationId, string reExOrganisationId, string? reference,
            ApplicationStatus status, DateTime validFrom, ApplicationDetails details, Guid? workItemId = null
        ) =>
            new()
            {
                EntityId = entityId,
                Version = 1,
                IsCurrent = true,
                ValidFrom = validFrom,
                RegistrationId = registrationId,
                ReExOrganisationId = reExOrganisationId,
                ApplicationReference = reference,
                Status = status,
                CaseManagementWorkItemId = workItemId,
                Details = details,
            };

        public static OverseasSiteEntity Site(
            ObjectId entityId, ObjectId registrationId, string orsId, string name, string country,
            OverseasSiteStatus status, DateTime validFrom, bool current, long version
        ) =>
            new()
            {
                EntityId = entityId,
                Version = version,
                IsCurrent = current,
                ValidFrom = validFrom,
                RegistrationId = registrationId,
                OrsId = orsId,
                SiteName = name,
                Country = country,
                Status = status,
                Contact = Contact,
            };
    }
}
