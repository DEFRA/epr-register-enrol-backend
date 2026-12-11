using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationChanges;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-667 task 012: a new approved ORS's interim sites, keyed by its item. It has no interim sites of its own yet, so
// the only interim changes it takes are adds: added, edited and removed (the draft entry goes). Nothing else.
public sealed partial class RegistrationChangeRequestsEndpointTests
{
    private static string NewSiteInterimsPath(string itemId) => $"{NewSitePath(itemId)}/interim-sites";

    private static string NewSiteInterimChangePath(string itemId, Guid changeId) =>
        $"{NewSitePath(itemId)}/interim-site-changes/{changeId}";

    private static object NewSiteInterim(string siteName, string country = "Spain") =>
        new
        {
            country,
            siteName,
            addressLine1 = "1 Calle Mayor",
            townOrCity = "Vigo",
            contactName = "Luis Perez",
            contactEmail = "luis@example.com",
            contactPhone = "0123456789",
            operationCodes = new[] { "R3", "R13" },
        };

    private static List<JsonElement> InterimChangesOf(JsonElement request, string itemId) =>
        ItemIn(request, itemId).GetProperty("interimSiteChanges").EnumerateArray().ToList();

    private static async Task<string> SelectedNewSite(HttpClient client)
    {
        var itemId = await CompleteNewSite(client);
        (await client.PatchAsJsonAsync(NewSitePath(itemId), new { selected = true }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        return itemId;
    }

    [Fact]
    public async Task NewSiteInterim_OnANewApprovedOrs_CanBeAddedEditedAndRemoved()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await SelectedNewSite(client);

        var added = await client.PostAsJsonAsync(NewSiteInterimsPath(itemId), NewSiteInterim("Vigo Depot"), Ct);

        added.StatusCode.Should().Be(HttpStatusCode.OK);
        var change = InterimChangesOf(await Json(added), itemId).Single();
        change.GetProperty("action").GetString().Should().Be("add");
        change.GetProperty("proposed").GetProperty("siteName").GetString().Should().Be("Vigo Depot");
        var changeId = change.GetProperty("changeId").GetGuid();

        var edited = await client.PatchAsJsonAsync(
            NewSiteInterimChangePath(itemId, changeId),
            NewSiteInterim("Vigo Hub", country: "France"),
            Ct
        );

        edited.StatusCode.Should().Be(HttpStatusCode.OK);
        var proposed = InterimChangesOf(await Json(edited), itemId).Single().GetProperty("proposed");
        proposed.GetProperty("siteName").GetString().Should().Be("Vigo Hub");
        proposed.GetProperty("country").GetString().Should().Be("France");

        var removed = await client.DeleteAsync(NewSiteInterimChangePath(itemId, changeId), Ct);

        removed.StatusCode.Should().Be(HttpStatusCode.OK);
        InterimChangesOf(await Json(removed), itemId).Should().BeEmpty();
        (await StoredDraft(factory))!.Sites.Single().InterimSiteChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task NewSiteInterim_Invalid_Returns400()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await SelectedNewSite(client);

        var response = await client.PostAsJsonAsync(NewSiteInterimsPath(itemId), NewSiteInterim(""), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await StoredDraft(factory))!.Sites.Single().InterimSiteChanges.Should().BeEmpty();
    }

    // Interim sites are part of the accreditation answers: a registered-only new ORS takes none.
    [Fact]
    public async Task NewSiteInterim_OnARegisteredOnlyNewOrs_Returns422()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await CompleteNewSite(client);

        var response = await client.PostAsJsonAsync(NewSiteInterimsPath(itemId), NewSiteInterim("Vigo Depot"), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await StoredDraft(factory))!.Sites.Single().InterimSiteChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task NewSiteInterim_AnsweringNo_DropsTheInterimSites()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await SelectedNewSite(client);
        await client.PostAsJsonAsync(NewSiteInterimsPath(itemId), NewSiteInterim("Vigo Depot"), Ct);

        var response = await client.PatchAsJsonAsync(NewSitePath(itemId), new { selected = false }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        InterimChangesOf(await Json(response), itemId).Should().BeEmpty();
    }

    [Fact]
    public async Task NewSiteInterim_UnknownChangeOrItem_Returns404()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await SelectedNewSite(client);

        (await client.DeleteAsync(NewSiteInterimChangePath(itemId, Guid.NewGuid()), Ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PatchAsJsonAsync(NewSiteInterimChangePath(itemId, Guid.NewGuid()), NewSiteInterim("X"), Ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync(NewSiteInterimsPath(Guid.NewGuid().ToString()), NewSiteInterim("X"), Ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // A new ORS has no interim sites to change or remove, so the ORS-keyed interim routes (RA-682's change, remove and
    // undo) never reach it: its draft-local site id is no ORS on the accreditation.
    [Fact]
    public async Task NewSiteInterim_ThroughTheOrsKeyedRoutes_IsRejected()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var accreditation = await SeedApprovedAccreditation(factory);
        var itemId = await SelectedNewSite(client);
        var siteId = (await StoredDraft(factory))!.Sites.Single().SiteId;
        var sitePath =
            $"/api/v1/accreditation-changes/{Org}/{accreditation.ApplicationId}/requests/current/sites/{siteId}";

        (await client.PostAsJsonAsync($"{sitePath}/interim-sites", NewSiteInterim("Vigo Depot"), Ct))
            .IsSuccessStatusCode.Should().BeFalse();
        (await client.DeleteAsync($"{sitePath}/interim-sites/1", Ct)).IsSuccessStatusCode.Should().BeFalse();
        (await client.PatchAsJsonAsync($"{sitePath}/interim-sites/1", NewSiteInterim("Vigo Depot"), Ct))
            .IsSuccessStatusCode.Should().BeFalse();
        (await StoredDraft(factory))!.Sites.Single(s => s.ItemId.ToString() == itemId)
            .InterimSiteChanges.Should().BeEmpty();
    }
}
