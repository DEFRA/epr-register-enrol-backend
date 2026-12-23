using System.Net;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.Test.Auth;
using EprRegisterEnrolBackend.Test.TestSupport;
using EprRegisterEnrolBackend.Test.Utils.Logging;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static EprRegisterEnrolBackend.Test.TestSupport.ProblemAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationApi;

// Drives the accreditation API the way a service client does: through the real host and auth
// pipeline (outside Development, where the other schemes' bypasses would otherwise hide a
// missing gate), with signed requests, against a real ephemeral Mongo. The class shares one host
// and one database (a host per test starts the app's startup work against the shared mongod over
// and over), and every test starts from the database as the host's startup left it.
public class AccreditationApiEndpointTests
    : IClassFixture<AccreditationApiEndpointTests.Fixture>,
        IAsyncLifetime
{
    private const string ReExClientId = "epr-backend";
    private const string ReExSecret = "reex-integration-secret";
    private const string OtherClientId = "another-consumer";
    private const string OtherSecret = "another-integration-secret";
    private const string ManagementBeClientId = "epr-register-enrol-management-be";
    private const string ManagementBeSecret = "integration-management-be-secret";

    private const int Org = 500027;
    private const string Registration = "R27EX5000270012AL";
    private const string AccreditationPath =
        "/v1/organisations/500027/registrations/R27EX5000270012AL/accreditations/2027";
    private const string RegistrationPath =
        "/v1/organisations/500027/registrations/R27EX5000270012AL";

    private readonly Fixture _fixture;

    public AccreditationApiEndpointTests(Fixture fixture) => _fixture = fixture;

    private EphemeralMongoTestFactory _factory => _fixture.Factory;

    private HttpClient _client => _fixture.Client;

    public ValueTask InitializeAsync() => new(_fixture.Snapshot.RestoreAsync());

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public sealed class Fixture : IAsyncLifetime
    {
        private readonly MongoIntegrationFixture _mongo;

        public Fixture(MongoIntegrationFixture mongo) => _mongo = mongo;

        public EphemeralMongoTestFactory Factory { get; private set; } = null!;

        public HttpClient Client { get; private set; } = null!;

        public DatabaseSnapshot Snapshot { get; private set; } = null!;

        public async ValueTask InitializeAsync()
        {
            Factory = new EphemeralMongoTestFactory(
                _mongo,
                "accreditation_api",
                Environments.Production,
                new Dictionary<string, string?>
                {
                    ["ServiceClients:Clients:0:Name"] = "reex",
                    ["ServiceClients:Clients:0:ClientId"] = ReExClientId,
                    ["ServiceClients:Clients:1:Name"] = "other",
                    ["ServiceClients:Clients:1:ClientId"] = OtherClientId,
                    ["AUTH_SHARED_SECRET:REEX"] = ReExSecret,
                    ["AUTH_SHARED_SECRET:OTHER"] = OtherSecret,
                    ["AUTH_SHARED_SECRET:MANAGEMENT_BE"] = ManagementBeSecret,
                    ["AUTH_SHARED_SECRET:FRONTEND"] = "integration-frontend-secret",
                    ["CaseWorking:UseStub"] = "true",
                }
            );
            Client = Factory.CreateClient();
            Snapshot = await DatabaseSnapshot.CaptureAsync(Factory, Factory.DatabaseName);
        }

        // Disposing the factory drops its database.
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AccreditationApplicationModel> Seed(
        int year = 2027,
        ApplicationStatus status = ApplicationStatus.Approved,
        string? accreditation = "A27EX5000270012AL",
        string registration = Registration,
        int orgId = Org,
        Action<AccreditationApplicationModel>? configure = null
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
            RegistrationReference = registration,
            AccreditationReference = accreditation,
            IsExporter = true,
            WasteProcessingType = "exporter",
            Nation = Nation.England,
            OverseasSites = new AccreditationApplicationOverseasSites
            {
                Sites =
                [
                    Site(1, "001", selected: true, validFrom: "2026-03-14T00:00:00.000Z"),
                    Site(2, "002", selected: true, validFrom: null),
                    Site(3, "003", selected: false, validFrom: null),
                ],
            },
        };
        configure?.Invoke(application);
        var created = await _factory
            .Services.GetRequiredService<IAccreditationApplicationPersistence>()
            .CreateAsync(application);
        created.Should().NotBeNull();
        return created!;
    }

    private static OverseasSiteModel Site(int id, string orsId, bool selected, string? validFrom) =>
        new()
        {
            SiteId = id,
            OrsId = orsId,
            SiteName = $"Site {orsId}",
            AddressLine1 = $"{id} Hafenstrasse",
            TownOrCity = "Hamburg",
            Country = "Germany",
            Selected = selected,
            ValidFrom = validFrom,
        };

    private Task<HttpResponseMessage> Get(
        string path,
        string clientId = ReExClientId,
        string secret = ReExSecret
    ) => _client.SendAsync(ServiceClientSigner.Request(HttpMethod.Get, path, clientId, secret), Ct);

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();


    // ---- GET accreditation by year ----

    [Fact]
    public async Task GrantedAccreditation_IsServed()
    {
        await Seed();

        var response = await Get(AccreditationPath);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        var body = await Json(response);
        body.GetProperty("organisationNumber").GetInt32().Should().Be(Org);
        body.GetProperty("accreditationNumber").GetString().Should().Be("A27EX5000270012AL");
        body.GetProperty("registrationNumber").GetString().Should().Be(Registration);
        body.GetProperty("accreditationYear").GetInt32().Should().Be(2027);
        body.TryGetProperty("status", out _).Should().BeFalse();
        body.GetProperty("latestStatus").GetProperty("status").GetString().Should().Be("approved");
        body.GetProperty("material").GetString().Should().Be("Aluminium");
        body.GetProperty("wasteProcessingType").GetString().Should().Be("exporter");
        body.GetProperty("signatories").GetArrayLength().Should().Be(0);
        var history = body.GetProperty("statusHistory").EnumerateArray().Single();
        history.GetProperty("status").GetString().Should().Be("approved");
        history.GetProperty("effectiveFromDate").GetString().Should().MatchRegex(@"^\d{4}-\d{2}-\d{2}$");
        history.GetProperty("effectiveToDate").ValueKind.Should().Be(JsonValueKind.Null);
        history.TryGetProperty("effectiveDate", out _).Should().BeFalse();
        history.GetProperty("recordedAt").GetDateTime().Should().BeAfter(DateTime.MinValue);
        body.GetProperty("tonnageBandHistory").GetArrayLength().Should().Be(0);
        body.GetProperty("overseasSites").GetArrayLength().Should().Be(2);
        body.TryGetProperty("accreditationReference", out _).Should().BeFalse();
        body.TryGetProperty("businessPlan", out _).Should().BeFalse();
        body.TryGetProperty("prnIssuance", out _).Should().BeFalse();
    }

    // RA-647: one request returns the complete accreditation.
    [Fact]
    public async Task Exporter_IsServedWithItsAccreditedOverseasSites_InOrsIdOrder()
    {
        await Seed(
            configure: a =>
            {
                a.OverseasSites!.Sites.Reverse();
                a.OverseasSites.Sites[^1].InterimSites = [Interim(11, removed: false)];
            }
        );

        var body = await Json(await Get(AccreditationPath));

        var sites = body.GetProperty("overseasSites").EnumerateArray().ToList();
        sites.Select(s => s.GetProperty("orsId").GetString()).Should().Equal("001", "002");
        sites[0].TryGetProperty("status", out _).Should().BeFalse();
        sites[0].GetProperty("latestStatus").GetProperty("status").GetString().Should().Be("approved");
        sites[0].GetProperty("statusHistory").GetArrayLength().Should().Be(1);
        sites[0].GetProperty("interimSites").EnumerateArray()
            .Select(i => i.GetProperty("siteId").GetInt32()).Should().Equal(11);
        sites.Select(s => s.GetProperty("orsId").GetString()).Should().NotContain("003");
    }

    [Fact]
    public async Task Reprocessor_IsServedWithoutOverseasSites()
    {
        await Seed(
            configure: a =>
            {
                a.IsExporter = false;
                a.WasteProcessingType = "reprocessor";
                a.OverseasSites = null;
            }
        );

        var body = await Json(await Get(AccreditationPath));

        body.GetProperty("wasteProcessingType").GetString().Should().Be("reprocessor");
        body.TryGetProperty("overseasSites", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Accreditation_ServesWithdrawnInterimSites_WithTheirStatus()
    {
        await Seed(
            configure: a =>
                a.OverseasSites!.Sites[0].InterimSites =
                [
                    Interim(11, removed: false),
                    Interim(12, removed: true),
                ]
        );

        var body = await Json(await Get(AccreditationPath));

        var interims = body.GetProperty("overseasSites")[0].GetProperty("interimSites")
            .EnumerateArray().ToList();
        interims.Select(i => i.GetProperty("latestStatus").GetProperty("status").GetString())
            .Should().Equal("approved", "withdrawn");
    }

    // RA-781: includeWithdrawn is gone. A client that still sends it gets the same answer.
    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("maybe")]
    public async Task Accreditation_IgnoresIncludeWithdrawn(string value)
    {
        await Seed(
            configure: a =>
                a.OverseasSites!.Sites[0].InterimSites =
                [
                    Interim(11, removed: false),
                    Interim(12, removed: true),
                ]
        );

        var response = await Get($"{AccreditationPath}?includeWithdrawn={value}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(response)).GetProperty("overseasSites")[0].GetProperty("interimSites")
            .GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task OtherClients_ReadTheSameData()
    {
        await Seed();

        var response = await Get(AccreditationPath, OtherClientId, OtherSecret);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task OnlyTheRequestedYear_IsServed()
    {
        await Seed(year: 2027, accreditation: "A27");
        await Seed(year: 2028, accreditation: "A28");

        var body = await Json(
            await Get($"/v1/organisations/{Org}/registrations/{Registration}/accreditations/2028")
        );

        body.GetProperty("accreditationNumber").GetString().Should().Be("A28");
        body.GetProperty("accreditationYear").GetInt32().Should().Be(2028);
    }

    [Theory]
    [InlineData(500099, Registration, 2027)] // another organisation
    [InlineData(Org, "R27OTHER", 2027)] // another registration
    [InlineData(Org, Registration, 2028)] // another year
    [InlineData(Org, Registration, 2026)] // before the first served year
    public async Task NoGrantedAccreditation_Is404(int org, string registration, int year)
    {
        await Seed();

        var response = await Get(
            $"/v1/organisations/{org}/registrations/{registration}/accreditations/{year}"
        );

        await AssertProblem(response, HttpStatusCode.NotFound, "accreditation_not_found");
    }

    [Fact]
    public async Task OrganisationRegistrationAndYear_AreNamedInTheNotFoundDetail()
    {
        var response = await Get(AccreditationPath);

        var detail = (await Json(response)).GetProperty("detail").GetString();
        detail.Should().Contain($"{Org}").And.Contain(Registration).And.Contain("2027");
    }

    [Fact]
    public async Task Year_BeforeTheFirstServedYear_IsNotServed_EvenIfGranted()
    {
        await Seed(year: 2026, accreditation: "A26");

        var response = await Get(
            $"/v1/organisations/{Org}/registrations/{Registration}/accreditations/2026"
        );

        await AssertProblem(response, HttpStatusCode.NotFound, "accreditation_not_found");
    }

    [Theory]
    [InlineData(ApplicationStatus.Saved)]
    [InlineData(ApplicationStatus.Started)]
    [InlineData(ApplicationStatus.Submitted)]
    [InlineData(ApplicationStatus.DulyMade)]
    [InlineData(ApplicationStatus.Queried)]
    [InlineData(ApplicationStatus.Updated)]
    [InlineData(ApplicationStatus.AwaitingDecision)]
    [InlineData(ApplicationStatus.Rejected)]
    [InlineData(ApplicationStatus.Withdrawn)]
    public async Task ApplicationNotGranted_IsNotServed(ApplicationStatus status)
    {
        await Seed(status: status);

        var response = await Get(AccreditationPath);

        await AssertProblem(response, HttpStatusCode.NotFound, "accreditation_not_found");
    }

    [Fact]
    public async Task ApprovedApplication_WithNoAccreditationNumber_IsNotServed()
    {
        await Seed(accreditation: null);

        var response = await Get(AccreditationPath);

        await AssertProblem(response, HttpStatusCode.NotFound, "accreditation_not_found");
    }

    [Fact]
    public async Task TwoGrantedApplications_ServeTheMostRecentlyEdited()
    {
        await Seed(
            accreditation: "A27-OLDER",
            configure: a => a.DateLastEdited = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        );
        await Seed(
            accreditation: "A27-NEWER",
            configure: a => a.DateLastEdited = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc)
        );

        var body = await Json(await Get(AccreditationPath));

        body.GetProperty("accreditationNumber").GetString().Should().Be("A27-NEWER");
    }

    [Theory]
    [InlineData("abc", "R1", "2027", "invalid_organisation_number")]
    [InlineData("-5", "R1", "2027", "invalid_organisation_number")]
    [InlineData("99999999999", "R1", "2027", "invalid_organisation_number")]
    [InlineData("500027", "bad%20number", "2027", "invalid_registration_number")]
    [InlineData("500027", "R1", "27", "invalid_year")]
    [InlineData("500027", "R1", "twenty", "invalid_year")]
    [InlineData("500027", "R1", "20277", "invalid_year")]
    public async Task InvalidPath_Is400(string org, string registration, string year, string code)
    {
        var response = await Get(
            $"/v1/organisations/{org}/registrations/{registration}/accreditations/{year}"
        );

        await AssertProblem(response, HttpStatusCode.BadRequest, code);
    }

    // ---- GET overseas sites ----

    [Fact]
    public async Task OverseasSites_AreListed_OnlyThoseIncludedInTheAccreditation()
    {
        await Seed();

        var body = await Json(await Get($"{AccreditationPath}/overseas-sites"));

        body.GetProperty("pageNumber").GetInt32().Should().Be(1);
        body.GetProperty("limit").GetInt32().Should().Be(20);
        body.GetProperty("totalItems").GetInt32().Should().Be(2);
        var items = body.GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("orsId").GetString()).Should().Equal("001", "002");
        items[0].GetProperty("latestStatus").GetProperty("status").GetString().Should().Be("approved");
        // Approved in March 2026, before the 2027 accreditation year: it applies from 1 January 2027.
        items[0].GetProperty("statusHistory").EnumerateArray().Single()
            .GetProperty("effectiveFromDate").GetString().Should().Be("2027-01-01");
        items[0].GetProperty("interimSites").GetArrayLength().Should().Be(0);
        foreach (var item in items)
            item.TryGetProperty("validFrom", out _).Should().BeFalse();
        foreach (var item in items)
        {
            item.TryGetProperty("selected", out _).Should().BeFalse();
            item.TryGetProperty("interimSiteIds", out _).Should().BeFalse();
            item.TryGetProperty("isNewSite", out _).Should().BeFalse();
            item.TryGetProperty("code1", out _).Should().BeFalse();
        }
    }

    [Fact]
    public async Task OverseasSites_ServeEveryInterimSiteInline_WithdrawnOnesToo()
    {
        await Seed(
            configure: a =>
                a.OverseasSites!.Sites[0].InterimSites =
                [
                    Interim(11, removed: false),
                    Interim(12, removed: true),
                ]
        );

        var all = await Json(await Get($"{AccreditationPath}/overseas-sites/001"));

        var interims = all.GetProperty("interimSites").EnumerateArray().ToList();
        interims.Select(i => i.GetProperty("siteId").GetInt32()).Should().Equal(11, 12);
        interims[0].GetProperty("siteNumber").GetString().Should().Be("011");
        interims[0].GetProperty("address").GetProperty("line1").GetString().Should().Be("Line 1");
        interims[0].GetProperty("contact").GetProperty("email").GetString().Should().Be("e@example.com");
        interims.ForEach(i => i.TryGetProperty("removedAt", out _).Should().BeFalse());
        interims.Select(i => i.GetProperty("latestStatus").GetProperty("status").GetString())
            .Should().Equal("approved", "withdrawn");
        interims.ForEach(i =>
            i.GetProperty("latestStatus").GetRawText()
                .Should().Be(i.GetProperty("statusHistory").EnumerateArray().Last().GetRawText())
        );
    }

    [Fact]
    public async Task OverseasSites_ListServesWithdrawnInterimSites()
    {
        await Seed(configure: a => a.OverseasSites!.Sites[1].InterimSites = [Interim(21, removed: true)]);

        var list = await Json(await Get($"{AccreditationPath}/overseas-sites"));

        list.GetProperty("items")[1].GetProperty("interimSites").GetArrayLength().Should().Be(1);
    }

    private static InterimSiteModel Interim(int id, bool removed) =>
        new()
        {
            SiteId = id,
            SiteNumber = id.ToString("000"),
            Country = "Germany",
            SiteName = $"Interim {id}",
            AddressLine1 = "Line 1",
            TownOrCity = "Town",
            ContactName = "n",
            ContactEmail = "e@example.com",
            ContactPhone = "1",
            RemovedAt = removed ? DateTime.UtcNow : null,
        };

    [Fact]
    public async Task OverseasSites_ArePaged()
    {
        await Seed();

        var body = await Json(
            await Get($"{AccreditationPath}/overseas-sites?pageNumber=2&limit=1")
        );

        body.GetProperty("pageNumber").GetInt32().Should().Be(2);
        body.GetProperty("limit").GetInt32().Should().Be(1);
        body.GetProperty("totalItems").GetInt32().Should().Be(2);
        body.GetProperty("items")
            .EnumerateArray()
            .Select(i => i.GetProperty("orsId").GetString())
            .Should()
            .Equal("002");
    }

    [Theory]
    [InlineData("pageNumber=0", "invalid_paging")]
    [InlineData("pageNumber=x", "invalid_paging")]
    [InlineData("limit=0", "invalid_paging")]
    [InlineData("limit=101", "invalid_paging")]
    public async Task OverseasSites_InvalidQuery_Is400(string query, string code)
    {
        await Seed();

        var response = await Get($"{AccreditationPath}/overseas-sites?{query}");

        await AssertProblem(response, HttpStatusCode.BadRequest, code);
    }

    [Fact]
    public async Task OverseasSites_OfAnUnknownAccreditation_Is404()
    {
        var response = await Get($"{AccreditationPath}/overseas-sites");

        await AssertProblem(response, HttpStatusCode.NotFound, "accreditation_not_found");
    }

    [Fact]
    public async Task OverseasSite_IsServedByItsOrsId()
    {
        await Seed();

        var response = await Get($"{AccreditationPath}/overseas-sites/002");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Json(response);
        body.GetProperty("orsId").GetString().Should().Be("002");
        body.GetProperty("siteName").GetString().Should().Be("Site 002");
    }

    [Theory]
    [InlineData("999")] // unknown
    [InlineData("003")] // registered, but not included in the accreditation
    public async Task OverseasSite_NotOnTheAccreditation_Is404(string orsId)
    {
        await Seed();

        var response = await Get($"{AccreditationPath}/overseas-sites/{orsId}");

        await AssertProblem(response, HttpStatusCode.NotFound, "overseas_site_not_found");
    }

    [Fact]
    public async Task OverseasSite_IgnoresIncludeWithdrawn()
    {
        await Seed();

        var response = await Get($"{AccreditationPath}/overseas-sites/001?includeWithdrawn=maybe");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("abcd")]
    [InlineData("0001")]
    public async Task OverseasSite_WithABadOrsId_Is400(string orsId)
    {
        await Seed();

        var response = await Get($"{AccreditationPath}/overseas-sites/{orsId}");

        await AssertProblem(response, HttpStatusCode.BadRequest, "invalid_ors_id");
    }

    // ---- RA-809: statusTimeline beside every statusHistory ----

    [Theory]
    [InlineData("/v1/accreditations", 1 + 2 + 1)]
    [InlineData(AccreditationPath, 1 + 2 + 1)]
    [InlineData(AccreditationPath + "/overseas-sites", 2 + 1)]
    [InlineData(AccreditationPath + "/overseas-sites/001", 1 + 1)]
    public async Task EveryRecordWithAStatusHistory_AlsoHasAStatusTimeline(
        string path,
        int expectedRecords
    )
    {
        // Site 001 has an interim site that is withdrawn, so its history has two entries on one day.
        await Seed(
            configure: a =>
                a.OverseasSites!.Sites[0].InterimSites = [Interim(11, removed: true)]
        );

        var records = RecordsWithAHistory(await Json(await Get(path))).ToList();

        records.Should().HaveCount(expectedRecords);
        foreach (var record in records)
        {
            var timeline = record.GetProperty("statusTimeline").EnumerateArray().ToList();
            timeline.Should().NotBeEmpty();
            timeline[^1].GetProperty("effectiveToDate").ValueKind.Should().Be(JsonValueKind.Null);
            timeline[^1]
                .GetProperty("status")
                .GetString()
                .Should()
                .Be(record.GetProperty("latestStatus").GetProperty("status").GetString());
            timeline[^1]
                .EnumerateObject()
                .Select(property => property.Name)
                .Should()
                .BeEquivalentTo("status", "effectiveFromDate", "effectiveToDate");
        }
    }

    [Fact]
    public async Task Search_GivesEachAccreditationTheStatusHistoryAndTimelineOfTheSingleAccreditation()
    {
        await Seed();

        var item = (await Json(await Get("/v1/accreditations")))
            .GetProperty("items")
            .EnumerateArray()
            .Single();
        var single = await Json(await Get(AccreditationPath));

        item.GetProperty("statusTimeline")
            .GetRawText()
            .Should()
            .Be(single.GetProperty("statusTimeline").GetRawText());
        item.GetProperty("statusTimeline")
            .EnumerateArray()
            .Last()
            .GetProperty("status")
            .GetString()
            .Should()
            .Be(item.GetProperty("latestStatus").GetProperty("status").GetString());
        item.GetProperty("statusHistory")
            .GetRawText()
            .Should()
            .Be(single.GetProperty("statusHistory").GetRawText());
    }

    private static IEnumerable<JsonElement> RecordsWithAHistory(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            return element.EnumerateArray().SelectMany(RecordsWithAHistory);
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var nested = element.EnumerateObject().SelectMany(p => RecordsWithAHistory(p.Value));
        return element.TryGetProperty("statusHistory", out _) ? nested.Prepend(element) : nested;
    }

    // ---- GET registration ----

    [Fact]
    public async Task Registration_ServesEveryApplication_WhateverItsStatus()
    {
        await Seed(year: 2029, status: ApplicationStatus.Saved, accreditation: null);
        await Seed();
        await Seed(year: 2028, status: ApplicationStatus.Rejected, accreditation: null);

        var response = await Get(RegistrationPath);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Json(response);
        body.GetProperty("organisationNumber").GetInt32().Should().Be(Org);
        body.GetProperty("registrationNumber").GetString().Should().Be(Registration);
        var applications = body.GetProperty("applications").EnumerateArray().ToList();
        applications.Select(a => a.GetProperty("year").GetInt32()).Should().Equal(2027, 2028, 2029);
        applications
            .Select(a => a.GetProperty("applicationStatus").GetString())
            .Should()
            .Equal("Approved", "Rejected", "Saved");
        applications[0].GetProperty("accreditationNumber").GetString().Should().Be("A27EX5000270012AL");
        applications[1].TryGetProperty("accreditationNumber", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Registration_LeavesOutApplicationsBeforeTheFirstAccreditationYear()
    {
        await Seed(year: 2026, accreditation: "A26EX5000270012AL");
        await Seed();

        var body = await Json(await Get(RegistrationPath));

        body.GetProperty("applications")
            .EnumerateArray()
            .Select(a => a.GetProperty("year").GetInt32())
            .Should()
            .Equal(2027);
    }

    [Fact]
    public async Task Registration_WithApplicationsOnlyBeforeTheFirstAccreditationYear_Is404()
    {
        await Seed(year: 2026, accreditation: "A26EX5000270012AL");

        var response = await Get(RegistrationPath);

        await AssertProblem(response, HttpStatusCode.NotFound, "registration_not_found");
    }

    [Fact]
    public async Task Registration_ServesEachApplicationsReference_OnceItHasOne()
    {
        await Seed(configure: a => a.ApplicationReference = "ACC-500027-0012");
        await Seed(year: 2028, status: ApplicationStatus.Saved, accreditation: null);

        var applications = (await Json(await Get(RegistrationPath)))
            .GetProperty("applications")
            .EnumerateArray()
            .ToList();

        applications[0].GetProperty("applicationReference").GetString().Should().Be("ACC-500027-0012");
        applications[1].TryGetProperty("applicationReference", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Registration_ServesWhenEachApplicationWasCreated()
    {
        await Seed(
            configure: a => a.CreatedAt = new DateTime(2026, 8, 14, 9, 30, 0, DateTimeKind.Utc)
        );
        await Seed(
            year: 2028,
            status: ApplicationStatus.Saved,
            accreditation: null,
            configure: a => a.CreatedAt = new DateTime(2027, 9, 2, 16, 5, 0, DateTimeKind.Utc)
        );

        var applications = (await Json(await Get(RegistrationPath)))
            .GetProperty("applications")
            .EnumerateArray()
            .ToList();

        applications
            .Select(a => a.GetProperty("createdAt").GetString())
            .Should()
            .Equal("2026-08-14T09:30:00Z", "2027-09-02T16:05:00Z");
    }

    [Fact]
    public async Task Registration_ServesEverySite_SelectedOrNot_InOrsIdOrder()
    {
        await Seed(
            configure: a =>
            {
                a.OverseasSites!.Sites.Reverse();
                a.OverseasSites.Sites.Add(Site(4, "004", selected: true, validFrom: null));
                a.OverseasSites.Sites[^1].OrsId = null;
            }
        );

        var body = await Json(await Get(RegistrationPath));

        var sites = body.GetProperty("applications")[0].GetProperty("overseasSites").EnumerateArray().ToList();
        sites.Select(s => s.GetProperty("siteId").GetInt32()).Should().Equal(4, 1, 2, 3);
        sites[0].GetProperty("orsId").ValueKind.Should().Be(JsonValueKind.Null);
        sites[1].GetProperty("orsId").GetString().Should().Be("001");
        sites.Select(s => s.GetProperty("selected").GetBoolean()).Should().Equal(true, true, true, false);
    }

    [Fact]
    public async Task Registration_OfAReprocessor_HasNoOverseasSites()
    {
        await Seed(
            configure: a =>
            {
                a.IsExporter = false;
                a.WasteProcessingType = "reprocessor";
                a.OverseasSites = null;
            }
        );

        var body = await Json(await Get(RegistrationPath));

        body.GetProperty("applications")[0].GetProperty("overseasSites").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Registration_ServesOnlyThatOrganisationsRegistration()
    {
        await Seed();
        await Seed(registration: "R27EX5000270099AL");
        await Seed(orgId: 500099, accreditation: "A27EX5000990012AL");

        var body = await Json(await Get(RegistrationPath));

        body.GetProperty("applications").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Registration_WithNoApplications_Is404()
    {
        await Seed(registration: "R27EX5000270099AL");

        var response = await Get(RegistrationPath);

        await AssertProblem(response, HttpStatusCode.NotFound, "registration_not_found");
        var detail = (await Json(response)).GetProperty("detail").GetString();
        detail.Should().Contain($"{Org}").And.Contain(Registration);
    }

    [Theory]
    [InlineData("/v1/organisations/abc/registrations/R27EX5000270012AL", "invalid_organisation_number")]
    [InlineData("/v1/organisations/500027/registrations/R27EX!", "invalid_registration_number")]
    public async Task Registration_InvalidPath_Is400(string path, string code)
    {
        var response = await Get(path);

        await AssertProblem(response, HttpStatusCode.BadRequest, code);
    }

    // ---- search ----

    [Fact]
    public async Task Search_ReturnsSummaries_AcrossOrganisations()
    {
        await Seed(
            accreditation: "A27EX5000270012AL",
            configure: a =>
            {
                a.Prns.PlannedTonnageBand = PlannedTonnageBand.UpTo5000;
            }
        );
        await Seed(
            accreditation: "A27ER5000280012GR",
            registration: "R27ER5000280012GR",
            orgId: 500028,
            configure: a =>
            {
                a.MaterialType = MaterialType.Glass;
                a.GlassRecyclingProcess = GlassRecyclingProcess.Remelt;
                a.IsExporter = false;
                a.WasteProcessingType = "reprocessor";
            }
        );

        var response = await Get("/v1/accreditations");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Json(response);
        body.GetProperty("pageNumber").GetInt32().Should().Be(1);
        body.GetProperty("limit").GetInt32().Should().Be(20);
        body.GetProperty("totalItems").GetInt32().Should().Be(2);
        var items = body.GetProperty("items").EnumerateArray().ToList();
        items
            .Select(i => i.GetProperty("accreditationNumber").GetString())
            .Should()
            .Equal("A27ER5000280012GR", "A27EX5000270012AL");

        var exporter = items[1];
        exporter.GetProperty("organisationNumber").GetInt32().Should().Be(Org);
        exporter.GetProperty("registrationNumber").GetString().Should().Be(Registration);
        exporter.GetProperty("accreditationYear").GetInt32().Should().Be(2027);
        exporter.GetProperty("material").GetString().Should().Be("Aluminium");
        exporter.GetProperty("wasteProcessingType").GetString().Should().Be("exporter");
        exporter.GetProperty("latestStatus").GetProperty("status").GetString().Should().Be("approved");
        exporter.GetProperty("tonnageBand").GetString().Should().Be("up_to_5000");
        exporter.TryGetProperty("glassRecyclingProcess", out _).Should().BeFalse();

        var glass = items[0];
        glass.GetProperty("organisationNumber").GetInt32().Should().Be(500028);
        glass.GetProperty("glassRecyclingProcess").GetString().Should().Be("glass_re_melt");
        glass.GetProperty("wasteProcessingType").GetString().Should().Be("reprocessor");
        glass.TryGetProperty("tonnageBand", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Search_DoesNotExposeTonnageBandHistoryOrPersonalData()
    {
        await Seed();

        var item = (await Json(await Get("/v1/accreditations")))
            .GetProperty("items")
            .EnumerateArray()
            .Single();

        item.TryGetProperty("signatories", out _).Should().BeFalse();
        item.TryGetProperty("tonnageBandHistory", out _).Should().BeFalse();
        item.TryGetProperty("businessPlan", out _).Should().BeFalse();
    }

    // ---- RA-802: overseas sites on each search item ----

    private async Task<JsonElement> SingleSites(string registration, string accreditation) =>
        (
            await Json(
                await Get(
                    $"/v1/organisations/{Org}/registrations/{registration}/accreditations/2027"
                )
            )
        ).GetProperty("overseasSites");

    [Theory]
    [InlineData("/v1/accreditations")]
    [InlineData("/v1/accreditations?organisationNumber=500027")]
    public async Task Search_ExporterItem_CarriesTheSameOverseasSitesAsTheSingleAccreditation(
        string url
    )
    {
        await Seed(
            configure: a =>
            {
                a.OverseasSites!.Sites.Reverse();
                a.OverseasSites.Sites[^1].InterimSites =
                [
                    Interim(11, removed: false),
                    Interim(12, removed: true),
                ];
            }
        );

        var item = (await Json(await Get(url))).GetProperty("items").EnumerateArray().Single();
        var single = await SingleSites(Registration, "A27EX5000270012AL");

        var sites = item.GetProperty("overseasSites");
        sites.GetRawText().Should().Be(single.GetRawText());
        sites
            .EnumerateArray()
            .Select(s => s.GetProperty("orsId").GetString())
            .Should()
            .Equal("001", "002");
        sites[0]
            .GetProperty("interimSites")
            .EnumerateArray()
            .Select(i => i.GetProperty("siteId").GetInt32())
            .Should()
            .Equal(11, 12);
        sites[0].GetProperty("statusHistory").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Search_ExporterWithNoSelectedSites_HasAnEmptyOverseasSites()
    {
        await Seed(configure: a => a.OverseasSites!.Sites.ForEach(s => s.Selected = false));

        var item = (await Json(await Get("/v1/accreditations")))
            .GetProperty("items")
            .EnumerateArray()
            .Single();

        item.GetProperty("overseasSites").ValueKind.Should().Be(JsonValueKind.Array);
        item.GetProperty("overseasSites").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Search_ReprocessorItem_HasNoOverseasSitesProperty()
    {
        await Seed(
            configure: a =>
            {
                a.IsExporter = false;
                a.WasteProcessingType = "reprocessor";
                a.OverseasSites = null;
            }
        );

        var item = (await Json(await Get("/v1/accreditations")))
            .GetProperty("items")
            .EnumerateArray()
            .Single();

        item.TryGetProperty("overseasSites", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Search_CarriesOverseasSites_OnEveryPage()
    {
        await Seed(accreditation: "A27EX5000270011AL", registration: "R27EX5000270011AL");
        await Seed(accreditation: "A27EX5000270012AL", registration: "R27EX5000270012AL");
        await Seed(accreditation: "A27EX5000270013AL", registration: "R27EX5000270013AL");

        foreach (var page in new[] { 1, 2 })
        {
            var items = (await Json(await Get($"/v1/accreditations?pageNumber={page}&limit=2")))
                .GetProperty("items")
                .EnumerateArray()
                .ToList();

            items.Should().NotBeEmpty();
            foreach (var item in items)
            {
                item.GetProperty("overseasSites").GetArrayLength().Should().Be(2);
            }
        }
    }

    [Fact]
    public async Task Search_PageOf100_WithExportersAndReprocessors_IsServedWithTheirSites()
    {
        for (var i = 0; i < 100; i++)
        {
            var exporter = i % 4 != 0;
            await Seed(
                accreditation: $"A27EX50002700{i:000}AL",
                registration: $"R27EX50002700{i:000}AL",
                configure: a =>
                {
                    if (!exporter)
                    {
                        a.IsExporter = false;
                        a.WasteProcessingType = "reprocessor";
                        a.OverseasSites = null;
                    }
                }
            );
        }

        var response = await Get("/v1/accreditations?limit=100");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = (await Json(response)).GetProperty("items").EnumerateArray().ToList();
        items.Should().HaveCount(100);
        items
            .Where(i => i.GetProperty("wasteProcessingType").GetString() == "exporter")
            .Should()
            .OnlyContain(i => i.GetProperty("overseasSites").GetArrayLength() == 2);
        foreach (
            var reprocessor in items.Where(i =>
                i.GetProperty("wasteProcessingType").GetString() == "reprocessor"
            )
        )
        {
            reprocessor.TryGetProperty("overseasSites", out _).Should().BeFalse();
        }
    }

    // RA-802 AC6: a page of 100 exporters with realistic weight - 10 selected sites each, each with 3
    // interim sites (one withdrawn, so it carries a longer status history) - is served well inside the
    // service-client query timeout (5 seconds by default), and does not become a 503 query_timeout. Measured locally on 2026-11-24 (legacy source, ephemeral Mongo):
    // about 0.6 s and 2 MB for the page.
    [Fact]
    public async Task Search_PageOf100HeavyExporters_IsServedWithinTheQueryTimeout()
    {
        for (var i = 0; i < 100; i++)
        {
            await Seed(
                accreditation: $"A27EX50002700{i:000}AL",
                registration: $"R27EX50002700{i:000}AL",
                configure: a =>
                    a.OverseasSites = new AccreditationApplicationOverseasSites
                    {
                        Sites =
                        [
                            .. Enumerable
                                .Range(1, 10)
                                .Select(n =>
                                {
                                    var site = Site(n, n.ToString("000"), selected: true, validFrom: null);
                                    site.InterimSites =
                                    [
                                        Interim(n * 10 + 1, removed: false),
                                        Interim(n * 10 + 2, removed: false),
                                        Interim(n * 10 + 3, removed: true),
                                    ];
                                    return site;
                                }),
                        ],
                    }
            );
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var response = await Get("/v1/accreditations?limit=100");
        var text = await response.Content.ReadAsStringAsync(Ct);
        stopwatch.Stop();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = JsonDocument.Parse(text).RootElement.GetProperty("items").EnumerateArray().ToList();
        items.Should().HaveCount(100);
        items.Should().OnlyContain(i => i.GetProperty("overseasSites").GetArrayLength() == 10);
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    // RA-820: search takes pages of up to 500; the overseas sites list stays at 100.
    [Theory]
    [InlineData("", 20)]
    [InlineData("?limit=101", 101)]
    [InlineData("?limit=500", 500)]
    public async Task Search_TakesALimitUpTo500_AndStillDefaultsTo20(string query, int limit)
    {
        await Seed();

        var response = await Get($"/v1/accreditations{query}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(response)).GetProperty("limit").GetInt32().Should().Be(limit);
    }

    [Fact]
    public async Task Search_PagesPast100_HoldEveryAccreditationOnce()
    {
        for (var i = 0; i < 501; i++)
        {
            await Seed(
                accreditation: $"A27EX50002700{i:000}AL",
                registration: $"R27EX50002700{i:000}AL"
            );
        }

        var first = await Json(await Get("/v1/accreditations?limit=500"));
        var second = await Json(await Get("/v1/accreditations?limit=500&pageNumber=2"));

        first.GetProperty("totalItems").GetInt32().Should().Be(501);
        first.GetProperty("items").GetArrayLength().Should().Be(500);
        second.GetProperty("items").GetArrayLength().Should().Be(1);
        first
            .GetProperty("items")
            .EnumerateArray()
            .Concat(second.GetProperty("items").EnumerateArray())
            .Select(item => item.GetProperty("accreditationNumber").GetString())
            .Should()
            .OnlyHaveUniqueItems()
            .And.BeInAscendingOrder(StringComparer.Ordinal);
    }

    [Fact]
    public async Task Search_ReturnsEveryFieldItReturnedBeforeAlongsideTheSites()
    {
        await Seed(configure: a => a.Prns.PlannedTonnageBand = PlannedTonnageBand.UpTo5000);

        var item = (await Json(await Get("/v1/accreditations")))
            .GetProperty("items")
            .EnumerateArray()
            .Single();

        item.EnumerateObject()
            .Select(p => p.Name)
            .Should()
            .BeEquivalentTo(
                "organisationNumber",
                "registrationNumber",
                "accreditationNumber",
                "accreditationYear",
                "material",
                "wasteProcessingType",
                "latestStatus",
                "tonnageBand",
                "statusHistory",
                "statusTimeline",
                "overseasSites"
            );
    }

    [Fact]
    public async Task Search_FiltersByYear()
    {
        await Seed(year: 2027, accreditation: "A27EX5000270012AL");
        await Seed(year: 2028, accreditation: "A28EX5000270012AL");

        var body = await Json(await Get("/v1/accreditations?year=2028"));

        body.GetProperty("totalItems").GetInt32().Should().Be(1);
        body.GetProperty("items")
            .EnumerateArray()
            .Select(i => i.GetProperty("accreditationNumber").GetString())
            .Should()
            .Equal("A28EX5000270012AL");
    }

    [Fact]
    public async Task Search_FiltersByOrganisationNumber()
    {
        await Seed(orgId: 500027, accreditation: "A27EX5000270012AL");
        await Seed(orgId: 500028, accreditation: "A27EX5000280012AL");

        var body = await Json(await Get("/v1/accreditations?organisationNumber=500028"));

        body.GetProperty("totalItems").GetInt32().Should().Be(1);
        body.GetProperty("items")
            .EnumerateArray()
            .Select(i => i.GetProperty("organisationNumber").GetInt32())
            .Should()
            .Equal(500028);
    }

    [Fact]
    public async Task Search_FiltersByRegistrationNumber()
    {
        await Seed(registration: "R27EX5000270012AL", accreditation: "A27EX5000270012AL");
        await Seed(registration: "R27EX5000270013AL", accreditation: "A27EX5000270013AL");

        var body = await Json(await Get("/v1/accreditations?registrationNumber=R27EX5000270013AL"));

        body.GetProperty("items")
            .EnumerateArray()
            .Select(i => i.GetProperty("registrationNumber").GetString())
            .Should()
            .Equal("R27EX5000270013AL");
    }

    [Fact]
    public async Task Search_CombinesFiltersWithAnd()
    {
        await Seed(orgId: 500027, year: 2027, accreditation: "A27EX5000270012AL");
        await Seed(orgId: 500027, year: 2028, accreditation: "A28EX5000270012AL");
        await Seed(orgId: 500028, year: 2028, accreditation: "A28EX5000280012AL");

        var body = await Json(await Get("/v1/accreditations?organisationNumber=500027&year=2028"));

        body.GetProperty("items")
            .EnumerateArray()
            .Select(i => i.GetProperty("accreditationNumber").GetString())
            .Should()
            .Equal("A28EX5000270012AL");
    }

    [Fact]
    public async Task Search_ForAnOrganisationWithNothingGranted_IsAnEmptyPage()
    {
        await Seed(orgId: 500027, accreditation: "A27EX5000270012AL");

        var response = await Get("/v1/accreditations?organisationNumber=999999");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(response)).GetProperty("totalItems").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task Search_OnlyServesGrantedAccreditations()
    {
        await Seed(accreditation: "A27EX5000270012AL");
        await Seed(status: ApplicationStatus.Submitted, accreditation: "A27EX5000270099AL");
        await Seed(accreditation: null, registration: "R27EX5000270013AL");
        await Seed(year: 2026, accreditation: "A26EX5000270012AL");
        await Seed(accreditation: "A27EX5000290012AL", orgId: 0, configure: a => a.OrgId = null);

        var body = await Json(await Get("/v1/accreditations"));

        body.GetProperty("items")
            .EnumerateArray()
            .Select(i => i.GetProperty("accreditationNumber").GetString())
            .Should()
            .Equal("A27EX5000270012AL");
        body.GetProperty("totalItems").GetInt32().Should().Be(1);
    }

    // RA-647: a record with no registration number cannot be addressed, so it is left out of the
    // page and the total, and the rest is still served.
    [Fact]
    public async Task Search_LeavesOutARecordWithNoRegistrationNumber_AndStillServesTheRest()
    {
        await Seed(accreditation: "A27EX5000270012AL");
        await Seed(accreditation: "A27EX5000270099AL", configure: a => a.RegistrationReference = null);

        var response = await Get("/v1/accreditations");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Json(response);
        body.GetProperty("totalItems").GetInt32().Should().Be(1);
        body.GetProperty("items")
            .EnumerateArray()
            .Select(i => i.GetProperty("accreditationNumber").GetString())
            .Should()
            .Equal("A27EX5000270012AL");
    }

    // RA-651: a whitespace-only number is as unaddressable as a missing one, and the mapper, the
    // count of what cannot be served and the query all treat it that way.
    [Fact]
    public async Task Search_LeavesOutARecordWhoseNumbersAreOnlyWhitespace()
    {
        await Seed(accreditation: "A27EX5000270012AL");
        await Seed(accreditation: "A27EX5000270098AL", configure: a => a.RegistrationReference = "  ");
        await Seed(accreditation: "  ", registration: "R27EX5000270014AL");

        var body = await Json(await Get("/v1/accreditations"));

        body.GetProperty("totalItems").GetInt32().Should().Be(1);
        body.GetProperty("items")
            .EnumerateArray()
            .Select(i => i.GetProperty("accreditationNumber").GetString())
            .Should()
            .Equal("A27EX5000270012AL");
    }

    [Fact]
    public async Task Search_IsPaged()
    {
        await Seed(accreditation: "A27EX5000270011AL");
        await Seed(accreditation: "A27EX5000270012AL");
        await Seed(accreditation: "A27EX5000270013AL");

        var body = await Json(await Get("/v1/accreditations?pageNumber=2&limit=2"));

        body.GetProperty("pageNumber").GetInt32().Should().Be(2);
        body.GetProperty("limit").GetInt32().Should().Be(2);
        body.GetProperty("totalItems").GetInt32().Should().Be(3);
        body.GetProperty("items")
            .EnumerateArray()
            .Select(i => i.GetProperty("accreditationNumber").GetString())
            .Should()
            .Equal("A27EX5000270013AL");
    }

    [Fact]
    public async Task Search_WithNothingGranted_IsAnEmptyPage()
    {
        var response = await Get("/v1/accreditations");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Json(response);
        body.GetProperty("totalItems").GetInt32().Should().Be(0);
        body.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Theory]
    [InlineData("year=abc", "invalid_year")]
    [InlineData("year=1999", "invalid_year")]
    [InlineData("year=-2027", "invalid_year")]
    [InlineData("organisationNumber=abc", "invalid_organisation_number")]
    [InlineData("organisationNumber=0", "invalid_organisation_number")]
    [InlineData("organisationNumber=-5", "invalid_organisation_number")]
    [InlineData("registrationNumber=bad%20number", "invalid_registration_number")]
    [InlineData("pageNumber=0", "invalid_paging")]
    [InlineData("limit=0", "invalid_paging")]
    [InlineData("limit=501", "invalid_paging")]
    [InlineData("status=pending", "invalid_status")]
    [InlineData("status=Approved", "invalid_status")]
    [InlineData("status=", "invalid_status")]
    public async Task Search_InvalidQuery_Is400(string query, string code)
    {
        var response = await Get($"/v1/accreditations?{query}");

        await AssertProblem(response, HttpStatusCode.BadRequest, code);
    }

    // RA-702: the status filter. Everything served is approved today, and nothing records a suspension
    // or cancellation yet, so those two are valid to ask for and find none.
    [Fact]
    public async Task Search_FiltersByStatus_Approved()
    {
        await Seed(accreditation: "A27EX5000270011AL", registration: "R27EX5000270011AL");
        await Seed(accreditation: "A27EX5000270012AL");

        var body = await Json(await Get("/v1/accreditations?status=approved"));

        body.GetProperty("totalItems").GetInt32().Should().Be(2);
        body.GetProperty("items")
            .EnumerateArray()
            .Should()
            .OnlyContain(i => i.GetProperty("latestStatus").GetProperty("status").GetString() == "approved");
    }

    [Theory]
    [InlineData("suspended")]
    [InlineData("withdrawn")]
    [InlineData("cancelled")]
    public async Task Search_FiltersByStatus_NoneHaveANonApprovedStatusYet(string status)
    {
        await Seed();

        var response = await Get($"/v1/accreditations?status={status}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Json(response);
        body.GetProperty("totalItems").GetInt32().Should().Be(0);
        body.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Search_FiltersByStatus_CombinesWithTheOtherFilters()
    {
        await Seed();

        var body = await Json(
            await Get($"/v1/accreditations?organisationNumber={Org}&year=2027&status=approved")
        );

        body.GetProperty("totalItems").GetInt32().Should().Be(1);
    }

    // RA-702: a search for a year before the first the API serves is an empty page, even where one is
    // granted, and a lookup of one is a 404 (Year_BeforeTheFirstServedYear_IsNotServed_EvenIfGranted).
    [Fact]
    public async Task Search_ForAYearBeforeTheFirstServed_IsAnEmptyPage()
    {
        await Seed(year: 2026, accreditation: "A26EX5000270012AL");

        var response = await Get("/v1/accreditations?year=2026");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Json(response);
        body.GetProperty("totalItems").GetInt32().Should().Be(0);
        body.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    // RA-702: no database id in any response. A real ObjectId is used for the application and the
    // organisation, every route is read, and neither value, nor any property called id, may appear.
    [Fact]
    public async Task NoDatabaseId_AppearsInAnyResponse()
    {
        var organisationObjectId = MongoDB.Bson.ObjectId.GenerateNewId().ToString();
        var application = await Seed(
            configure: a =>
            {
                a.OrganisationId = organisationObjectId;
                a.OverseasSites!.Sites[0].InterimSites = [Interim(11, removed: false)];
            }
        );

        var paths = new[]
        {
            "/v1/accreditations",
            $"/v1/accreditations?organisationNumber={Org}&year=2027&status=approved",
            AccreditationPath,
            $"{AccreditationPath}/overseas-sites",
            $"{AccreditationPath}/overseas-sites/001",
            RegistrationPath,
        };
        foreach (var path in paths)
        {
            var response = await Get(path);
            response.StatusCode.Should().Be(HttpStatusCode.OK, path);
            var text = await response.Content.ReadAsStringAsync(Ct);

            text.Should().NotContain(application.Id.ToString()!, path);
            text.Should().NotContain(organisationObjectId, path);
            System.Text.RegularExpressions.Regex.IsMatch(text, "[0-9a-f]{24}").Should().BeFalse(
                $"{path} must not carry anything shaped like an ObjectId"
            );
            AssertNoIdProperty(JsonDocument.Parse(text).RootElement, path);
        }
    }

    private static void AssertNoIdProperty(JsonElement element, string where)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    new[] { "id", "_id", "applicationid", "organisationid", "registrationid" }
                        .Should()
                        .NotContain(property.Name.ToLowerInvariant(), where);
                    AssertNoIdProperty(property.Value, where);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    AssertNoIdProperty(item, where);
                break;
        }
    }

    // RA-702: errors for a route that does not exist, in the same format as the others.
    [Theory]
    [InlineData("/v1/nothing-here")]
    [InlineData("/v1/organisations")]
    [InlineData("/v1/accreditations/some-id")]
    public async Task UnknownRoute_Is404_AsAProblem(string path)
    {
        var response = await Get(path);

        await AssertProblem(response, HttpStatusCode.NotFound, "not_found");
    }

    // ---- authentication ----

    public static TheoryData<string> Routes() =>
        new()
        {
            "/v1/accreditations",
            AccreditationPath,
            $"{AccreditationPath}/overseas-sites",
            $"{AccreditationPath}/overseas-sites/001",
            RegistrationPath,
        };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task NoCredentials_Is401_OnEveryRoute(string path)
    {
        var response = await _client.GetAsync(path, Ct);

        await AssertProblem(response, HttpStatusCode.Unauthorized, "missing_header");
        response.Headers.WwwAuthenticate.ToString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task WrongSecret_Is401()
    {
        await Seed();

        var response = await Get(AccreditationPath, secret: "not-the-secret");

        await AssertProblem(response, HttpStatusCode.Unauthorized, "invalid_signature");
    }

    [Fact]
    public async Task TamperedSignature_Is401()
    {
        var request = ServiceClientSigner.Request(
            HttpMethod.Get,
            AccreditationPath,
            ReExClientId,
            ReExSecret,
            signatureOverride: "dGFtcGVyZWQ="
        );

        await AssertProblem(
            await _client.SendAsync(request, Ct),
            HttpStatusCode.Unauthorized,
            "invalid_signature"
        );
    }

    [Theory]
    [InlineData(-10)]
    [InlineData(10)]
    public async Task ExpiredSignature_Is401(int minutesFromNow)
    {
        var request = ServiceClientSigner.Request(
            HttpMethod.Get,
            AccreditationPath,
            ReExClientId,
            ReExSecret,
            timestamp: ServiceClientSigner.Timestamp(DateTime.UtcNow.AddMinutes(minutesFromNow))
        );

        await AssertProblem(
            await _client.SendAsync(request, Ct),
            HttpStatusCode.Unauthorized,
            "expired_timestamp"
        );
    }

    [Fact]
    public async Task ReusedNonce_Is401_OnTheSecondRequest()
    {
        await Seed();
        var timestamp = ServiceClientSigner.Timestamp();
        var nonce = ServiceClientSigner.NewNonce();

        HttpRequestMessage Signed() =>
            ServiceClientSigner.Request(
                HttpMethod.Get,
                AccreditationPath,
                ReExClientId,
                ReExSecret,
                timestamp,
                nonce
            );

        var first = await _client.SendAsync(Signed(), Ct);
        var second = await _client.SendAsync(Signed(), Ct);

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        await AssertProblem(second, HttpStatusCode.Unauthorized, "reused_nonce");
    }

    [Fact]
    public async Task UnknownClient_Is401()
    {
        var response = await Get(AccreditationPath, "nobody", "whatever");

        await AssertProblem(response, HttpStatusCode.Unauthorized, "unknown_client");
    }

    [Fact]
    public async Task OneClientsCredentials_CannotPassAsAnotherClient()
    {
        await Seed();

        var asReEx = await Get(AccreditationPath, ReExClientId, OtherSecret);
        var asOther = await Get(AccreditationPath, OtherClientId, ReExSecret);

        await AssertProblem(asReEx, HttpStatusCode.Unauthorized, "invalid_signature");
        await AssertProblem(asOther, HttpStatusCode.Unauthorized, "invalid_signature");
    }

    [Fact]
    public async Task ManagementBeCredentials_AreNotAcceptedOnTheseRoutes()
    {
        await Seed();

        var response = await Get(AccreditationPath, ManagementBeClientId, ManagementBeSecret);

        await AssertProblem(response, HttpStatusCode.Unauthorized, "unknown_client");
    }

    [Fact]
    public async Task FrontendBearerToken_IsNotAcceptedOnTheseRoutes()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, AccreditationPath);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            "integration-frontend-secret"
        );

        await AssertProblem(
            await _client.SendAsync(request, Ct),
            HttpStatusCode.Unauthorized,
            "missing_header"
        );
    }

    // ---- read only ----

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task WritingToTheRoutes_IsNotAllowed(string method)
    {
        await Seed();

        foreach (
            var path in new[]
            {
                AccreditationPath,
                $"{AccreditationPath}/overseas-sites",
                $"{AccreditationPath}/overseas-sites/001",
            }
        )
        {
            var response = await _client.SendAsync(
                ServiceClientSigner.Request(new HttpMethod(method), path, ReExClientId, ReExSecret),
                Ct
            );

            await AssertProblem(response, HttpStatusCode.MethodNotAllowed, "method_not_allowed");
            response.Content.Headers.Allow.Should().Contain("GET", path);
        }
    }

    [Fact]
    public async Task WritingToTheSearchRoute_IsNotAllowed_AsAProblem()
    {
        var response = await _client.SendAsync(
            ServiceClientSigner.Request(
                HttpMethod.Post,
                "/v1/accreditations",
                ReExClientId,
                ReExSecret
            ),
            Ct
        );

        await AssertProblem(response, HttpStatusCode.MethodNotAllowed, "method_not_allowed");
    }

    [Theory]
    [InlineData(
        "POST",
        "/api/v1/accreditation-applications/case-management/5e33055f-c610-4cbf-ae5a-7a7843fd08b9/status"
    )]
    [InlineData(
        "POST",
        "/api/v1/accreditation-applications/case-management/5e33055f-c610-4cbf-ae5a-7a7843fd08b9/query"
    )]
    [InlineData("PATCH", "/api/v1/accreditation-applications/org-1/app-1/prns")]
    [InlineData("POST", "/api/v1/accreditation-applications/org-1/app-1/submit")]
    public async Task ServiceClientCredentials_DoNotOpenAnyRouteThatRecordsChanges(
        string method,
        string path
    )
    {
        var response = await _client.SendAsync(
            ServiceClientSigner.Request(new HttpMethod(method), path, ReExClientId, ReExSecret),
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ---- traceability ----

    // RA-651: auth failures are alerted on by client and code, so both are pinned.
    [Fact]
    public async Task AFailedSignature_IsLoggedAsAWarning_WithTheClientIdAndCode()
    {
        var logs = new CapturingLoggerFactory();
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<ILoggerFactory>(logs))
        );
        using var client = factory.CreateClient();

        var response = await client.SendAsync(
            ServiceClientSigner.Request(HttpMethod.Get, AccreditationPath, ReExClientId, "wrong-secret"),
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var failure = logs.Entries.Should()
            .ContainSingle(e => e.Message.StartsWith("Service client auth failed"))
            .Subject;
        failure.LogLevel.Should().Be(LogLevel.Warning);
        failure.Properties["Code"].Should().Be("invalid_signature");
        failure.Properties["ClientId"].Should().Be(ReExClientId);
        logs.Entries.Select(e => e.Message).Should().NotContain(m => m.Contains("wrong-secret"));
    }

    [Fact]
    public async Task EveryCall_IsLoggedWithTheClient_AndNeverTheSecret()
    {
        await Seed();
        var logs = new CapturingLoggerFactory();
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<ILoggerFactory>(logs))
        );
        using var client = factory.CreateClient();
        var request = ServiceClientSigner.Request(
            HttpMethod.Get,
            AccreditationPath,
            ReExClientId,
            ReExSecret
        );
        var signature = request.Headers.GetValues("x-cdp-auth-signature").Single();
        var nonce = request.Headers.GetValues("x-cdp-auth-nonce").Single();

        var response = await client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        // Logged once the response has completed, which can be after the client has it.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        List<CapturingLoggerFactory.Entry> access;
        while (
            (
                access = logs
                    .Entries.Where(e => e.Category.Contains("ServiceClientAccess"))
                    .ToList()
            ).Count == 0
            && DateTime.UtcNow < deadline
        )
        {
            await Task.Delay(25, Ct);
        }
        access.Should().ContainSingle();
        access[0].Message.Should().Contain($"clientId={ReExClientId}");
        access[0].Message.Should().Contain("clientName=reex");
        access[0].Message.Should().Contain("status=200");
        access[0].Message.Should().Contain($"organisationNumber={Org}");
        access[0].Message.Should().Contain($"registrationNumber={Registration}");
        access[0].Message.Should().Contain("year=2027");

        // The structured fields the per-consumer dashboards and alerts filter on (RA-651). Renaming
        // one would silently empty a panel or stop an alert, so they are pinned here.
        access[0].Properties["ClientId"].Should().Be(ReExClientId);
        access[0].Properties["ClientName"].Should().Be("reex");
        access[0].Properties["Method"].Should().Be("GET");
        access[0].Properties["Route"].Should().Be(
            "/v1/organisations/{organisationNumber}/registrations/{registrationNumber}/accreditations/{year}"
        );
        access[0].Properties["Status"].Should().Be(200);
        access[0].Properties["ElapsedMilliseconds"].Should().BeOfType<long>();
        access[0].LogLevel.Should().Be(LogLevel.Information);

        var everything = string.Join('\n', logs.Entries.Select(e => e.Message));
        everything.Should().NotContain(ReExSecret);
        everything.Should().NotContain(signature);
        everything.Should().NotContain(nonce);
    }
}
