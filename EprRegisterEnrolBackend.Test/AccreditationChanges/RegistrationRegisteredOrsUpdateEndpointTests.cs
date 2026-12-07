using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel.Entities;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-683: changing a registered ORS's details on the registration's draft. The item is an update-overseas-site with no
// accreditation, not selected and free; a PATCH takes the new ORS journey's fields, including the ones an accredited
// update locks.
public sealed partial class RegistrationChangeRequestsEndpointTests
{
    private static readonly string SiteUpdatePath = $"{Path}/requests/current/site-updates";

    private async Task<(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory, HttpClient Client)> WithOrs()
    {
        var baseFactory = Factory();
        var (factory, _) = SubmittingFactory(baseFactory);
        var client = FrontendClient(factory);
        var registration = await SeedRegistration(factory);
        await SeedOrs(factory, Ors(registration.EntityId, "004", "Porto Plastics"));
        return (factory, client);
    }

    private async Task<(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory, HttpClient Client)> WithTwoOrs()
    {
        var (factory, _) = SubmittingFactory(Factory());
        var client = FrontendClient(factory);
        var registration = await SeedRegistration(factory);
        await SeedOrs(factory, Ors(registration.EntityId, "004", "Porto Plastics"));
        await SeedOrs(factory, Ors(registration.EntityId, "005", "Vienna Recycling"));
        return (factory, client);
    }

    private static async Task<AccreditationChangeRequest> OnlyDraft(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory) =>
        (
            await factory
                .Services.GetRequiredService<IChangeRequestPersistence>()
                .ListForRegistrationAsync(Org, RegistrationId, MaterialType.Plastic, Ct)
        ).Single();

