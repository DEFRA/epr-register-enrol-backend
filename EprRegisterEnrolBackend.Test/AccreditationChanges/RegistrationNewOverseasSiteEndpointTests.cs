using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel.Entities;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-659: a new ORS added to the registration's draft, step by step: created with its name, then its location,
// contact and recycling operations. It belongs to no accreditation, has no ORS id until it is submitted, is free and
// is not selected (a "New registered ORS").
public sealed partial class RegistrationChangeRequestsEndpointTests
{
    private static readonly string NewSitesPath = $"{Path}/requests/current/new-sites";

    private static string NewSitePath(string itemId) => $"{NewSitesPath}/{itemId}";

    private static object CompleteDetails =>
        new
        {
            addressLine1 = "1 Rua Nova",
            addressLine2 = "Bloco B",
            townOrCity = "Lisbon",
            stateOrRegion = "Lisboa",
            postcode = "1000-001",
            country = "Portugal",
            coordinates = "38.7223, -9.1393",
            contactName = "Ana Silva",
            contactEmail = "ana@example.com",
            contactPhone = "+351 21 000 0000",
            operationCodes = new[] { "R3", "R13" },
            baselOecdCodes = new[] { "b3011", "GC030" },
            repatriatedLoads = "Returned to the UK by sea.",
        };

    private static object InterimSite(string siteName = "Porto Transfer") =>
        new
        {
            country = "Portugal",
            siteName,
            addressLine1 = "2 Rua Velha",
            townOrCity = "Porto",
            contactName = "Rui Costa",
            contactEmail = "rui@example.com",
            contactPhone = "+351 22 000 0000",
            operationCodes = new[] { "R13" },
        };

    private static string InterimSitesPath(string itemId) => $"{NewSitePath(itemId)}/interim-sites";

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();

    private static async Task<AccreditationChangeRequest?> StoredDraft(WebApplicationFactory<Program> factory) =>
        await factory
            .Services.GetRequiredService<IChangeRequestPersistence>()
            .GetDraftForRegistrationAsync(Org, RegistrationId, MaterialType.Plastic, Ct);

    // Starts a new ORS with its name and returns its item id.
    private static async Task<string> StartNewSite(HttpClient client, string siteName = "Lisbon Plastics")
    {
        var response = await client.PostAsJsonAsync(NewSitesPath, new { siteName }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await Json(response)).GetProperty("itemId").GetString()!;
    }

    private static JsonElement ItemIn(JsonElement request, string itemId) =>
        request.GetProperty("sites").EnumerateArray().Single(s => s.GetProperty("itemId").GetString() == itemId);

