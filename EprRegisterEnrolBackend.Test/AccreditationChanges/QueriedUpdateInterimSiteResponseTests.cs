using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Adapters;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Startup;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DevSeed;
using FluentAssertions;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-856 AC02B: the operator adds, changes and removes interim sites in their response to a query on an update of an
// approved ORS. Org 50019's ORS 901914 (Rotterdam) has an interim site; the update proposes a new name.
public sealed class QueriedUpdateInterimSiteResponseTests : IDisposable
{
    private const int Year = 2026;
    private const int SiteId = 901914;
    private static readonly string Org = DevExporterOrg.InYearChange.OrganisationId;
    private static readonly string AppId = DevExporterAccreditationSeedService
        .ApplicationIdFor(DevExporterOrg.InYearChange, Year)
        .ToString();
    private static readonly string Base = $"/api/v1/accreditation-changes/{Org}/{AppId}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly AccreditationChangeTestFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _workItemId = Guid.NewGuid();
    private readonly AccreditationApplicationModel _accreditation;

    public QueriedUpdateInterimSiteResponseTests()
    {
        _factory = new AccreditationChangeTestFactory();
        _accreditation = DevExporterAccreditationSeedService.ExporterAccreditation(DevExporterOrg.InYearChange, Year);
        _factory.FakePersistence.Seed(_accreditation);
        _factory.MockCaseWorkingAdapter
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Any<ChangeRequestSite>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Any<ChangeRequestQueryResponse>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ResumeFromQueryResult(true));
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private OverseasSiteModel Site => _accreditation.OverseasSites!.Sites.Single(s => s.SiteId == SiteId);

    private InterimSiteModel Interim => Site.InterimSites.First(s => s.RemovedAt is null);

    private ChangeRequestSite Item() =>
        _factory.FakeChangeRequests.All.SelectMany(r => r.Sites).Single(s => s.CaseManagementWorkItemId == _workItemId);

    private string ItemUrl(string suffix) => $"{Base}/items/{Item().ItemId}/{suffix}";

    private static object Declaration => new { fullName = "Jane Smith", jobTitle = "Director" };

    private static object NewInterim =>
        new
        {
            country = "Spain",
            siteName = "Valencia Interim",
            addressLine1 = "1 Calle Mayor",
            townOrCity = "Valencia",
            contactName = "Ana Lopez",
            contactEmail = "ana@example.com",
            contactPhone = "+34 600 000 000",
            operationCodes = new[] { "R12" },
        };

    private void SeedRequest(InterimSiteChange? change = null)
    {
        var current = OverseasSiteDetails.From(Site);
        _factory.FakeChangeRequests.Seed(
            new AccreditationChangeRequest
            {
                OrganisationId = Org,
                ApplicationId = AppId,
                RegistrationId = DevExporterOrg.InYearChange.RegistrationId.ToString(),
                MaterialType = MaterialType.Plastic,
                Year = Year,
                Status = ChangeRequestStatus.Submitted,
                SubmittedAt = new DateTime(2026, 5, 1, 9, 0, 0, DateTimeKind.Utc),
                SubmittedBy = new SubmittedByModel { FullName = "Sam Patel", JobTitle = "Director", Email = "sam@example.com" },
                Sites =
                [
                    new ChangeRequestSite
                    {
                        ChangeType = AccreditationChangeRequest.UpdateOverseasSiteChangeType,
                        SiteId = SiteId,
                        OrsId = "009",
                        SiteName = "Rotterdam",
                        Status = ChangeItemStatus.Submitted,
                        CaseManagementWorkItemId = _workItemId,
                        Previous = current,
                        Proposed = current with { SiteName = "Rotterdam Renamed" },
                        InterimSiteChanges = change is null ? [] : [change],
                    },
                ],
            }
        );
    }

