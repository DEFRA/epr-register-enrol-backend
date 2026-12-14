using System.Net;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApi;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Test.Auth;
using EprRegisterEnrolBackend.Test.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static EprRegisterEnrolBackend.Test.TestSupport.ProblemAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationApi;

// RA-778: the /v2 fetch route, driven as a service client drives them: signed requests through the real host,
// following links.next, against a real ephemeral Mongo.
public class AccreditationApiFetchTests : IDisposable
{
    private const string ReExClientId = "epr-backend";
    private const string ReExSecret = "reex-integration-secret";
    private const string OtherClientId = "another-consumer";
    private const string OtherSecret = "another-integration-secret";
    private const string Fetch = "/v2/accreditations/fetch";

    private readonly EphemeralMongoTestFactory _factory;
    private readonly HttpClient _client;

    public AccreditationApiFetchTests(MongoIntegrationFixture fixture)
    {
        _factory = new EphemeralMongoTestFactory(
            fixture,
            "accreditation_api_fetch",
            Environments.Production,
            new Dictionary<string, string?>
            {
                ["ServiceClients:Clients:0:Name"] = "reex",
                ["ServiceClients:Clients:0:ClientId"] = ReExClientId,
                ["ServiceClients:Clients:1:Name"] = "other",
                ["ServiceClients:Clients:1:ClientId"] = OtherClientId,
                ["AUTH_SHARED_SECRET:REEX"] = ReExSecret,
                ["AUTH_SHARED_SECRET:OTHER"] = OtherSecret,
                ["AUTH_SHARED_SECRET:MANAGEMENT_BE"] = "integration-management-be-secret",
                ["AUTH_SHARED_SECRET:FRONTEND"] = "integration-frontend-secret",
                ["CaseWorking:UseStub"] = "true",
            }
        );
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        GC.SuppressFinalize(this);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task Seed(
        int index,
        int year = 2027,
        ApplicationStatus status = ApplicationStatus.Approved,
        int orgId = 500027,
        string? registration = null
    )
    {
        var application = new AccreditationApplicationModel
        {
            OrganisationId = "reex-object-id",
            OrgId = orgId,
            OrganisationName = "Egger (UK) Limited",
            Year = year,
            MaterialType = MaterialType.Aluminium,
            ApplicationStatus = status,
            RegistrationReference = registration ?? $"R27EX500027001{index}AL",
            AccreditationReference = $"A27EX500027001{index}AL",
            IsExporter = true,
            WasteProcessingType = "exporter",
            Nation = Nation.England,
            OverseasSites = new AccreditationApplicationOverseasSites { Sites = [Site(1, "001")] },
        };
        var created = await _factory
            .Services.GetRequiredService<IAccreditationApplicationPersistence>()
            .CreateAsync(application);
        created.Should().NotBeNull();
    }

    private static OverseasSiteModel Site(int id, string orsId) =>
        new()
        {
            SiteId = id,
            OrsId = orsId,
            SiteName = $"Site {orsId}",
            AddressLine1 = $"{id} Hafenstrasse",
            TownOrCity = "Hamburg",
            Country = "Germany",
            Selected = true,
        };

    private Task<HttpResponseMessage> Get(
        string path,
        string clientId = ReExClientId,
        string secret = ReExSecret
    ) => _client.SendAsync(ServiceClientSigner.Request(HttpMethod.Get, path, clientId, secret), Ct);

    private async Task<JsonElement> GetJson(string path)
    {
        var response = await Get(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK, path);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
    }

    private static string? Next(JsonElement document) =>
        document.GetProperty("links").GetProperty("next").GetString();

    // Follows links.next, as given, until it is null.
    private async Task<List<List<string>>> Walk(string path, string member)
    {
        var batches = new List<List<string>>();
        string? url = path;
        while (url is not null)
        {
            var document = await GetJson(url);
            batches.Add(
                document
                    .GetProperty("data")
                    .EnumerateArray()
                    .Select(item => item.GetProperty(member).GetString()!)
                    .ToList()
            );
            url = Next(document);
            batches.Count.Should().BeLessThan(20, "a walk must end");
        }

        return batches;
    }

    [Fact]
    public async Task Fetch_FollowingNext_ReturnsEveryAccreditationOnce_InAFixedOrder()
    {
        for (var i = 5; i >= 1; i--)
            await Seed(i);
        await Seed(6, status: ApplicationStatus.Submitted);

        var batches = await Walk($"{Fetch}?page[size]=2", "accreditationNumber");

        batches.Select(b => b.Count).Should().Equal(2, 2, 1);
        // The order of the application ids: the order they were created in.
        batches
            .SelectMany(b => b)
            .Should()
            .Equal(Enumerable.Range(1, 5).Reverse().Select(i => $"A27EX500027001{i}AL"));
    }

    [Fact]
    public async Task Fetch_ReturnsDataLinksAndMeta_WithRecordsAsSearchReturnsThem()
    {
        await Seed(1);

        var fetched = await GetJson(Fetch);
        var searched = await GetJson("/v1/accreditations");

        fetched.EnumerateObject().Select(p => p.Name).Should().Equal("data", "links", "meta");
        fetched.GetProperty("data")[0].GetRawText().Should().Be(searched.GetProperty("items")[0].GetRawText());
        fetched.GetProperty("links").GetProperty("self").GetString().Should().Be(Fetch);
        fetched.GetProperty("links").GetProperty("next").ValueKind.Should().Be(JsonValueKind.Null);
        fetched.GetProperty("meta").GetProperty("page").GetProperty("size").GetInt32().Should().Be(20);
    }

    [Fact]
    public async Task Fetch_WithNothingGranted_IsEmpty()
    {
        var document = await GetJson($"{Fetch}?page[size]=500");

        document.GetProperty("data").GetArrayLength().Should().Be(0);
        Next(document).Should().BeNull();
    }

    [Fact]
    public async Task Fetch_Filters_AreAppliedAndCarriedIntoNext()
    {
        await Seed(1);
        await Seed(2, year: 2028);
        await Seed(3, orgId: 500099);
        await Seed(4);

        var first = await GetJson(
            $"{Fetch}?filter[accreditationYear]=2027&filter[organisationNumber]=500027"
                + "&filter[latestStatus.status]=approved,suspended&page[size]=1"
        );

        Next(first)
            .Should()
            .StartWith(
                $"{Fetch}?filter[accreditationYear]=2027&filter[organisationNumber]=500027"
                    + "&filter[latestStatus.status]=approved%2Csuspended&page[size]=1&page[after]="
            );
        var rest = await Walk(Next(first)!, "accreditationNumber");
        rest.SelectMany(b => b).Should().Equal("A27EX5000270014AL");
    }

    [Theory]
    [InlineData("filter[registrationNumber]=R27EX5000270012AL", 1)]
    [InlineData("filter[latestStatus.status]=suspended", 0)]
    [InlineData("filter[latestStatus.status]=suspended,cancelled", 0)]
    [InlineData("filter[latestStatus.status]=suspended,approved", 2)]
    [InlineData("filter%5BaccreditationYear%5D=2027", 2)]
    public async Task Fetch_FiltersByEachField(string query, int expected)
    {
        await Seed(1);
        await Seed(2);

        var document = await GetJson($"{Fetch}?{query}");

        document.GetProperty("data").GetArrayLength().Should().Be(expected);
    }

    [Theory]
    [InlineData("sort=accreditationNumber", "sort_not_supported")]
    [InlineData("year=2027", "unknown_parameter")]
    [InlineData("pageNumber=2", "unknown_parameter")]
    [InlineData("limit=500", "unknown_parameter")]
    [InlineData("page[number]=2", "unknown_parameter")]
    [InlineData("page[before]=abc", "unknown_parameter")]
    [InlineData("filter[material]=Glass", "unknown_parameter")]
    [InlineData("page[size]=10&page[size]=20", "repeated_parameter")]
    [InlineData("page[size]=0", "invalid_paging")]
    [InlineData("page[size]=501", "invalid_paging")]
    [InlineData("page[size]=ten", "invalid_paging")]
    [InlineData("filter[accreditationYear]=99", "invalid_year")]
    [InlineData("filter[organisationNumber]=abc", "invalid_organisation_number")]
    [InlineData("filter[registrationNumber]=a%20b", "invalid_registration_number")]
    [InlineData("filter[latestStatus.status]=approved,granted", "invalid_status")]
    [InlineData("page[after]=", "invalid_cursor")]
    [InlineData("page[after]=not-a-cursor", "invalid_cursor")]
    [InlineData("page[after]=a.b.c", "invalid_cursor")]
    public async Task Fetch_InvalidQuery_Is400(string query, string code)
    {
        await AssertProblem(await Get($"{Fetch}?{query}"), HttpStatusCode.BadRequest, code);
    }

    [Fact]
    public async Task Fetch_ACursorSentWithOtherFilters_OrAltered_Is400()
    {
        await Seed(1);
        await Seed(2);
        var next = Next(await GetJson($"{Fetch}?filter[accreditationYear]=2027&page[size]=1"))!;
        var cursor = next[(next.IndexOf("page[after]=", StringComparison.Ordinal) + 12)..];
        var forged = FetchCursor.Create("not-the-secret", $"{Fetch}?", "ffffffffffffffffffffffff");

        foreach (
            var url in new[]
            {
                $"{Fetch}?page[after]={cursor}",
                $"{Fetch}?filter[accreditationYear]=2028&page[after]={cursor}",
                $"{next}x",
                $"{Fetch}?page[after]={forged}",
            }
        )
        {
            await AssertProblem(await Get(url), HttpStatusCode.BadRequest, "invalid_cursor");
        }

        // The size may change between requests: it isn't part of the cursor.
        (await GetJson(next.Replace("page[size]=1", "page[size]=500")))
            .GetProperty("data")
            .GetArrayLength()
            .Should()
            .Be(1);
    }

    [Fact]
    public async Task Fetch_ACursorIssuedToAnotherClient_Is400()
    {
        await Seed(1);
        await Seed(2);
        var next = Next(await GetJson($"{Fetch}?page[size]=1"))!;

        await AssertProblem(
            await Get(next, OtherClientId, OtherSecret),
            HttpStatusCode.BadRequest,
            "invalid_cursor"
        );
    }

    [Fact]
    public async Task Fetch_WithoutCredentials_Is401()
    {
        var response = await _client.GetAsync(Fetch, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task UnknownV2Route_IsAProblem()
    {
        await AssertProblem(await Get("/v2/accreditations"), HttpStatusCode.NotFound, "not_found");
    }
}
