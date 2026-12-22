using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel.Migration;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Test.DomainModel.Migration;

/// <summary>
/// RA-872: which Case Management work items hold an interim site the migration renumbered, and under which site id:
/// each holding application's own work item, and each of its change request site items for the same ORS.
/// </summary>
public sealed class InterimSiteRenumberingWorkItemsTests
{
    private static readonly Guid ApplicationWorkItem = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01");
    private static readonly Guid ChangeWorkItem = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a02");
    private static readonly Guid OtherApplicationWorkItem = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a03");

    private static InterimSiteModel Interim(int siteId, string number) =>
        new()
        {
            SiteId = siteId,
            SiteNumber = number,
            Country = "Austria",
            SiteName = "Graz Transfer Hub",
            AddressLine1 = "1 Strasse",
            TownOrCity = "Graz",
            ContactName = "Contact",
            ContactEmail = "contact@example.com",
            ContactPhone = "000",
        };

    private static OverseasSiteModel Ors(int siteId, string? orsId, params InterimSiteModel[] interims) =>
        new()
        {
            SiteId = siteId,
            OrsId = orsId,
            SiteName = $"ORS {siteId}",
            InterimSites = [.. interims],
        };

    private static AccreditationApplicationModel Application(Guid? workItemId, params OverseasSiteModel[] sites) =>
        new()
        {
            Id = ObjectId.GenerateNewId(),
            OrganisationId = "org-1",
            Year = 2027,
            MaterialType = MaterialType.Plastic,
            CaseManagementWorkItemId = workItemId,
            OverseasSites = new AccreditationApplicationOverseasSites { Sites = [.. sites] },
        };

    private static AccreditationChangeRequest Request(AccreditationApplicationModel accreditation, params ChangeRequestSite[] sites) =>
        new()
        {
            OrganisationId = "org-1",
            ApplicationId = accreditation.Id!.Value.ToString(),
            MaterialType = MaterialType.Plastic,
            Year = 2027,
            Sites = [.. sites],
        };

    private static ChangeRequestSite ChangeSite(int siteId, Guid? workItemId) =>
        new()
        {
            SiteId = siteId,
            SiteName = $"ORS {siteId}",
            CaseManagementWorkItemId = workItemId,
        };

    private static InterimSiteRenumbering Renumbering(string? orsId, params AccreditationApplicationModel[] holders) =>
        new()
        {
            ReExRegistrationId = "reex-1",
            RegistrationId = ObjectId.GenerateNewId(),
            OverseasSiteId = ObjectId.GenerateNewId(),
            OrsId = orsId,
            OldSiteNumber = "SN-0101",
            NewSiteNumber = "003",
            ApplicationIds = [.. holders.Select(h => h.Id!.Value)],
        };

    [Fact]
    public void For_TheHoldingApplicationsOwnWorkItem_NamesTheInterimSiteByItsId()
    {
        var application = Application(ApplicationWorkItem, Ors(1, "100", Interim(2, "SN-0101"), Interim(3, "001")));

        var workItems = InterimSiteRenumberingWorkItems.For(Renumbering("100", application), [application], []);

        var workItem = Assert.Single(workItems);
        Assert.Equal(ApplicationWorkItem, workItem.WorkItemId);
        Assert.Equal([new CaseManagementInterimSite("2", "SN-0101", "003")], workItem.Sites);
    }

    [Fact]
    public void For_AChangeRequestItemForTheSameOrs_IsIncludedWithTheApplicationsSiteId()
    {
        var application = Application(null, Ors(1, "100", Interim(2, "SN-0101")));
        var request = Request(application, ChangeSite(1, ChangeWorkItem), ChangeSite(9, OtherApplicationWorkItem));

        var workItems = InterimSiteRenumberingWorkItems.For(Renumbering("100", application), [application], [request]);

        var workItem = Assert.Single(workItems);
        Assert.Equal(ChangeWorkItem, workItem.WorkItemId);
        Assert.Equal("2", Assert.Single(workItem.Sites).SiteId);
    }

    [Fact]
    public void For_AChangeRequestItemNotYetSubmitted_IsLeftOut()
    {
        var application = Application(null, Ors(1, "100", Interim(2, "SN-0101")));

        var workItems = InterimSiteRenumberingWorkItems.For(
            Renumbering("100", application),
            [application],
            [Request(application, ChangeSite(1, null))]
        );

        Assert.Empty(workItems);
    }

    [Fact]
    public void For_AChangeRequestOfAnotherAccreditation_IsLeftOut()
    {
        var application = Application(ApplicationWorkItem, Ors(1, "100", Interim(2, "SN-0101")));
        var other = Application(null, Ors(1, "100"));

        var workItems = InterimSiteRenumberingWorkItems.For(
            Renumbering("100", application),
            [application],
            [Request(other, ChangeSite(1, ChangeWorkItem))]
        );

        Assert.Equal([ApplicationWorkItem], workItems.Select(w => w.WorkItemId));
    }

    [Fact]
    public void For_TheSameOldNumberOnAnotherOrs_IsLeftAlone()
    {
        // The migration renumbers a legacy number per ORS; only the item's ORS is concerned.
        var application = Application(ApplicationWorkItem, Ors(1, "100", Interim(2, "SN-0101")), Ors(4, "200", Interim(5, "SN-0101")));

        var workItems = InterimSiteRenumberingWorkItems.For(Renumbering("200", application), [application], []);

        Assert.Equal("5", Assert.Single(Assert.Single(workItems).Sites).SiteId);
    }

    [Fact]
    public void For_TheMirroredSingleInterimSite_IsFoundToo()
    {
        var ors = Ors(1, "100");
        ors.InterimSite = Interim(2, "sn-0101");
        var application = Application(ApplicationWorkItem, ors);

        var workItems = InterimSiteRenumberingWorkItems.For(Renumbering("100", application), [application], []);

        Assert.Equal("2", Assert.Single(Assert.Single(workItems).Sites).SiteId);
    }

    [Fact]
    public void For_EachHolderWithItsOwnSiteId_GetsItsOwnWorkItem()
    {
        var first = Application(ApplicationWorkItem, Ors(1, "100", Interim(2, "SN-0101")));
        var second = Application(OtherApplicationWorkItem, Ors(7, "100", Interim(8, "SN-0101")));

        var workItems = InterimSiteRenumberingWorkItems.For(Renumbering("100", first, second), [first, second], []);

        Assert.Equal(2, workItems.Count);
        Assert.Equal("8", Assert.Single(workItems.Single(w => w.WorkItemId == OtherApplicationWorkItem).Sites).SiteId);
    }

    [Fact]
    public void For_AHolderWithNoWorkItemAndNoChangeRequests_NamesNothing()
    {
        var application = Application(null, Ors(1, "100", Interim(2, "SN-0101")));

        Assert.Empty(InterimSiteRenumberingWorkItems.For(Renumbering("100", application), [application], []));
    }
}