    [Fact]
    public async Task AddNewSite_NoDraft_StartsTheRegistrationsDraftWithTheNewOrs()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);

        var response = await client.PostAsJsonAsync(NewSitesPath, new { siteName = "  Lisbon Plastics " }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await Json(response);
        var itemId = body.GetProperty("itemId").GetString()!;
        var item = ItemIn(body.GetProperty("request"), itemId);
        item.GetProperty("changeType").GetString().Should().Be("add-new-overseas-site");
        item.GetProperty("siteName").GetString().Should().Be("Lisbon Plastics");
        item.GetProperty("orsId").ValueKind.Should().Be(JsonValueKind.Null);
        item.GetProperty("selected").GetBoolean().Should().BeFalse();
        item.GetProperty("isComplete").GetBoolean().Should().BeFalse();
        item.GetProperty("missingFields").EnumerateArray().Select(f => f.GetString()).Should().BeEquivalentTo(
            "addressLine1",
            "townOrCity",
            "country",
            "coordinates",
            "contactName",
            "contactEmail",
            "operationCodes",
            "baselOecdCodes",
            "repatriatedLoads"
        );
        body.GetProperty("request").GetProperty("charge").GetProperty("totalPence").GetInt32().Should().Be(0);

        var stored = await StoredDraft(factory);
        stored!.ApplicationId.Should().BeNull();
        stored.RegistrationId.Should().Be(RegistrationId);
        // Case Management's references need a year, which a registration-only draft takes from the backend clock.
        stored.Year.Should().Be(Year);
        stored.ChangeType.Should().Be(AccreditationChangeRequest.AddNewOverseasSiteChangeType);
        var site = stored.Sites.Single();
        site.ItemId.ToString().Should().Be(itemId);
        site.OrsId.Should().BeNull();
        site.SiteId.Should().BeNegative();
        site.Selected.Should().BeFalse();
        site.AccreditationApplicationId.Should().BeNull();
        site.Answers.SiteName.Should().Be("Lisbon Plastics");
    }

    // One draft per registration: a new ORS joins the draft holding other changes.
    [Fact]
    public async Task AddNewSite_ExistingDraft_JoinsIt()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var existing = Request(1, ("001", ChangeItemStatus.InProgress));
        await SeedRequests(factory, existing);

        var first = await StartNewSite(client, "First");
        var second = await StartNewSite(client, "Second");

        var stored = await StoredDraft(factory);
        stored!.RequestId.Should().Be(existing.RequestId);
        stored.Sites.Should().HaveCount(3);
        var newSiteIds = stored.Sites.Where(s => s.OrsId is null).Select(s => s.SiteId).ToList();
        newSiteIds.Should().OnlyHaveUniqueItems().And.OnlyContain(id => id < 0);
        first.Should().NotBe(second);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task AddNewSite_WithoutAName_Returns400(string? siteName)
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);

        var response = await client.PostAsJsonAsync(NewSitesPath, new { siteName }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await StoredDraft(factory)).Should().BeNull();
    }

    [Fact]
    public async Task AddNewSite_ForAReprocessor_Returns409()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory, kind: WasteProcessingKind.Reprocessor);

        (await client.PostAsJsonAsync(NewSitesPath, new { siteName = "Lisbon Plastics" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task AddNewSite_RegistrationNotApproved_Returns409()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory, RegistrationStatus.Cancelled);

        (await client.PostAsJsonAsync(NewSitesPath, new { siteName = "Lisbon Plastics" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task PatchNewSite_WithEveryDetail_CompletesIt()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await StartNewSite(client);

        var response = await client.PatchAsJsonAsync(NewSitePath(itemId), CompleteDetails, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var view = await Json(response);
        var item = ItemIn(view, itemId);
        item.GetProperty("isComplete").GetBoolean().Should().BeTrue();
        item.GetProperty("besEvidenceRequired").GetBoolean().Should().BeFalse();
        var answers = item.GetProperty("answers");
        answers.GetProperty("townOrCity").GetString().Should().Be("Lisbon");
        answers.GetProperty("stateOrRegion").GetString().Should().Be("Lisboa");
        answers.GetProperty("postcode").GetString().Should().Be("1000-001");
        answers.GetProperty("contactPhone").GetString().Should().Be("+351 21 000 0000");
        answers.GetProperty("operationCodes").EnumerateArray().Select(c => c.GetString()).Should().Equal("R3", "R13");
        answers.GetProperty("baselOecdCodes").EnumerateArray().Select(c => c.GetString()).Should().Equal("B3011", "GC030");
        answers.GetProperty("rejectedLoadsArrangements").GetString().Should().Be("Returned to the UK by sea.");
        view.GetProperty("isComplete").GetBoolean().Should().BeTrue();
        view.GetProperty("charge").GetProperty("chargeableSites").GetInt32().Should().Be(0);
    }

    // A step sends only its own fields; an optional one sent blank is cleared, and a new name renames the item.
    [Fact]
    public async Task PatchNewSite_ChangesOnlyWhatIsSent_AndClearsABlankOptionalField()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await StartNewSite(client);
        await client.PatchAsJsonAsync(NewSitePath(itemId), CompleteDetails, Ct);

        var response = await client.PatchAsJsonAsync(
            NewSitePath(itemId),
            new { siteName = "Lisbon Recycling", contactPhone = "  ", addressLine2 = "" },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var site = (await StoredDraft(factory))!.Sites.Single();
        site.SiteName.Should().Be("Lisbon Recycling");
        site.Answers.SiteName.Should().Be("Lisbon Recycling");
        site.Answers.ContactPhone.Should().BeNull();
        site.Answers.AddressLine2.Should().BeNull();
        site.Answers.ContactEmail.Should().Be("ana@example.com");
        site.Answers.Country.Should().Be("Portugal");
    }

    [Theory]
    [InlineData("contactEmail", "not-an-email")]
    [InlineData("coordinates", "somewhere")]
    [InlineData("townOrCity", "")]
    [InlineData("siteName", "")]
    public async Task PatchNewSite_InvalidValue_Returns400(string field, string value)
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await StartNewSite(client);

        var response = await client.PatchAsJsonAsync(
            NewSitePath(itemId),
            new Dictionary<string, string> { [field] = value },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(response)).GetProperty("errors").EnumerateObject().Select(e => e.Name.ToLowerInvariant())
            .Should().Contain(field.ToLowerInvariant());
    }

    [Fact]
    public async Task PatchNewSite_UnknownOperationCode_Returns400()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await StartNewSite(client);

        (await client.PatchAsJsonAsync(NewSitePath(itemId), new { operationCodes = new[] { "R99" } }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("NOT-A-CODE")]
    [InlineData("B3011,b3011")]
    [InlineData("B3011,GC030,B3025,B3020")]
    [InlineData("")]
    public async Task PatchNewSite_InvalidBaselOecdCodes_Returns400(string sent)
    {
        var codes = sent.Split(',', StringSplitOptions.RemoveEmptyEntries);
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await StartNewSite(client);

        var response = await client.PatchAsJsonAsync(NewSitePath(itemId), new { baselOecdCodes = codes }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await StoredDraft(factory))!.Sites.Single().Answers.BaselOecdCodes.Should().BeNull();
    }

    [Fact]
    public async Task PatchNewSite_ConditionsOfExport_IsKept()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await StartNewSite(client);

        (await client.PatchAsJsonAsync(NewSitePath(itemId), new { conditionsOfExport = false }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);

        (await StoredDraft(factory))!.Sites.Single().Answers.ConditionsOfExport.Should().BeFalse();
    }

    // RA-659 (user, 2026-12-03): a new ORS's interim sites are added, changed and removed with it.
    [Fact]
    public async Task NewSiteInterimSites_AddChangeAndRemove()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await StartNewSite(client);

        var added = await client.PostAsJsonAsync(InterimSitesPath(itemId), InterimSite(), Ct);
        added.StatusCode.Should().Be(HttpStatusCode.OK);
        var change = ItemIn(await Json(added), itemId).GetProperty("interimSiteChanges").EnumerateArray().Single();
        change.GetProperty("action").GetString().Should().Be("add");
        var changeId = change.GetProperty("changeId").GetString()!;

        (await client.PatchAsJsonAsync($"{InterimSitesPath(itemId)}/{changeId}", InterimSite("Porto Hub"), Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);
        (await StoredDraft(factory))!.Sites.Single().InterimSiteChanges.Single().Proposed!.SiteName.Should().Be("Porto Hub");

        (await client.DeleteAsync($"{InterimSitesPath(itemId)}/{changeId}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredDraft(factory))!.Sites.Single().InterimSiteChanges.Should().BeEmpty();
        (await client.DeleteAsync($"{InterimSitesPath(itemId)}/{changeId}", Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task NewSiteInterimSites_InvalidInterimSite_Returns400()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await StartNewSite(client);

        (await client.PostAsJsonAsync(InterimSitesPath(itemId), new { siteName = "No address" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (await StoredDraft(factory))!.Sites.Single().InterimSiteChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task NewSiteInterimSites_UnknownItem_Returns404()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await StartNewSite(client);

        (await client.PostAsJsonAsync(InterimSitesPath(Guid.NewGuid().ToString()), InterimSite(), Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PatchNewSite_UnknownItem_Returns404()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await StartNewSite(client);

        (await client.PatchAsJsonAsync(NewSitePath(Guid.NewGuid().ToString()), new { siteName = "X" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    // The new-site routes change only new ORSs, not the draft's other items.
    [Fact]
    public async Task PatchNewSite_AnotherTypesItem_Returns404()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var draft = Request(1, ("001", ChangeItemStatus.InProgress));
        await SeedRequests(factory, draft);

        (await client.PatchAsJsonAsync(NewSitePath(draft.Sites[0].ItemId.ToString()), new { siteName = "X" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task RemoveNewSite_TheDraftsOnlyItem_DeletesTheDraft()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await StartNewSite(client);

        (await client.DeleteAsync(NewSitePath(itemId), Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await StoredDraft(factory)).Should().BeNull();
    }

    [Fact]
    public async Task RemoveNewSite_WithOtherItems_KeepsThem()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var existing = Request(1, ("001", ChangeItemStatus.InProgress));
        await SeedRequests(factory, existing);
        var itemId = await StartNewSite(client);

        var response = await client.DeleteAsync(NewSitePath(itemId), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredDraft(factory))!.Sites.Should().ContainSingle().Which.OrsId.Should().Be("001");
    }

    [Fact]
    public async Task RemoveNewSite_UnknownItem_Returns404()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await StartNewSite(client);

        (await client.DeleteAsync(NewSitePath(Guid.NewGuid().ToString()), Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
    }

    // Save and come back: the registration view lists the draft's new ORS, with no ORS id, beside the registered ORSs.
    [Fact]
    public async Task RegistrationView_ShowsTheDraftsNewOrsInTheActiveRequest()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await StartNewSite(client);

        var view = await GetView(client);

        var item = ItemIn(view.GetProperty("activeRequest"), itemId);
        item.GetProperty("selected").GetBoolean().Should().BeFalse();
        item.GetProperty("status").GetString().Should().Be("InProgress");
        view.GetProperty("pendingOrsIds").EnumerateArray().Should().BeEmpty();
    }
}