    private async Task Queried(InterimSiteChange? change = null)
    {
        if (!_factory.FakeChangeRequests.All.Any())
            SeedRequest(change);
        (await _client.PostAsJsonAsync(
            "/" + QueriedItemEndpoints.QueryRoute.Replace("{workItemId}", _workItemId.ToString()),
            new { note = "Please check the interim sites." },
            Ct
        )).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<Guid> AddInterim()
    {
        var response = await _client.PostAsJsonAsync(ItemUrl("interim-sites"), NewInterim, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return Item().InterimSiteChanges.Single(c => c.Action == InterimSiteChangeAction.Add).ChangeId;
    }

    [Fact]
    public async Task AnInterimSiteAdded_IsHeldAsTheItemsOwnAdd_MarkedAsMadeInTheResponse()
    {
        await Queried();

        await AddInterim();

        var added = Item().InterimSiteChanges.Single();
        added.Action.Should().Be(InterimSiteChangeAction.Add);
        added.InQueryResponse.Should().BeTrue();
        added.Proposed!.SiteName.Should().Be("Valencia Interim");
        added.Proposed.OperationCodes.Should().Equal("R12");
    }

    [Fact]
    public async Task AnInterimSiteAdded_AppearsInTheQueryViewAsOneToUndo()
    {
        await Queried();
        var changeId = await AddInterim();

        var view = await (await _client.GetAsync($"{Base}", Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);

        var sites = view.ToString();
        sites.Should().Contain(changeId.ToString());
    }

    [Fact]
    public async Task AnInterimSiteAddedWithInvalidDetails_Returns400()
    {
        await Queried();

        var response = await _client.PostAsJsonAsync(
            ItemUrl("interim-sites"),
            new
            {
                country = "Spain",
                siteName = "",
                addressLine1 = "1 Calle Mayor",
                townOrCity = "Valencia",
                contactName = "Ana Lopez",
                contactEmail = "ana@example.com",
                contactPhone = "+34 600 000 000",
                operationCodes = new[] { "R3" },
            },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Item().InterimSiteChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task AnInterimSiteAdded_BeforeTheItemIsQueried_Returns409()
    {
        SeedRequest();
        var response = await _client.PostAsJsonAsync(ItemUrl("interim-sites"), NewInterim, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task AnInterimSiteTheOperatorAdded_CanBeDeletedAgain()
    {
        await Queried();
        var changeId = await AddInterim();

        var response = await _client.DeleteAsync(ItemUrl($"interim-sites/{changeId}"), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().InterimSiteChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task AnExistingInterimSite_CanBeRemoved_AndIsNoLongerAnswerable()
    {
        await Queried();

        var response = await _client.DeleteAsync(ItemUrl($"interim-sites/{Interim.SiteId}"), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var removal = Item().InterimSiteChanges.Single();
        removal.Action.Should().Be(InterimSiteChangeAction.Remove);
        removal.InterimSiteId.Should().Be(Interim.SiteId);
        removal.InQueryResponse.Should().BeTrue();
        (await _client.PatchAsJsonAsync(
            ItemUrl($"interim-sites/{Interim.SiteId}/answers"),
            new { contactName = "x" },
            Ct
        )).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task ARemovalOfAnInterimSite_CanBeUndone()
    {
        await Queried();
        await _client.DeleteAsync(ItemUrl($"interim-sites/{Interim.SiteId}"), Ct);
        var removalId = Item().InterimSiteChanges.Single().ChangeId;

        var response = await _client.DeleteAsync(ItemUrl($"interim-sites/{removalId}"), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().InterimSiteChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task RemovingAnInterimSiteTheUpdateChanges_ReplacesItsChange_AndUndoingBringsItBack()
    {
        var interim = Interim;
        var changed = InterimSiteDetails.From(interim) with { SiteName = "Renamed by the update" };
        await Queried(
            new InterimSiteChange
            {
                Action = InterimSiteChangeAction.Change,
                InterimSiteId = interim.SiteId,
                Previous = InterimSiteDetails.From(interim),
                Proposed = changed,
            }
        );

        await _client.DeleteAsync(ItemUrl($"interim-sites/{interim.SiteId}"), Ct);
        var removal = Item().InterimSiteChanges.Single();
        removal.Action.Should().Be(InterimSiteChangeAction.Remove);

        await _client.DeleteAsync(ItemUrl($"interim-sites/{removal.ChangeId}"), Ct);

        var restored = Item().InterimSiteChanges.Single();
        restored.Action.Should().Be(InterimSiteChangeAction.Change);
        restored.Proposed!.SiteName.Should().Be("Renamed by the update");
    }

    [Fact]
    public async Task AnUnknownInterimSite_Returns404()
    {
        await Queried();

        (await _client.DeleteAsync(ItemUrl("interim-sites/987654"), Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.DeleteAsync(ItemUrl($"interim-sites/{Guid.NewGuid()}"), Ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AnInterimSiteTheUpdateAdds_CanBeRemoved_AndTheRemovalUndone()
    {
        var addition = new InterimSiteChange
        {
            Action = InterimSiteChangeAction.Add,
            Proposed = InterimSiteDetails.From(Interim) with { SiteName = "Added by the update" },
        };
        await Queried(addition);

        await _client.DeleteAsync(ItemUrl($"interim-sites/{addition.ChangeId}"), Ct);

        Item().InterimSiteChanges.Should().BeEmpty("no grant adds it now");
        Item().Query!.RemovedAdditions.Single().ChangeId.Should().Be(addition.ChangeId);

        await _client.DeleteAsync(ItemUrl($"interim-sites/{addition.ChangeId}"), Ct);

        Item().InterimSiteChanges.Single().ChangeId.Should().Be(addition.ChangeId);
        Item().Query!.RemovedAdditions.Should().BeEmpty();
    }

    [Fact]
    public async Task AnExistingInterimSitesCountryAndRecyclingOperations_CannotBeChanged()
    {
        await Queried();

        var response = await _client.PatchAsJsonAsync(
            ItemUrl($"interim-sites/{Interim.SiteId}/answers"),
            new { country = "France", operationCodes = new[] { "R12", "R4" } },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        Item().Answers.InterimSites.Should().BeEmpty();
    }

    [Fact]
    public async Task AnExistingInterimSite_SentBackWithItsOwnCountryAndOperations_IsNotAChange()
    {
        await Queried();

        var response = await _client.PatchAsJsonAsync(
            ItemUrl($"interim-sites/{Interim.SiteId}/answers"),
            new
            {
                siteName = "Renamed",
                country = Interim.Country,
                operationCodes = Interim.OperationCodes,
            },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Item().Answers.InterimSites.Single().SiteName.Should().Be("Renamed");
    }

    [Fact]
    public async Task ASiteTheOperatorAdds_CanHaveItsCountryAndRecyclingOperationsChanged()
    {
        await Queried();
        var changeId = await AddInterim();

        var response = await _client.PatchAsJsonAsync(
            ItemUrl($"interim-sites/{changeId}/answers"),
            new { country = "France", operationCodes = new[] { "R12", "R4" } },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var answers = Item().Answers.InterimSites.Single();
        answers.Country.Should().Be("France");
        answers.OperationCodes.Should().BeEquivalentTo(["R12", "R4"]);
    }

    [Fact]
    public async Task AnInterimSitesRecyclingOperations_WithoutAnInterimCode_Return400()
    {
        await Queried();
        var changeId = await AddInterim();

        var response = await _client.PatchAsJsonAsync(
            ItemUrl($"interim-sites/{changeId}/answers"),
            new { operationCodes = new[] { "R3" } },
            Ct
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task TheOrssOwnCountry_StillCannotBeChanged()
    {
        await Queried();

        (await _client.PatchAsJsonAsync(ItemUrl("answers"), new { country = "Spain" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task Resubmit_WithOnlyAnInterimSiteAdded_SendsItWhole()
    {
        await Queried();
        var changeId = await AddInterim();

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Any<ChangeRequestSite>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Is<ChangeRequestQueryResponse>(r =>
                    r.AddedInterimSites!.Count == 1
                    && r.AddedInterimSites[0].ChangeId == changeId
                    && r.AddedInterimSites[0].Details.SiteName == "Valencia Interim"
                    && r.RemovedInterimSites == null
                    && r.InterimSites.Count == 0
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Resubmit_WithOnlyAnInterimSiteRemoved_SendsItsIdAndNumber()
    {
        await Queried();
        var interim = Interim;
        await _client.DeleteAsync(ItemUrl($"interim-sites/{interim.SiteId}"), Ct);

        var response = await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await _factory
            .MockCaseWorkingAdapter.Received(1)
            .ResumeChangeRequestItemFromQueryAsync(
                Arg.Any<ChangeRequestSite>(),
                Arg.Any<QuerySubmitterContactDetails>(),
                Arg.Is<ChangeRequestQueryResponse>(r =>
                    r.RemovedInterimSites!.Count == 1
                    && r.RemovedInterimSites[0].SiteId == interim.SiteId
                    && r.RemovedInterimSites[0].SiteNumber == interim.SiteNumber
                    && r.AddedInterimSites == null
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Resubmit_AfterEverythingIsUndone_IsNothingChanged()
    {
        await Queried();
        var changeId = await AddInterim();
        await _client.DeleteAsync(ItemUrl($"interim-sites/{changeId}"), Ct);

        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct))
            .StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task WhenTheItemIsQueriedAgain_WhatTheLastResponseDidIsNoLongerUndoable()
    {
        await Queried();
        await AddInterim();
        (await _client.PostAsJsonAsync(ItemUrl("resubmit"), Declaration, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        await Queried();

        var added = Item().InterimSiteChanges.Single();
        added.InQueryResponse.Should().BeFalse();
        Item().Query!.RemovedAdditions.Should().BeEmpty();
    }
}
