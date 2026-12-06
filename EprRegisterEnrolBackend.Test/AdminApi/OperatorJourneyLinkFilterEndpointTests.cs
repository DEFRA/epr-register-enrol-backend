using System.Net;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.Test.Auth;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using EprRegisterEnrolBackend.Utils.Mongo;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using static EprRegisterEnrolBackend.Test.TestSupport.ProblemAssertions;

namespace EprRegisterEnrolBackend.Test.AdminApi;

// RA-755: the exact id filters on the Operator journey search, which find the records that link back to one for
// the Admin UI's Linked records panels. Driven the way the admin service calls it (signed, through the real host
// outside Development) over a real ephemeral Mongo. Every older version seeded links somewhere its current version
// does not, so a filter that read older versions would find it. Every test only reads the seeded world, so the
// class shares one host and one database (a host per test starts the app's startup work against the shared mongod
// over and over), and its tests run one at a time, so the shared log can be cleared before each request.
public class OperatorJourneyLinkFilterEndpointTests : IClassFixture<OperatorJourneyLinkFilterEndpointTests.Fixture>
{
    private const string AdminClientId = "epr-register-enrol-admin";
    private const string AdminSecret = "admin-integration-secret";
    private const string Base = "/admin/operator-journey";

    private static readonly DateTime T0 = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);

    private readonly Fixture _fixture;

    public OperatorJourneyLinkFilterEndpointTests(Fixture fixture) => _fixture = fixture;

    private World _world => _fixture.World;

    public sealed class Fixture : IAsyncLifetime
    {
        private readonly MongoIntegrationFixture _mongo;
        private EphemeralMongoTestFactory? _baseFactory;
        private WebApplicationFactory<Program>? _factory;

        public Fixture(MongoIntegrationFixture mongo) => _mongo = mongo;

        internal World World { get; } = new();

        public CapturingLoggerFactory Logs { get; } = new();

        public HttpClient Client { get; private set; } = null!;

        public IMongoDbClientFactory Mongo => _baseFactory!.Services.GetRequiredService<IMongoDbClientFactory>();

        public async ValueTask InitializeAsync()
        {
            _baseFactory = new EphemeralMongoTestFactory(
                _mongo,
                "admin_oj_links",
                Environments.Production,
                new Dictionary<string, string?>
                {
                    ["ServiceClients:Clients:0:Name"] = "admin",
                    ["ServiceClients:Clients:0:ClientId"] = AdminClientId,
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

        // The seeded database is dropped so it doesn't pile up on the shared mongod.
        public ValueTask DisposeAsync()
        {
            Mongo.GetClient().DropDatabase(_baseFactory!.DatabaseName);
            Client.Dispose();
            _factory?.Dispose();
            _baseFactory.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<HttpResponseMessage> Get(string path) =>
        _fixture.Client.SendAsync(ServiceClientSigner.Request(HttpMethod.Get, path, AdminClientId, AdminSecret), Ct);

    private async Task<JsonElement> Page(string path)
    {
        var response = await Get(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
    }

    // The query with each {Name} swapped for the seeded id of that name, then the ids of the rows it lists, in order.
    private async Task<List<string>> Ids(string pathAndQuery) =>
        (await Page($"{Base}/{_world.Resolve(pathAndQuery)}"))
            .GetProperty("items")
            .EnumerateArray()
            .Select(i => i.GetProperty("id").GetString()!)
            .ToList();

    private List<string> Names(string names) =>
        names.Length == 0 ? [] : names.Split(',').Select(name => _world.Resolve($"{{{name}}}")).ToList();

    // ---- each filter matches exactly, current versions only, newest first ----

    [Theory]
    [InlineData("accreditations?registrationId={RegistrationA}", "AccreditationC,AccreditationA")]
    [InlineData("accreditations?registrationId={RegistrationB}", "AccreditationB")]
    [InlineData("accreditations?applicationId={ApplicationA}", "AccreditationA")]
    [InlineData("accreditations?applicationId={ApplicationB}", "AccreditationB")]
    [InlineData("accreditations?overseasSiteId={SiteA}", "AccreditationC,AccreditationA")]
    [InlineData("accreditations?overseasSiteId={SiteB}", "AccreditationB")]
    [InlineData("accreditation-applications?registrationId={RegistrationA}", "ApplicationA")]
    [InlineData("accreditation-applications?registrationId={RegistrationB}", "ApplicationB")]
    [InlineData("accreditation-applications?reExOrganisationId=reex-org-a", "DraftApplicationC,ApplicationA")]
    [InlineData("accreditation-applications?reExOrganisationId=reex-org-b", "ApplicationB")]
    [InlineData("accreditation-applications?caseManagementWorkItemId={WorkItemA}", "ApplicationA")]
    [InlineData("accreditation-applications?caseManagementWorkItemId={WorkItemB}", "ApplicationB")]
    [InlineData("registrations?organisationId={OrganisationA}", "RegistrationC,RegistrationA")]
    [InlineData("registrations?organisationId={OrganisationB}", "RegistrationB")]
    [InlineData("overseas-sites?registrationId={RegistrationA}", "SiteD,SiteA")]
    [InlineData("overseas-sites?registrationId={RegistrationB}", "SiteB")]
    [InlineData("overseas-sites?proposedByApplicationId={ApplicationA}", "SiteD,SiteA")]
    [InlineData("overseas-sites?proposedByApplicationId={ApplicationB}", "SiteB")]
    [InlineData("overseas-sites?interimSiteProposedByApplicationId={ApplicationA}", "SiteB")]
    [InlineData("overseas-sites?interimSiteProposedByApplicationId={ApplicationB}", "SiteA")]
    [InlineData("organisations?reExOrganisationId=reex-org-a", "OrganisationA")]
    [InlineData("organisations?reExOrganisationId=6512a0f0c0ffee0000000001", "OrganisationC")]
    public async Task ALinkFilter_FindsExactlyTheCurrentRecordsThatLinkToIt(string pathAndQuery, string expected)
    {
        (await Ids(pathAndQuery)).Should().Equal(Names(expected));
    }

    // Each older version links where its current version no longer does.
    [Theory]
    [InlineData("accreditations?registrationId={RegistrationC}")]
    [InlineData("accreditations?applicationId={ApplicationC}")]
    [InlineData("accreditations?overseasSiteId={SiteC}")]
    [InlineData("accreditation-applications?registrationId={RegistrationC}")]
    [InlineData("accreditation-applications?reExOrganisationId=6512a0f0c0ffee0000000001")]
    [InlineData("accreditation-applications?caseManagementWorkItemId={WorkItemOld}")]
    [InlineData("registrations?organisationId={OrganisationC}")]
    [InlineData("overseas-sites?registrationId={RegistrationC}")]
    [InlineData("overseas-sites?proposedByApplicationId={ApplicationC}")]
    [InlineData("overseas-sites?interimSiteProposedByApplicationId={ApplicationC}")]
    public async Task ALinkHeldOnlyByAnOlderVersion_FindsNothing(string pathAndQuery)
    {
        var page = await Page($"{Base}/{_world.Resolve(pathAndQuery)}");

        page.GetProperty("totalItems").GetInt32().Should().Be(0);
        page.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Theory]
    [InlineData("accreditations?registrationId={Unlinked}")]
    [InlineData("accreditations?applicationId={Unlinked}")]
    [InlineData("accreditations?overseasSiteId={Unlinked}")]
    [InlineData("accreditation-applications?registrationId={Unlinked}")]
    [InlineData("accreditation-applications?reExOrganisationId=reex-org-unknown")]
    [InlineData("accreditation-applications?caseManagementWorkItemId=00000000-0000-0000-0000-000000000000")]
    [InlineData("registrations?organisationId={Unlinked}")]
    [InlineData("overseas-sites?registrationId={Unlinked}")]
    [InlineData("overseas-sites?proposedByApplicationId={Unlinked}")]
    [InlineData("overseas-sites?interimSiteProposedByApplicationId={Unlinked}")]
    [InlineData("organisations?reExOrganisationId=reex-org-unknown")]
    public async Task AnIdNothingLinksTo_IsAnEmptyPage_NotAnError(string pathAndQuery)
    {
        (await Ids(pathAndQuery)).Should().BeEmpty();
    }

    // Exact, as stored: never "contains", never a pattern, and a ReEx id's case counts.
    [Theory]
    [InlineData("accreditation-applications?reExOrganisationId=reex-org")]
    [InlineData("accreditation-applications?reExOrganisationId=REEX-ORG-A")]
    [InlineData("accreditation-applications?reExOrganisationId=reex-org-.")]
    [InlineData("organisations?reExOrganisationId=.*")]
    [InlineData("organisations?reExOrganisationId=6512a0f0c0ffee000000000")]
    public async Task AReExOrganisationId_MatchesOnlyTheWholeStoredValue(string pathAndQuery)
    {
        (await Ids(pathAndQuery)).Should().BeEmpty();
    }

    // ---- repeated values OR, different filters and q AND ----

    [Theory]
    [InlineData("registrations?organisationId={OrganisationA}&organisationId={OrganisationB}", "RegistrationC,RegistrationB,RegistrationA")]
    [InlineData("accreditations?overseasSiteId={SiteA}&overseasSiteId={SiteB}", "AccreditationC,AccreditationB,AccreditationA")]
    [InlineData("organisations?reExOrganisationId=reex-org-a&reExOrganisationId=reex-org-b", "OrganisationB,OrganisationA")]
    [InlineData("accreditation-applications?caseManagementWorkItemId={WorkItemA}&caseManagementWorkItemId={WorkItemB}", "ApplicationB,ApplicationA")]
    [InlineData("overseas-sites?proposedByApplicationId={ApplicationA}&proposedByApplicationId={ApplicationB}", "SiteD,SiteB,SiteA")]
    [InlineData("overseas-sites?interimSiteProposedByApplicationId={ApplicationA}&interimSiteProposedByApplicationId={ApplicationB}", "SiteB,SiteA")]
    public async Task ARepeatedLinkFilter_MatchesAnyOfItsValues(string pathAndQuery, string expected)
    {
        (await Ids(pathAndQuery)).Should().Equal(Names(expected));
    }

    [Theory]
    [InlineData("accreditations?registrationId={RegistrationA}&year=2027", "AccreditationA")]
    [InlineData("accreditations?registrationId={RegistrationA}&applicationId={ApplicationA}&overseasSiteId={SiteA}", "AccreditationA")]
    [InlineData("accreditations?registrationId={RegistrationB}&applicationId={ApplicationA}", "")]
    [InlineData("accreditations?overseasSiteId={SiteA}&status=Suspended", "AccreditationC")]
    [InlineData("accreditations?registrationId={RegistrationA}&q=A27ER", "AccreditationA")]
    [InlineData("accreditation-applications?reExOrganisationId=reex-org-a&status=Saved", "DraftApplicationC")]
    [InlineData("accreditation-applications?reExOrganisationId=reex-org-a&registrationId={RegistrationB}", "")]
    [InlineData("accreditation-applications?caseManagementWorkItemId={WorkItemA}&reExOrganisationId=reex-org-b", "")]
    [InlineData("registrations?organisationId={OrganisationA}&material=Glass", "RegistrationC")]
    [InlineData("registrations?organisationId={OrganisationA}&q=0018PL", "RegistrationA")]
    [InlineData("overseas-sites?registrationId={RegistrationA}&country=Germany", "")]
    [InlineData("overseas-sites?registrationId={RegistrationA}&q=ORS-0001", "SiteA")]
    [InlineData("overseas-sites?proposedByApplicationId={ApplicationA}&registrationId={RegistrationA}", "SiteD,SiteA")]
    [InlineData("overseas-sites?proposedByApplicationId={ApplicationA}&registrationId={RegistrationB}", "")]
    [InlineData("overseas-sites?proposedByApplicationId={ApplicationA}&status=Proposed", "SiteD")]
    [InlineData("overseas-sites?proposedByApplicationId={ApplicationA}&q=ORS-0003", "SiteD")]
    [InlineData("overseas-sites?interimSiteProposedByApplicationId={ApplicationA}&registrationId={RegistrationB}", "SiteB")]
    [InlineData("overseas-sites?interimSiteProposedByApplicationId={ApplicationA}&registrationId={RegistrationA}", "")]
    [InlineData("overseas-sites?interimSiteProposedByApplicationId={ApplicationB}&proposedByApplicationId={ApplicationA}", "SiteA")]
    [InlineData("overseas-sites?interimSiteProposedByApplicationId={ApplicationA}&proposedByApplicationId={ApplicationA}", "")]
    [InlineData("overseas-sites?interimSiteProposedByApplicationId={ApplicationA}&q=ORS-0002", "SiteB")]
    [InlineData("organisations?reExOrganisationId=reex-org-a&hasRegistration=false", "")]
    [InlineData("organisations?reExOrganisationId=6512a0f0c0ffee0000000001&hasRegistration=false", "OrganisationC")]
    public async Task ALinkFilter_AndTheOtherFiltersAndQ_MustAllMatch(string pathAndQuery, string expected)
    {
        (await Ids(pathAndQuery)).Should().Equal(Names(expected));
    }

    // ---- rows carry the ids the Admin UI follows ----

    [Fact]
    public async Task TheRowsALinkFilterFinds_CarryTheirRegistrationAndOrganisationIds()
    {
        var accreditation = (await Page($"{Base}/accreditations?applicationId={_world.ApplicationA}"))
            .GetProperty("items")[0];
        accreditation.GetProperty("registrationId").GetString().Should().Be(_world.RegistrationA.ToString());
        accreditation.GetProperty("organisation").GetProperty("id").GetString().Should().Be(_world.OrganisationA.ToString());

        var site = (await Page($"{Base}/overseas-sites?registrationId={_world.RegistrationB}")).GetProperty("items")[0];
        site.GetProperty("registrationId").GetString().Should().Be(_world.RegistrationB.ToString());
        site.GetProperty("organisation").GetProperty("id").GetString().Should().Be(_world.OrganisationB.ToString());

        var application = (await Page($"{Base}/accreditation-applications?caseManagementWorkItemId={_world.WorkItemA}"))
            .GetProperty("items")[0];
        application.GetProperty("registrationId").GetString().Should().Be(_world.RegistrationA.ToString());
        application.GetProperty("organisation").GetProperty("id").GetString().Should().Be(_world.OrganisationA.ToString());

        var registration = (await Page($"{Base}/registrations?organisationId={_world.OrganisationB}")).GetProperty("items")[0];
        registration.GetProperty("organisation").GetProperty("id").GetString().Should().Be(_world.OrganisationB.ToString());
    }

    // ---- a bad value is refused, and logged at Warning without the value ----

    [Theory]
    [InlineData("accreditations?registrationId=", "invalid_registration_id")]
    [InlineData("accreditations?registrationId=not-an-id", "invalid_registration_id")]
    [InlineData("accreditations?registrationId=6650f1c2a4b3d2e1f0a9b8c", "invalid_registration_id")]
    [InlineData("accreditations?registrationId=6650f1c2a4b3d2e1f0a9b8c7a", "invalid_registration_id")]
    [InlineData("accreditations?registrationId=%206650f1c2a4b3d2e1f0a9b8c7", "invalid_registration_id")]
    [InlineData("accreditations?registrationId=6650f1c2a4b3d2e1f0a9b8c7%20", "invalid_registration_id")]
    [InlineData("accreditations?registrationId=6650f1c2a4b3d2e1f0a9b8zz", "invalid_registration_id")]
    [InlineData("accreditations?applicationId=AP27EA500112ABPL", "invalid_application_id")]
    [InlineData("accreditations?overseasSiteId=ORS-0001", "invalid_overseas_site_id")]
    [InlineData("accreditation-applications?registrationId=R25ER5001120018PL", "invalid_registration_id")]
    [InlineData("accreditation-applications?reExOrganisationId=", "invalid_re_ex_organisation_id")]
    [InlineData("accreditation-applications?reExOrganisationId=%20%20", "invalid_re_ex_organisation_id")]
    [InlineData("accreditation-applications?reExOrganisationId=reex%0Aorg", "invalid_re_ex_organisation_id")]
    [InlineData("accreditation-applications?caseManagementWorkItemId=", "invalid_case_management_work_item_id")]
    [InlineData("accreditation-applications?caseManagementWorkItemId=not-a-guid", "invalid_case_management_work_item_id")]
    [InlineData("accreditation-applications?caseManagementWorkItemId=3f2504e04f8941d39a0c0305e82c3301", "invalid_case_management_work_item_id")]
    [InlineData("accreditation-applications?caseManagementWorkItemId=%7B3f2504e0-4f89-41d3-9a0c-0305e82c3301%7D", "invalid_case_management_work_item_id")]
    [InlineData("accreditation-applications?caseManagementWorkItemId=%203f2504e0-4f89-41d3-9a0c-0305e82c3301", "invalid_case_management_work_item_id")]
    [InlineData("accreditation-applications?caseManagementWorkItemId=3f2504e0-4f89-41d3-9a0c-0305e82c3301%20", "invalid_case_management_work_item_id")]
    [InlineData("registrations?organisationId=500112", "invalid_organisation_id")]
    [InlineData("overseas-sites?registrationId=null", "invalid_registration_id")]
    [InlineData("overseas-sites?proposedByApplicationId=", "invalid_proposed_by_application_id")]
    [InlineData("overseas-sites?proposedByApplicationId=AP27EA500112ABPL", "invalid_proposed_by_application_id")]
    [InlineData("overseas-sites?proposedByApplicationId=%206650f1c2a4b3d2e1f0a9b8c7", "invalid_proposed_by_application_id")]
    [InlineData("overseas-sites?interimSiteProposedByApplicationId=", "invalid_interim_site_proposed_by_application_id")]
    [InlineData("overseas-sites?interimSiteProposedByApplicationId=AP27EA500112ABPL", "invalid_interim_site_proposed_by_application_id")]
    [InlineData("overseas-sites?interimSiteProposedByApplicationId=6650f1c2a4b3d2e1f0a9b8c7%20", "invalid_interim_site_proposed_by_application_id")]
    [InlineData("organisations?reExOrganisationId=%00", "invalid_re_ex_organisation_id")]
    public async Task ABadLinkValue_Is400_WithItsCode_AndIsLoggedAtWarning_WithoutTheValue(string pathAndQuery, string code)
    {
        _fixture.Logs.Clear();

        var response = await Get($"{Base}/{pathAndQuery}");

        await AssertProblem(response, HttpStatusCode.BadRequest, code);
        var warning = _fixture.Logs.Entries.Should()
            .ContainSingle(e =>
                e.LogLevel == LogLevel.Warning && e.Message.StartsWith("Admin Operator journey search (")
            )
            .Subject;
        warning.Properties["Code"].Should().Be(code);
        warning.Properties["RecordTypePath"].Should().Be(pathAndQuery[..pathAndQuery.IndexOf('?')]);
        var sent = Uri.UnescapeDataString(pathAndQuery[(pathAndQuery.IndexOf('=') + 1)..]);
        if (sent.Trim().Length > 0)
            warning.Message.Should().NotContain(sent.Trim());
        _fixture.Logs.Entries.Should().NotContain(e => e.LogLevel >= LogLevel.Error);
    }

    // One bad value among good ones refuses the whole search, so a link is never silently dropped.
    [Fact]
    public async Task OneBadValueAmongGoodOnes_Is400()
    {
        var response = await Get($"{Base}/registrations?organisationId={_world.OrganisationA}&organisationId=nope");

        await AssertProblem(response, HttpStatusCode.BadRequest, "invalid_organisation_id");
    }

    // A filter only works where it is a link: elsewhere, or misspelt, it is refused rather than ignored.
    [Theory]
    [InlineData("registrations?registrationId={RegistrationA}")]
    [InlineData("organisations?organisationId={OrganisationA}")]
    [InlineData("overseas-sites?applicationId={ApplicationA}")]
    [InlineData("accreditations?caseManagementWorkItemId={WorkItemA}")]
    [InlineData("accreditation-applications?proposedByApplicationId={ApplicationA}")]
    [InlineData("registrations?interimSiteProposedByApplicationId={ApplicationA}")]
    [InlineData("overseas-sites?interimSiteProposedById={ApplicationA}")]
    [InlineData("registrations?reExOrganisationId=reex-org-a")]
    [InlineData("accreditations?RegistrationId={RegistrationA}")]
    [InlineData("accreditation-applications?reexOrganisationId=reex-org-a")]
    public async Task ALinkFilterWhereItIsNotOne_IsAnUnknownParameter(string pathAndQuery)
    {
        var response = await Get($"{Base}/{_world.Resolve(pathAndQuery)}");

        await AssertProblem(response, HttpStatusCode.BadRequest, "unknown_parameter");
    }

    // ---- odd but valid input, as a direct API caller might send it ----

    [Fact]
    public async Task UpperCaseHex_IsTheSameObjectIdAndGuid()
    {
        (await Ids($"registrations?organisationId={_world.OrganisationB.ToString().ToUpperInvariant()}"))
            .Should().Equal(Names("RegistrationB"));
        (await Ids($"accreditation-applications?caseManagementWorkItemId={_world.WorkItemB.ToString().ToUpperInvariant()}"))
            .Should().Equal(Names("ApplicationB"));
        (await Ids($"overseas-sites?proposedByApplicationId={_world.ApplicationB.ToString().ToUpperInvariant()}"))
            .Should().Equal(Names("SiteB"));
        (await Ids($"overseas-sites?interimSiteProposedByApplicationId={_world.ApplicationA.ToString().ToUpperInvariant()}"))
            .Should().Equal(Names("SiteB"));
    }

    [Fact]
    public async Task TheSameIdRepeatedManyTimes_ListsEachRecordOnce()
    {
        var query = string.Join("&", Enumerable.Repeat($"overseasSiteId={_world.SiteA}", 200));

        var page = await Page($"{Base}/accreditations?{query}");

        page.GetProperty("totalItems").GetInt32().Should().Be(2);
        page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString())
            .Should().Equal(Names("AccreditationC,AccreditationA"));
    }

    [Fact]
    public async Task AReExOrganisationIdWithMongoOperatorCharacters_IsMatchedAsText()
    {
        (await Ids("organisations?reExOrganisationId=%7B%22%24ne%22%3A%22x%22%7D")).Should().BeEmpty();
        (await Ids("organisations?reExOrganisationId=%24where")).Should().BeEmpty();
    }

    [Fact]
    public async Task AReExOrganisationIdOf100Characters_IsTaken_And101IsRefused()
    {
        (await Ids($"organisations?reExOrganisationId={new string('a', 100)}")).Should().BeEmpty();
        await AssertProblem(
            await Get($"{Base}/organisations?reExOrganisationId={new string('a', 101)}"),
            HttpStatusCode.BadRequest,
            "invalid_re_ex_organisation_id"
        );
    }

    [Fact]
    public async Task ALinkFilter_PagesLikeAnyOtherSearch()
    {
        var first = await Page($"{Base}/registrations?organisationId={_world.OrganisationA}&limit=1");
        var second = await Page($"{Base}/registrations?organisationId={_world.OrganisationA}&limit=1&pageNumber=2");

        first.GetProperty("totalItems").GetInt32().Should().Be(2);
        first.GetProperty("items")[0].GetProperty("id").GetString().Should().Be(_world.RegistrationC.ToString());
        second.GetProperty("items")[0].GetProperty("id").GetString().Should().Be(_world.RegistrationA.ToString());
    }

    // The seeded domain model. Organisation A has registrations A and C, B has registration B, and C has none.
    // Registration A has accreditations A (2027) and C (2026), application A and sites A and D (both proposed by
    // application A); registration B has accreditation B, application B and site B (proposed by application B).
    // Site A's interim site was proposed by application B, and one of site B's by application A. Each older version links to the C records, or the old work item.
    internal sealed class World
    {
        public ObjectId OrganisationA { get; } = ObjectId.GenerateNewId();
        public ObjectId OrganisationB { get; } = ObjectId.GenerateNewId();
        public ObjectId OrganisationC { get; } = ObjectId.GenerateNewId();
        public ObjectId RegistrationA { get; } = ObjectId.GenerateNewId();
        public ObjectId RegistrationB { get; } = ObjectId.GenerateNewId();
        public ObjectId RegistrationC { get; } = ObjectId.GenerateNewId();
        public ObjectId AccreditationA { get; } = ObjectId.GenerateNewId();
        public ObjectId AccreditationB { get; } = ObjectId.GenerateNewId();
        public ObjectId AccreditationC { get; } = ObjectId.GenerateNewId();
        public ObjectId ApplicationA { get; } = ObjectId.GenerateNewId();
        public ObjectId ApplicationB { get; } = ObjectId.GenerateNewId();
        public ObjectId ApplicationC { get; } = ObjectId.GenerateNewId();
        public ObjectId DraftApplicationC { get; } = ObjectId.GenerateNewId();
        public ObjectId SiteA { get; } = ObjectId.GenerateNewId();
        public ObjectId SiteB { get; } = ObjectId.GenerateNewId();
        public ObjectId SiteC { get; } = ObjectId.GenerateNewId();
        public ObjectId SiteD { get; } = ObjectId.GenerateNewId();
        public ObjectId Unlinked { get; } = ObjectId.GenerateNewId();
        public Guid WorkItemA { get; } = Guid.NewGuid();
        public Guid WorkItemB { get; } = Guid.NewGuid();
        public Guid WorkItemOld { get; } = Guid.NewGuid();

        /// <summary><paramref name="text"/> with each <c>{Name}</c> swapped for the id of that name.</summary>
        public string Resolve(string text) =>
            typeof(World)
                .GetProperties()
                .Aggregate(text, (result, property) => result.Replace($"{{{property.Name}}}", property.GetValue(this)!.ToString()));

        public async Task SeedAsync(IMongoDbClientFactory mongo)
        {
            await mongo
                .GetCollection<OrganisationEntity>(DomainModelCollections.Organisations)
                .InsertManyAsync(
                [
                    new OrganisationEntity { Id = OrganisationA, ReExOrganisationId = "reex-org-a", OrganisationNumber = 500112, Name = "Harbourside Plastics Ltd", UpdatedAt = T0.AddMinutes(1) },
                    new OrganisationEntity { Id = OrganisationB, ReExOrganisationId = "reex-org-b", OrganisationNumber = 500390, Name = "Delta Green Recycling", UpdatedAt = T0.AddMinutes(2) },
                    // A ReEx id that looks like an ObjectId: matched as the text it is.
                    new OrganisationEntity { Id = OrganisationC, ReExOrganisationId = "6512a0f0c0ffee0000000001", Name = "Empty Holdings Ltd", UpdatedAt = T0.AddMinutes(3) },
                ],
                    cancellationToken: TestContext.Current.CancellationToken
                );

            await mongo
                .GetCollection<RegistrationEntity>(DomainModelCollections.RegistrationVersions)
                .InsertManyAsync(
                [
                    Registration(RegistrationA, OrganisationC, "R24OLD5001120018PL", MaterialType.Plastic, T0, current: false, version: 1),
                    Registration(RegistrationA, OrganisationA, "R25ER5001120018PL", MaterialType.Plastic, T0.AddHours(1), current: true, version: 2),
                    Registration(RegistrationB, OrganisationB, "R25SR5003900021GL", MaterialType.Glass, T0.AddHours(2), current: true, version: 1),
                    Registration(RegistrationC, OrganisationA, "R25ER5001120019GL", MaterialType.Glass, T0.AddHours(3), current: true, version: 1),
                ],
                    cancellationToken: TestContext.Current.CancellationToken
                );

            await mongo
                .GetCollection<AccreditationEntity>(DomainModelCollections.AccreditationVersions)
                .InsertManyAsync(
                [
                    Accreditation(AccreditationA, RegistrationC, ApplicationC, [SiteC], "A26OLD5001120018PL", AccreditationStatus.Cancelled, 2027, T0.AddMinutes(30), current: false, version: 1),
                    Accreditation(AccreditationA, RegistrationA, ApplicationA, [SiteA], "A27ER5001120018PL", AccreditationStatus.Approved, 2027, T0.AddHours(4), current: true, version: 2),
                    Accreditation(AccreditationB, RegistrationB, ApplicationB, [SiteB], "A26SR5003900021GL", AccreditationStatus.Approved, 2026, T0.AddHours(5), current: true, version: 1),
                    // No approving application, and site A listed with others.
                    Accreditation(AccreditationC, RegistrationA, null, [ObjectId.GenerateNewId(), SiteA], "A26ER5001120018PL", AccreditationStatus.Suspended, 2026, T0.AddHours(6), current: true, version: 1),
                ],
                    cancellationToken: TestContext.Current.CancellationToken
                );

            await mongo
                .GetCollection<ApplicationEntity>(DomainModelCollections.ApplicationVersions)
                .InsertManyAsync(
                [
                    Application(ApplicationA, RegistrationC, "6512a0f0c0ffee0000000001", WorkItemOld, ApplicationStatus.Withdrawn, T0.AddMinutes(40), current: false, version: 1),
                    Application(ApplicationA, RegistrationA, "reex-org-a", WorkItemA, ApplicationStatus.Submitted, T0.AddHours(7), current: true, version: 2),
                    Application(ApplicationB, RegistrationB, "reex-org-b", WorkItemB, ApplicationStatus.Submitted, T0.AddHours(8), current: true, version: 1),
                    Application(DraftApplicationC, null, "reex-org-a", null, ApplicationStatus.Saved, T0.AddHours(9), current: true, version: 1),
                ],
                    cancellationToken: TestContext.Current.CancellationToken
                );

            await mongo
                .GetCollection<OverseasSiteEntity>(DomainModelCollections.OverseasSiteVersions)
                .InsertManyAsync(
                [
                    Site(SiteA, RegistrationC, ApplicationC, "ORS-0001", "France", OverseasSiteStatus.Proposed, T0.AddMinutes(50), current: false, version: 1, interimSitesProposedBy: [ApplicationC]),
                    // Proposed by application A; its interim site by application B.
                    Site(SiteA, RegistrationA, ApplicationA, "ORS-0001", "Netherlands", OverseasSiteStatus.Active, T0.AddHours(10), current: true, version: 2, interimSitesProposedBy: [ApplicationB]),
                    // Proposed by application B; one interim site by application A, one with no proposer.
                    Site(SiteB, RegistrationB, ApplicationB, "ORS-0002", "Germany", OverseasSiteStatus.Active, T0.AddHours(11), current: true, version: 1, interimSitesProposedBy: [null, ApplicationA]),
                    // A second site application A proposed, not yet approved.
                    Site(SiteD, RegistrationA, ApplicationA, "ORS-0003", "Belgium", OverseasSiteStatus.Proposed, T0.AddHours(12), current: true, version: 1),
                ],
                    cancellationToken: TestContext.Current.CancellationToken
                );
        }

        private static RegistrationEntity Registration(
            ObjectId entityId, ObjectId organisationId, string number, MaterialType material, DateTime validFrom,
            bool current, long version
        ) =>
            new()
            {
                EntityId = entityId,
                Version = version,
                IsCurrent = current,
                ValidFrom = validFrom,
                OrganisationId = organisationId,
                RegistrationNumber = number,
                Status = RegistrationStatus.Approved,
                Material = material,
                Nation = Nation.England,
                WasteProcessingType = WasteProcessingKind.Reprocessor,
            };

        private static AccreditationEntity Accreditation(
            ObjectId entityId, ObjectId registrationId, ObjectId? applicationId, ObjectId[] siteIds, string number,
            AccreditationStatus status, int year, DateTime validFrom, bool current, long version
        ) =>
            new()
            {
                EntityId = entityId,
                Version = version,
                IsCurrent = current,
                ValidFrom = validFrom,
                RegistrationId = registrationId,
                ApplicationId = applicationId,
                AccreditationOverseasSites = siteIds.Select(id => new AccreditationOverseasSiteEntry { OverseasSiteId = id }).ToList(),
                AccreditationNumber = number,
                Status = status,
                Year = year,
                TonnageBand = TonnageBand.UpTo5000,
            };

        private static ApplicationEntity Application(
            ObjectId entityId, ObjectId? registrationId, string reExOrganisationId, Guid? workItemId,
            ApplicationStatus status, DateTime validFrom, bool current, long version
        ) =>
            new()
            {
                EntityId = entityId,
                Version = version,
                IsCurrent = current,
                ValidFrom = validFrom,
                RegistrationId = registrationId,
                ReExOrganisationId = reExOrganisationId,
                CaseManagementWorkItemId = workItemId,
                Status = status,
                Details = new AccreditationDetails { Kind = AccreditationKind.New, Year = 2027 },
            };

        private static OverseasSiteEntity Site(
            ObjectId entityId, ObjectId registrationId, ObjectId proposedByApplicationId, string orsId, string country,
            OverseasSiteStatus status, DateTime validFrom, bool current, long version,
            ObjectId?[]? interimSitesProposedBy = null
        ) =>
            new()
            {
                EntityId = entityId,
                Version = version,
                IsCurrent = current,
                ValidFrom = validFrom,
                RegistrationId = registrationId,
                OrsId = orsId,
                SiteName = $"Site {orsId}",
                Country = country,
                Status = status,
                ProposedByApplicationId = proposedByApplicationId,
                InterimSites = (interimSitesProposedBy ?? [])
                    .Select((proposedBy, i) => new InterimSiteEntry { SiteNumber = $"00{i + 1}", ProposedByApplicationId = proposedBy })
                    .ToList(),
            };
    }
}