    [Fact]
    public async Task StartingAnUpdate_AddsAFreeUnselectedItemOfTheOrsToTheRegistrationsDraft()
    {
        var (factory, client) = await WithOrs();

        var response = await client.PostAsync($"{SiteUpdatePath}/4", null, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var item = (await OnlyDraft(factory)).Sites.Should().ContainSingle().Subject;
        item.ChangeType.Should().Be(AccreditationChangeRequest.UpdateOverseasSiteChangeType);
        item.IsRegisteredUpdate.Should().BeTrue();
        item.OrsId.Should().Be("004");
        item.Selected.Should().BeFalse();
        item.AccreditationApplicationId.Should().BeNull();
        item.Previous.Should().Be(item.Proposed);
        item.Previous!.Country.Should().Be("Portugal");
        item.Previous.OperationCodes.Should().Equal("R3");
        (await OnlyDraft(factory)).ApplicationId.Should().BeNull();

        // Started again, it is the same item.
        (await client.PostAsync($"{SiteUpdatePath}/4", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await OnlyDraft(factory)).Sites.Should().HaveCount(1);
    }

    [Fact]
    public async Task StartingAnUpdate_OfAnUnknownOrs_Is404()
    {
        var (_, client) = await WithOrs();
        (await client.PostAsync($"{SiteUpdatePath}/99", null, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task StartingAnUpdate_OfAnOrsHeldBySubmittedItem_Is409()
    {
        var (factory, client) = await WithOrs();
        await SeedRequests(factory, Request(1, ("004", ChangeItemStatus.Submitted)));

        (await client.PostAsync($"{SiteUpdatePath}/4", null, Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task StartingASecondUpdate_AddsItToTheSameDraft()
    {
        var (factory, client) = await WithTwoOrs();
        await client.PostAsync($"{SiteUpdatePath}/4", null, Ct);

        (await client.PostAsync($"{SiteUpdatePath}/5", null, Ct)).StatusCode.Should().Be(HttpStatusCode.Created);

        (await OnlyDraft(factory)).Sites.Select(site => site.OrsId).Should().BeEquivalentTo("004", "005");
    }

    [Fact]
    public async Task Removing_OneOfTwoUpdates_KeepsTheDraftWithTheOther()
    {
        var (factory, client) = await WithTwoOrs();
        await client.PostAsync($"{SiteUpdatePath}/4", null, Ct);
        await client.PostAsync($"{SiteUpdatePath}/5", null, Ct);

        (await client.DeleteAsync($"{SiteUpdatePath}/4", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await OnlyDraft(factory)).Sites.Should().ContainSingle().Which.OrsId.Should().Be("005");
    }

    [Fact]
    public async Task PatchingAndRemoving_AnUpdateThatWasNeverStarted_Is404()
    {
        var (_, client) = await WithTwoOrs();

        // No draft at all.
        (await client.PatchAsJsonAsync($"{SiteUpdatePath}/4", new { siteName = "X" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync($"{SiteUpdatePath}/4", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // A draft that holds a different ORS's update.
        await client.PostAsync($"{SiteUpdatePath}/5", null, Ct);
        (await client.PatchAsJsonAsync($"{SiteUpdatePath}/4", new { siteName = "X" }, Ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync($"{SiteUpdatePath}/4", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Patching_AnUpdateThatHoldsNoDetails_FailsAndWritesNothing()
    {
        var (factory, client) = await WithOrs();
        await client.PostAsync($"{SiteUpdatePath}/4", null, Ct);
        var draft = await OnlyDraft(factory);
        draft.Sites[0].Previous = null;
        draft.Sites[0].Proposed = null;
        (await factory.Services.GetRequiredService<IChangeRequestPersistence>().UpdateAsync(draft, Ct)).Should().BeTrue();

        var response = await client.PatchAsJsonAsync($"{SiteUpdatePath}/4", new { siteName = "X" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        (await OnlyDraft(factory)).Sites[0].Proposed.Should().BeNull();
    }

    [Fact]
    public async Task Patching_ChangesAnyField_IncludingCountryCoordinatesAndOperations()
    {
        var (factory, client) = await WithOrs();
        await client.PostAsync($"{SiteUpdatePath}/4", null, Ct);

        var response = await client.PatchAsJsonAsync(
            $"{SiteUpdatePath}/4",
            new
            {
                siteName = " Lisbon Plastics ",
                country = "Spain",
                coordinates = "40.4168, -3.7038",
                stateOrRegion = "Madrid",
                postcode = "28001",
                contactPhone = "",
                operationCodes = new[] { "R3", "R4" },
            },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = (await OnlyDraft(factory)).Sites.Single();
        item.Proposed!.SiteName.Should().Be("Lisbon Plastics");
        item.Proposed.Country.Should().Be("Spain");
        item.Proposed.Coordinates.Should().Be("40.4168, -3.7038");
        item.Proposed.StateOrRegion.Should().Be("Madrid");
        item.Proposed.Postcode.Should().Be("28001");
        item.Proposed.ContactPhone.Should().BeNull();
        item.Proposed.OperationCodes.Should().BeEquivalentTo("R3", "R4");
        item.Proposed.AddressLine1.Should().Be("Porto Plastics Street");
        item.Previous!.Country.Should().Be("Portugal");
    }

    [Fact]
    public async Task Patching_AnInvalidValue_Is400AndChangesNothing()
    {
        var (factory, client) = await WithOrs();
        await client.PostAsync($"{SiteUpdatePath}/4", null, Ct);

        var response = await client.PatchAsJsonAsync($"{SiteUpdatePath}/4", new { contactEmail = "not-an-email" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var item = (await OnlyDraft(factory)).Sites.Single();
        item.Proposed.Should().Be(item.Previous);
    }

    [Fact]
    public async Task Removing_TheOnlyUpdate_DeletesTheDraft()
    {
        var (factory, client) = await WithOrs();
        await client.PostAsync($"{SiteUpdatePath}/4", null, Ct);

        (await client.DeleteAsync($"{SiteUpdatePath}/4", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await factory
            .Services.GetRequiredService<IChangeRequestPersistence>()
            .ListForRegistrationAsync(Org, RegistrationId, MaterialType.Plastic, Ct))
            .Should()
            .BeEmpty();
    }

    [Fact]
    public async Task Submitting_AnUpdateWithNoChanges_Is422()
    {
        var (_, client) = await WithOrs();
        await client.PostAsync($"{SiteUpdatePath}/4", null, Ct);

        var response = await client.PostAsJsonAsync(SubmitPath, Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task Submitting_AChangedUpdate_IsFreeAndSentWithNoAccreditation()
    {
        var baseFactory = Factory();
        var (factory, sent) = SubmittingFactory(baseFactory);
        using var client = FrontendClient(factory);
        var registration = await SeedRegistration(factory);
        await SeedOrs(factory, Ors(registration.EntityId, "004", "Porto Plastics"));
        await client.PostAsync($"{SiteUpdatePath}/4", null, Ct);
        await client.PatchAsJsonAsync($"{SiteUpdatePath}/4", new { siteName = "Porto Renamed" }, Ct);

        var response = await client.PostAsJsonAsync(SubmitPath, Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        sent.Calls.Should().ContainSingle().Which.Should().Equal((AccreditationChangeRequest.UpdateOverseasSiteChangeType, "004", null));
        var stored = await OnlyDraft(factory);
        stored.ChargePence.Should().Be(0);
        stored.Sites.Single().ChargePence.Should().Be(0);
        stored.Sites.Single().Status.Should().Be(ChangeItemStatus.Submitted);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        body.RootElement.GetProperty("status").GetString().Should().Be("Submitted");
    }
}
