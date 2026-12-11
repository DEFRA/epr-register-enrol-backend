using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DevSeed;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

/// <summary>
/// RA-667: adding a registered ORS to the accreditation (RA-492) manages its interim sites as RA-682's update does:
/// add, change (country and recycling operations locked), remove an existing one (soft, at the grant) or an added one
/// (the draft entry goes), and put back a removed one. Org 50025: registered ORS 902504, given interim site 902513 here.
/// </summary>
public sealed class AddOverseasSiteInterimEndpointTests : IDisposable
{
    private const int Year = 2026;
    private const int Registered = 902504;
    private const int ExistingInterim = 902513;
    private static readonly string Org = DevExporterOrg.InYearUpdate.OrganisationId;
    private static readonly string AppId =
        DevExporterAccreditationSeedService.ApplicationIdFor(DevExporterOrg.InYearUpdate, Year).ToString();
    private static readonly string Base = $"/api/v1/accreditation-changes/{Org}/{AppId}";
    private static readonly string Sites = $"{Base}/requests/current/sites";
    private static readonly string Interims = $"{Sites}/{Registered}/interim-sites";
    private static readonly string Changes = $"{Sites}/{Registered}/interim-site-changes";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly AccreditationChangeTestFactory _factory;
    private readonly HttpClient _client;

    public AddOverseasSiteInterimEndpointTests()
    {
        var accreditation = DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.InYearUpdate, Year);
        var site = accreditation.OverseasSites!.Sites.Single(s => s.SiteId == Registered);
        site.InterimSites =
        [
            new InterimSiteModel
            {
                SiteId = ExistingInterim,
                SiteNumber = "003",
                Country = "Belgium",
                SiteName = "Bruges Depot",
                AddressLine1 = "1 Quay Street",
                TownOrCity = "Bruges",
                ContactName = "Alex Morgan",
                ContactEmail = "alex.morgan@example.com",
                ContactPhone = "0123456789",
                OperationCodes = ["R3", "R13"],
            },
        ];
        InterimSiteSync.SyncMirror(site);
        _factory = new AccreditationChangeTestFactory();
        _factory.FakePersistence.Seed(accreditation);
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private Task<HttpResponseMessage> Add() => _client.PostAsJsonAsync(Sites, new { siteId = Registered }, Ct);

    private static List<JsonElement> ChangesIn(JsonElement request) =>
        request
            .GetProperty("sites")
            .EnumerateArray()
            .Single(s => s.GetProperty("siteId").GetInt32() == Registered)
            .GetProperty("interimSiteChanges")
            .EnumerateArray()
            .ToList();

    private static object Interim(string siteName, string country = "Belgium", string[]? codes = null) =>
        new
        {
            country,
            siteName,
            addressLine1 = "1 Quay Street",
            townOrCity = "Bruges",
            contactName = "Alex Morgan",
            contactEmail = "alex.morgan@example.com",
            contactPhone = "0123456789",
            operationCodes = codes ?? ["R3", "R13"],
        };

    [Fact]
    public async Task An_adds_interim_sites_can_be_added_changed_and_removed()
    {
        await Add();

        (await _client.PatchAsJsonAsync($"{Interims}/{ExistingInterim}", Interim("Bruges Hub"), Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);
        var added = await _client.PostAsJsonAsync(Interims, Interim("Antwerp Depot"), Ct);

        added.StatusCode.Should().Be(HttpStatusCode.OK);
        var changes = ChangesIn(await Json(added));
        changes.Select(c => c.GetProperty("action").GetString()).Should().Equal("change", "add");
        changes[0].GetProperty("previous").GetProperty("siteName").GetString().Should().Be("Bruges Depot");
        changes[0].GetProperty("proposed").GetProperty("siteName").GetString().Should().Be("Bruges Hub");

        // Remove: the existing site is marked for removal in place of its change.
        var removed = await _client.DeleteAsync($"{Interims}/{ExistingInterim}", Ct);
        removed.StatusCode.Should().Be(HttpStatusCode.OK);
        ChangesIn(await Json(removed)).Select(c => c.GetProperty("action").GetString()).Should().Equal("add", "remove");
    }

    [Fact]
    public async Task Removing_an_added_interim_site_and_adding_back_a_removed_one_drop_their_draft_entries()
    {
        await Add();
        await _client.DeleteAsync($"{Interims}/{ExistingInterim}", Ct);
        var added = ChangesIn(await Json(await _client.PostAsJsonAsync(Interims, Interim("Antwerp Depot"), Ct)));
        var removalId = added.Single(c => c.GetProperty("action").GetString() == "remove").GetProperty("changeId").GetGuid();
        var additionId = added.Single(c => c.GetProperty("action").GetString() == "add").GetProperty("changeId").GetGuid();

        (await _client.DeleteAsync($"{Changes}/{additionId}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        var restored = await _client.DeleteAsync($"{Changes}/{removalId}", Ct);

        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        ChangesIn(await Json(restored)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_added_interim_site_can_be_edited()
    {
        await Add();
        var added = ChangesIn(await Json(await _client.PostAsJsonAsync(Interims, Interim("Antwerp Depot"), Ct)));

        var edited = await _client.PatchAsJsonAsync(
            $"{Changes}/{added[0].GetProperty("changeId").GetGuid()}",
            Interim("Antwerp Depot Two", country: "France", codes: ["R13"]),
            Ct
        );

        edited.StatusCode.Should().Be(HttpStatusCode.OK);
        var proposed = ChangesIn(await Json(edited)).Single().GetProperty("proposed");
        proposed.GetProperty("siteName").GetString().Should().Be("Antwerp Depot Two");
        proposed.GetProperty("country").GetString().Should().Be("France");
    }

    [Fact]
    public async Task An_existing_interim_sites_country_and_recycling_operations_are_locked()
    {
        await Add();

        (await _client.PatchAsJsonAsync($"{Interims}/{ExistingInterim}", Interim("Bruges Depot", country: "France"), Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (await _client.PatchAsJsonAsync($"{Interims}/{ExistingInterim}", Interim("Bruges Depot", codes: ["R4"]), Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Interim_sites_need_the_ORS_in_the_draft()
    {
        (await _client.PostAsJsonAsync(Interims, Interim("Antwerp Depot"), Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    // Submitting an add rebases its interim site changes on the ORS as it stands, as an update's are, and leaves the
    // add's own details alone: it has no previous or proposed details.
    [Fact]
    public async Task Submitting_an_add_keeps_its_interim_site_changes_and_gives_it_no_details_to_compare()
    {
        await Add();
        await _client.PostAsJsonAsync(Interims, Interim("Antwerp Depot"), Ct);
        await _client.DeleteAsync($"{Interims}/{ExistingInterim}", Ct);

        var response = await _client.PostAsJsonAsync(
            $"{Base}/requests/current/submit",
            new { fullName = "Jane Smith", jobTitle = "Director", paymentReference = "PR/PK/EX/500250" },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = _factory.FakeChangeRequests.All.Single().Sites.Single();
        item.InterimSiteChanges.Select(c => c.Action)
            .Should()
            .Equal(InterimSiteChangeAction.Add, InterimSiteChangeAction.Remove);
        item.Previous.Should().BeNull();
        item.Proposed.Should().BeNull();
    }
}
