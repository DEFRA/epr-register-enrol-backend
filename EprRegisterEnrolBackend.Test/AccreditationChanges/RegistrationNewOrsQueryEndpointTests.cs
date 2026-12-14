using System.Net;
using System.Net.Http.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-667 task 013: the operator's response to a query on a new ORS (approved or registered), with RA-698's rules. A new
// ORS isn't on an accreditation until it is granted, so the response is keyed by its item on the registration's routes
// and changes the item's own answers. Editable: name, address, contact, rejected loads, new BES files and the name,
// address and contact of the interim sites it adds. Locked: country, coordinates, R codes, Basel codes, conditions of
// export. A new registered ORS has no rejected loads, BES evidence or interim sites, and needs no accreditation.
public sealed partial class RegistrationChangeRequestsEndpointTests
{
    private static string ItemPath(string itemId, string suffix) => $"{Path}/items/{itemId}/{suffix}";

    private static object ResubmitDeclaration => new { fullName = "Jane Smith", jobTitle = "Director" };

    private static (WebApplicationFactory<Program> Factory, ICaseWorkingApiAdapter CaseWorking) QueryFactory(
        RegistrationChangeRequestsEndpointTests tests
    )
    {
        var caseWorking = Substitute.For<ICaseWorkingApiAdapter>();
        caseWorking
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Any<ChangeRequestSite>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<ChangeRequestQueryResponse>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ResumeFromQueryResult(true));
        return (tests.Factory(configureServices: services => services.AddSingleton(caseWorking)), caseWorking);
    }

    // The draft as submitted and then queried by the regulator, as the query intake leaves it.
    private static async Task<AccreditationChangeRequest> SubmitAndQuery(WebApplicationFactory<Program> factory)
    {
        var store = factory.Services.GetRequiredService<IChangeRequestPersistence>();
        var request = (await StoredDraft(factory))!;
        request.Status = ChangeRequestStatus.Submitted;
        request.SubmittedAt = new DateTime(Year, 8, 1, 9, 0, 0, DateTimeKind.Utc);
        request.SubmittedBy = new SubmittedByModel
        {
            FullName = "Sam Patel",
            JobTitle = "Director",
            Email = "sam@example.com",
        };
        request.ChargePence = request.Sites.Single().Selected == true ? 32800 : 0;
        var item = request.Sites.Single();
        item.OrsId = "016";
        item.Status = ChangeItemStatus.Queried;
        item.CaseManagementWorkItemId = Guid.NewGuid();
        item.Query = new ItemQuery
        {
            QueryNote = "Please correct the site name.",
            BesFileIdsAtQuery = (item.BesEvidence?.BesEvidenceUploads ?? []).Select(f => f.FileId).ToList(),
            AnswersAtQuery = QueriedItemRules.Clone(item.Answers),
        };
        (await store.UpdateAsync(request, Ct)).Should().BeTrue();
        return request;
    }

    private static async Task<ChangeRequestSite> StoredItem(WebApplicationFactory<Program> factory, string itemId) =>
        (
            await factory
                .Services.GetRequiredService<IChangeRequestPersistence>()
                .ListForRegistrationAsync(Org, RegistrationId, MaterialType.Plastic, Ct)
        )
            .SelectMany(r => r.Sites)
            .Single(s => s.ItemId.ToString() == itemId);

    // A queried new approved ORS in India (so it needs BES evidence, which it has) with one interim site it adds.
    private static async Task<(string ItemId, Guid ChangeId)> QueriedNewApprovedOrs(WebApplicationFactory<Program> factory)
    {
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        await SeedApprovedAccreditation(factory);
        var itemId = await SelectedNewSiteNeedingBes(client);
        var upload = await SeedCleanUpload(factory, "evidence.pdf");
        (await client.PostAsJsonAsync(BesFilesPath(itemId), new { fileUploadId = upload }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.PostAsJsonAsync(NewSiteInterimsPath(itemId), NewSiteInterim("Vigo Depot"), Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await SubmitAndQuery(factory);
        var changeId = (await StoredItem(factory, itemId)).InterimSiteChanges.Single().ChangeId;
        return (itemId, changeId);
    }

    [Fact]
    public async Task NewApprovedOrsQuery_ChangesItsAnswersInterimSiteAndBes_AndResubmitsWithoutACharge()
    {
        var (factory, caseWorking) = QueryFactory(this);
        using var _ = factory;
        using var client = FrontendClient(factory);
        var (itemId, changeId) = await QueriedNewApprovedOrs(factory);

        var patched = await client.PatchAsJsonAsync(
            ItemPath(itemId, "answers"),
            new { siteName = "Lisbon Recycling", rejectedLoadsArrangements = "Returned by sea." },
            Ct
        );
        patched.StatusCode.Should().Be(HttpStatusCode.OK);
        var view = ItemIn(await Json(patched), itemId);
        view.GetProperty("effective").GetProperty("siteName").GetString().Should().Be("Lisbon Recycling");
        view.GetProperty("query")
            .GetProperty("editableFields")
            .EnumerateArray()
            .Select(f => f.GetString())
            .Should()
            .Contain(["rejectedLoadsArrangements", "besEvidence"]);
        (await client.PatchAsJsonAsync(
            ItemPath(itemId, $"interim-sites/{changeId}/answers"),
            new { siteName = "Vigo Hub" },
            Ct
        )).StatusCode.Should().Be(HttpStatusCode.OK);
        var upload = await SeedCleanUpload(factory, "new-evidence.pdf");
        (await client.PostAsJsonAsync(ItemPath(itemId, "bes-evidence/files"), new { fileUploadId = upload }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var resubmitted = await client.PostAsJsonAsync(ItemPath(itemId, "resubmit"), ResubmitDeclaration, Ct);

        resubmitted.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = await StoredItem(factory, itemId);
        item.Status.Should().Be(ChangeItemStatus.Updated);
        item.SiteName.Should().Be("Lisbon Recycling");
        item.Answers.SiteName.Should().Be("Lisbon Recycling");
        item.Answers.RejectedLoadsArrangements.Should().Be("Returned by sea.");
        item.Answers.Country.Should().Be("India");
        item.Answers.InterimSites.Single().SiteName.Should().Be("Vigo Hub");
        var request = (
            await factory
                .Services.GetRequiredService<IChangeRequestPersistence>()
                .ListForRegistrationAsync(Org, RegistrationId, MaterialType.Plastic, Ct)
        ).Single();
        request.ChargePence.Should().Be(32800);
        item.ChargePence.Should().BeNull();
        await caseWorking
            .Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Is<ChangeRequestSite>(s => s.ItemId.ToString() == itemId),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Is<ChangeRequestQueryResponse>(r =>
                    r.Site["siteName"] == "Lisbon Recycling"
                    && r.Site["rejectedLoadsArrangements"] == "Returned by sea."
                    && r.InterimSites.Single().ChangeId == changeId
                    && r.InterimSites.Single().Changes["siteName"] == "Vigo Hub"
                    && r.NewBesFiles.Single().Filename == "new-evidence.pdf"
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData("country", "\"Spain\"")]
    [InlineData("coordinates", "\"1, 2\"")]
    [InlineData("operationCodes", "[\"R4\"]")]
    [InlineData("baselCodes", "[\"B3020\"]")]
    [InlineData("conditionsOfExport", "true")]
    public async Task NewApprovedOrsQuery_ALockedField_Returns422(string field, string json)
    {
        var (factory, _) = QueryFactory(this);
        using var __ = factory;
        using var client = FrontendClient(factory);
        var (itemId, _) = await QueriedNewApprovedOrs(factory);

        var response = await client.PatchAsync(
            ItemPath(itemId, "answers"),
            new StringContent($"{{\"{field}\":{json}}}", System.Text.Encoding.UTF8, "application/json"),
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await StoredItem(factory, itemId)).Answers.Country.Should().Be("India");
    }

    [Fact]
    public async Task NewApprovedOrsQuery_AnExistingBesFile_CannotBeRemoved()
    {
        var (factory, _) = QueryFactory(this);
        using var __ = factory;
        using var client = FrontendClient(factory);
        var (itemId, _) = await QueriedNewApprovedOrs(factory);

        var response = await client.DeleteAsync(ItemPath(itemId, "bes-evidence/files/file-evidence.pdf"), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task NewOrsQuery_NothingChanged_Returns422()
    {
        var (factory, caseWorking) = QueryFactory(this);
        using var _ = factory;
        using var client = FrontendClient(factory);
        var (itemId, _) = await QueriedNewApprovedOrs(factory);

        var response = await client.PostAsJsonAsync(ItemPath(itemId, "resubmit"), ResubmitDeclaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        await caseWorking
            .DidNotReceiveWithAnyArgs()
            .ResumeChangeRequestItemFromQueryAsync(default!, default!, default!, Ct);
    }

    // A registration-only operator (no accreditation) answers a query on a new registered ORS.
    [Fact]
    public async Task NewRegisteredOrsQuery_ForARegistrationOnlyOperator_ChangesItsDetailsAndResubmits()
    {
        var (factory, caseWorking) = QueryFactory(this);
        using var _ = factory;
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await CompleteNewSite(client);
        await SubmitAndQuery(factory);

        var patched = await client.PatchAsJsonAsync(
            ItemPath(itemId, "answers"),
            new { contactName = "Rui Costa", stateOrRegion = "Lisboa" },
            Ct
        );
        patched.StatusCode.Should().Be(HttpStatusCode.OK);
        var query = ItemIn(await Json(patched), itemId).GetProperty("query");
        query.GetProperty("editableFields").EnumerateArray().Select(f => f.GetString())
            .Should().NotContain(["rejectedLoadsArrangements", "besEvidence"]);
        var resubmitted = await client.PostAsJsonAsync(ItemPath(itemId, "resubmit"), ResubmitDeclaration, Ct);

        resubmitted.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = await StoredItem(factory, itemId);
        item.Status.Should().Be(ChangeItemStatus.Updated);
        item.Answers.ContactName.Should().Be("Rui Costa");
        item.Answers.StateOrRegion.Should().Be("Lisboa");
        await caseWorking
            .Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Any<ChangeRequestSite>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Is<ChangeRequestQueryResponse>(r =>
                    r.Site.Count == 2 && r.Site["contactName"] == "Rui Costa" && r.Site["stateOrRegion"] == "Lisboa"
                ),
                Arg.Any<CancellationToken>()
            );
    }

    // RA-667 task 014: the same locked fields as a New approved ORS, for a registration-only operator.
    [Theory]
    [InlineData("country", "\"Spain\"")]
    [InlineData("coordinates", "\"1, 2\"")]
    [InlineData("operationCodes", "[\"R4\"]")]
    [InlineData("conditionsOfExport", "true")]
    public async Task NewRegisteredOrsQuery_ForARegistrationOnlyOperator_ALockedField_Returns422(
        string field,
        string json
    )
    {
        var (factory, _) = QueryFactory(this);
        using var __ = factory;
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await CompleteNewSite(client);
        await SubmitAndQuery(factory);
        var before = (await StoredItem(factory, itemId)).Answers.Country;

        var response = await client.PatchAsync(
            ItemPath(itemId, "answers"),
            new StringContent($"{{\"{field}\":{json}}}", System.Text.Encoding.UTF8, "application/json"),
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await StoredItem(factory, itemId)).Answers.Country.Should().Be(before);
    }

    [Fact]
    public async Task NewRegisteredOrsQuery_HasNoRejectedLoadsOrBesToAnswer()
    {
        var (factory, _) = QueryFactory(this);
        using var __ = factory;
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await CompleteNewSite(client);
        await SubmitAndQuery(factory);
        var upload = await SeedCleanUpload(factory, "evidence.pdf");

        (await client.PatchAsJsonAsync(ItemPath(itemId, "answers"), new { rejectedLoadsArrangements = "Back." }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await client.PostAsJsonAsync(ItemPath(itemId, "bes-evidence/files"), new { fileUploadId = upload }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await client.PatchAsJsonAsync(
            ItemPath(itemId, $"interim-sites/{Guid.NewGuid()}/answers"),
            new { siteName = "X" },
            Ct
        )).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    // RA-856 AC02B: a queried new approved ORS: the operator adds an interim site in the response, takes one back, removes one
    // the ORS was submitted with (restoring it again), and the resubmit sends the interim sites whole.
    [Fact]
    public async Task NewApprovedOrsQuery_AddsAndRemovesInterimSites_AndResubmitsThem()
    {
        var (factory, caseWorking) = QueryFactory(this);
        using var _ = factory;
        using var client = FrontendClient(factory);
        var (itemId, submittedChangeId) = await QueriedNewApprovedOrs(factory);

        (await client.PostAsJsonAsync(ItemPath(itemId, "interim-sites"), NewSiteInterim("Porto Depot"), Ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var added = (await StoredItem(factory, itemId)).InterimSiteChanges.Single(c => c.InQueryResponse);
        added.Proposed!.SiteName.Should().Be("Porto Depot");

        // A response's own addition is deleted outright; the one it was submitted with moves to the removed additions.
        (await client.DeleteAsync(ItemPath(itemId, $"interim-sites/{added.ChangeId}"), Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync(ItemPath(itemId, $"interim-sites/{submittedChangeId}"), Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await StoredItem(factory, itemId);
        stored.InterimSiteChanges.Should().BeEmpty();
        stored.Query!.RemovedAdditions.Single().ChangeId.Should().Be(submittedChangeId);

        (await client.PostAsJsonAsync(ItemPath(itemId, "resubmit"), ResubmitDeclaration, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        await caseWorking
            .Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Is<ChangeRequestSite>(s => s.ItemId.ToString() == itemId),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Is<ChangeRequestQueryResponse>(r =>
                    r.RemovedInterimSites!.Single().ChangeId == submittedChangeId && r.AddedInterimSites == null
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task NewApprovedOrsQuery_ARemovedSubmittedInterimSite_CanBeRestored()
    {
        var (factory, _) = QueryFactory(this);
        using var __ = factory;
        using var client = FrontendClient(factory);
        var (itemId, submittedChangeId) = await QueriedNewApprovedOrs(factory);
        await client.DeleteAsync(ItemPath(itemId, $"interim-sites/{submittedChangeId}"), Ct);

        (await client.DeleteAsync(ItemPath(itemId, $"interim-sites/{submittedChangeId}"), Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var stored = await StoredItem(factory, itemId);
        stored.InterimSiteChanges.Single().ChangeId.Should().Be(submittedChangeId);
        stored.Query!.RemovedAdditions.Should().BeEmpty();
    }

    [Fact]
    public async Task NewRegisteredOrsQuery_CannotAddOrRemoveInterimSites()
    {
        var (factory, _) = QueryFactory(this);
        using var __ = factory;
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await CompleteNewSite(client);
        await SubmitAndQuery(factory);

        (await client.PostAsJsonAsync(ItemPath(itemId, "interim-sites"), NewSiteInterim("Porto Depot"), Ct))
            .StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await client.DeleteAsync(ItemPath(itemId, $"interim-sites/{Guid.NewGuid()}"), Ct))
            .StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task NewOrsQuery_AnItemThatIsNotQueried_Returns409()
    {
        var (factory, _) = QueryFactory(this);
        using var __ = factory;
        using var client = FrontendClient(factory);
        await SeedRegistration(factory);
        var itemId = await CompleteNewSite(client);

        (await client.PatchAsJsonAsync(ItemPath(itemId, "answers"), new { siteName = "Other" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.PatchAsJsonAsync(ItemPath(Guid.NewGuid().ToString(), "answers"), new { siteName = "Other" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
