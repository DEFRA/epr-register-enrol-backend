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

// RA-856: the operator's response to a query on an update of a registered ORS, which is on no accreditation. As for a
// new registered ORS (RA-667), it is answered on the registration's item routes and has no rejected loads, BES evidence
// or interim sites to answer. Unlike a new ORS, the response is kept beside what the update proposes, not over it.
public sealed partial class RegistrationChangeRequestsEndpointTests
{
    // An update of registered ORS 004 that proposes a new name, submitted and then queried by the regulator.
    private async Task<(WebApplicationFactory<Program> Factory, ICaseWorkingApiAdapter CaseWorking, HttpClient Client, string ItemId)>
        QueriedRegisteredUpdate()
    {
        var (factory, caseWorking) = QueryFactory(this);
        var client = FrontendClient(factory);
        var registration = await SeedRegistration(factory);
        await SeedOrs(factory, Ors(registration.EntityId, "004", "Porto Plastics"));
        (await client.PostAsync($"{SiteUpdatePath}/4", null, Ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.PatchAsJsonAsync($"{SiteUpdatePath}/4", new { siteName = "Porto Renamed" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var store = factory.Services.GetRequiredService<IChangeRequestPersistence>();
        var request = (await StoredDraft(factory))!;
        request.Status = ChangeRequestStatus.Submitted;
        request.SubmittedAt = new DateTime(Year, 8, 1, 9, 0, 0, DateTimeKind.Utc);
        request.SubmittedBy = new SubmittedByModel { FullName = "Sam Patel", JobTitle = "Director", Email = "sam@example.com" };
        var item = request.Sites.Single();
        item.Status = ChangeItemStatus.Queried;
        item.CaseManagementWorkItemId = Guid.NewGuid();
        item.Query = new ItemQuery
        {
            QueryNote = "Please confirm the contact.",
            AnswersAtQuery = QueriedItemRules.Clone(item.Answers),
        };
        (await store.UpdateAsync(request, Ct)).Should().BeTrue();
        return (factory, caseWorking, client, item.ItemId.ToString());
    }

    [Fact]
    public async Task RegisteredUpdateQuery_AnAnswer_IsKeptBesideTheProposal_AndEditsNoRejectedLoadsOrBes()
    {
        var (factory, _, client, itemId) = await QueriedRegisteredUpdate();
        using var _ = factory;

        var patched = await client.PatchAsJsonAsync(ItemPath(itemId, "answers"), new { contactName = "Marta Silva" }, Ct);

        patched.StatusCode.Should().Be(HttpStatusCode.OK);
        var view = ItemIn(await Json(patched), itemId);
        view.GetProperty("effective").GetProperty("contactName").GetString().Should().Be("Marta Silva");
        // Over what the update proposes, not what the ORS holds.
        view.GetProperty("effective").GetProperty("siteName").GetString().Should().Be("Porto Renamed");
        view.GetProperty("query")
            .GetProperty("editableFields")
            .EnumerateArray()
            .Select(f => f.GetString())
            .Should()
            .Contain(["siteName", "contactName"])
            .And.NotContain(["rejectedLoadsArrangements", "besEvidence"]);
        var item = await StoredItem(factory, itemId);
        item.Answers.ContactName.Should().Be("Marta Silva");
        item.Proposed!.SiteName.Should().Be("Porto Renamed");
        item.Proposed.ContactName.Should().NotBe("Marta Silva");
    }

    [Fact]
    public async Task RegisteredUpdateQuery_AnAnswerThatIsWhatTheUpdateProposes_IsNotAnAnswer()
    {
        var (factory, _, client, itemId) = await QueriedRegisteredUpdate();
        using var _ = factory;

        (await client.PatchAsJsonAsync(ItemPath(itemId, "answers"), new { siteName = "Porto Renamed" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await StoredItem(factory, itemId)).Answers.SiteName.Should().BeNull();
    }

    [Fact]
    public async Task RegisteredUpdateQuery_RejectedLoads_Returns422()
    {
        var (factory, _, client, itemId) = await QueriedRegisteredUpdate();
        using var _ = factory;

        (await client.PatchAsJsonAsync(ItemPath(itemId, "answers"), new { rejectedLoadsArrangements = "By sea." }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task RegisteredUpdateQuery_BesEvidence_Returns422()
    {
        var (factory, _, client, itemId) = await QueriedRegisteredUpdate();
        using var _ = factory;
        var upload = await SeedCleanUpload(factory, "evidence.pdf");

        (await client.PostAsJsonAsync(ItemPath(itemId, "bes-evidence/files"), new { fileUploadId = upload }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task RegisteredUpdateQuery_ALockedField_Returns422()
    {
        var (factory, _, client, itemId) = await QueriedRegisteredUpdate();
        using var _ = factory;

        (await client.PatchAsync(
            ItemPath(itemId, "answers"),
            new StringContent("{\"country\":\"Spain\"}", System.Text.Encoding.UTF8, "application/json"),
            Ct
        )).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task RegisteredUpdateQuery_Resubmit_SendsTheResponse_AndMarksTheItemUpdated()
    {
        var (factory, caseWorking, client, itemId) = await QueriedRegisteredUpdate();
        using var _ = factory;
        await client.PatchAsJsonAsync(ItemPath(itemId, "answers"), new { contactName = "Marta Silva" }, Ct);

        var resubmitted = await client.PostAsJsonAsync(ItemPath(itemId, "resubmit"), ResubmitDeclaration, Ct);

        resubmitted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredItem(factory, itemId)).Status.Should().Be(ChangeItemStatus.Updated);
        await caseWorking
            .Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Is<ChangeRequestSite>(s => s.IsRegisteredUpdate && s.ItemId.ToString() == itemId),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Is<ChangeRequestQueryResponse>(r => r.Site.Count == 1 && r.Site["contactName"] == "Marta Silva"),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task RegisteredUpdateQuery_NothingChanged_Returns422()
    {
        var (factory, caseWorking, client, itemId) = await QueriedRegisteredUpdate();
        using var _ = factory;

        (await client.PostAsJsonAsync(ItemPath(itemId, "resubmit"), ResubmitDeclaration, Ct))
            .StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        await caseWorking
            .DidNotReceiveWithAnyArgs()
            .ResumeChangeRequestItemFromQueryAsync(default!, default!, default!, Ct);
    }
}
