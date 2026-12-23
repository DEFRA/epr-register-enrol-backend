using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel.Migration;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Test.DomainModel.Migration;

/// <summary>
/// RA-872: which Case Management work items hold an interim site the migration renumbered, and under which site id:
/// each holding application's own work item, and each of its change request site items for the same ORS. The ORS is
/// the one the renumbering names by its model entity id, never by ORS ID, which several ORSs can lack.
/// </summary>
public sealed class InterimSiteRenumberingWorkItemsTests
{
    private static readonly Guid ApplicationWorkItem = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01");
    private static readonly Guid ChangeWorkItem = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a02");
    private static readonly Guid OtherApplicationWorkItem = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a03");

    // The model ORS the renumbering is for, and another.
    private static readonly ObjectId Renumbered = ObjectId.GenerateNewId();
    private static readonly ObjectId Other = ObjectId.GenerateNewId();

    private static readonly Dictionary<ObjectId, IReadOnlySet<int>> NoModelEntries = [];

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

    /// <summary>A legacy ORS, stamped with the model ORS it maps to when it has an ORS ID, as the migration does.</summary>
    private static OverseasSiteModel Ors(int siteId, string? orsId, ObjectId? entityId, params InterimSiteModel[] interims) =>
        new()
        {
            SiteId = siteId,
            OrsId = orsId,
            OverseasSiteEntityId = entityId,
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
            OverseasSiteId = Renumbered,
            OrsId = orsId,
            OldSiteNumber = "SN-0101",
            NewSiteNumber = "003",
            ApplicationIds = [.. holders.Select(h => h.Id!.Value)],
        };

    private static List<CaseManagementInterimSiteWorkItem> For(
        InterimSiteRenumbering renumbering,
        IReadOnlyList<AccreditationApplicationModel> holders,
        IReadOnlyList<AccreditationChangeRequest>? changeRequests = null,
        IReadOnlyDictionary<ObjectId, IReadOnlySet<int>>? modelEntries = null
    ) => InterimSiteRenumberingWorkItems.For(renumbering, holders, modelEntries ?? NoModelEntries, changeRequests ?? []);

    [Fact]
    public void For_TheHoldingApplicationsOwnWorkItem_NamesTheInterimSiteByItsId()
    {
        var application = Application(ApplicationWorkItem, Ors(1, "100", Renumbered, Interim(2, "SN-0101"), Interim(3, "001")));

        var workItem = Assert.Single(For(Renumbering("100", application), [application]));

        Assert.Equal(ApplicationWorkItem, workItem.WorkItemId);
        Assert.Equal([new CaseManagementInterimSite("2", "SN-0101", "003")], workItem.Sites);
    }

    [Fact]
    public void For_AChangeRequestItemForTheSameOrs_IsIncludedWithTheApplicationsSiteId()
    {
        var application = Application(null, Ors(1, "100", Renumbered, Interim(2, "SN-0101")));
        var request = Request(application, ChangeSite(1, ChangeWorkItem), ChangeSite(9, OtherApplicationWorkItem));

        var workItem = Assert.Single(For(Renumbering("100", application), [application], [request]));

        Assert.Equal(ChangeWorkItem, workItem.WorkItemId);
        Assert.Equal("2", Assert.Single(workItem.Sites).SiteId);
    }

    [Fact]
    public void For_AChangeRequestItemNotYetSubmitted_IsLeftOut()
    {
        var application = Application(null, Ors(1, "100", Renumbered, Interim(2, "SN-0101")));

        Assert.Empty(For(Renumbering("100", application), [application], [Request(application, ChangeSite(1, null))]));
    }

    [Fact]
    public void For_AChangeRequestOfAnotherAccreditation_IsLeftOut()
    {
        var application = Application(ApplicationWorkItem, Ors(1, "100", Renumbered, Interim(2, "SN-0101")));
        var other = Application(null, Ors(1, "100", Renumbered));

        var workItems = For(Renumbering("100", application), [application], [Request(other, ChangeSite(1, ChangeWorkItem))]);

        Assert.Equal([ApplicationWorkItem], workItems.Select(w => w.WorkItemId));
    }

    [Fact]
    public void For_TheSameOldNumberOnAnotherOrs_IsLeftAlone()
    {
        // The migration renumbers a legacy number per ORS; only the renumbering's ORS is concerned.
        var application = Application(
            ApplicationWorkItem,
            Ors(1, "100", Other, Interim(2, "SN-0101")),
            Ors(4, "200", Renumbered, Interim(5, "SN-0101"))
        );

        Assert.Equal("5", Assert.Single(Assert.Single(For(Renumbering("200", application), [application])).Sites).SiteId);
    }

    [Fact]
    public void For_TwoOrssWithNoOrsId_OnlyTheRenumberedOnesSiteIsSent()
    {
        // Neither carries an ORS ID, so neither is stamped; the model application's entries say which is which.
        var application = Application(
            ApplicationWorkItem,
            Ors(1, null, null, Interim(2, "005")),
            Ors(4, null, null, Interim(5, "005"))
        );
        var renumbering = Renumbering(null, application);
        renumbering.OldSiteNumber = "005";
        var modelEntries = new Dictionary<ObjectId, IReadOnlySet<int>> { [application.Id!.Value] = new HashSet<int> { 4 } };

        var workItem = Assert.Single(For(renumbering, [application], modelEntries: modelEntries));

        Assert.Equal([new CaseManagementInterimSite("5", "005", "003")], workItem.Sites);
    }

    [Fact]
    public void For_AnOrsWithNoOrsIdAndNoModelEntry_IsNotGuessed()
    {
        var application = Application(ApplicationWorkItem, Ors(1, null, null, Interim(2, "SN-0101")));

        Assert.Empty(For(Renumbering(null, application), [application]));
    }

    [Fact]
    public void For_TheMirroredSingleInterimSite_IsFoundToo()
    {
        var ors = Ors(1, "100", Renumbered);
        ors.InterimSite = Interim(2, "sn-0101");
        var application = Application(ApplicationWorkItem, ors);

        Assert.Equal("2", Assert.Single(Assert.Single(For(Renumbering("100", application), [application])).Sites).SiteId);
    }

    [Fact]
    public void For_EachHolderWithItsOwnSiteId_GetsItsOwnWorkItem()
    {
        var first = Application(ApplicationWorkItem, Ors(1, "100", Renumbered, Interim(2, "SN-0101")));
        var second = Application(OtherApplicationWorkItem, Ors(7, "100", Renumbered, Interim(8, "SN-0101")));

        var workItems = For(Renumbering("100", first, second), [first, second]);

        Assert.Equal(2, workItems.Count);
        Assert.Equal("8", Assert.Single(workItems.Single(w => w.WorkItemId == OtherApplicationWorkItem).Sites).SiteId);
    }

    [Fact]
    public void For_AnOrsTheApplicationDidNotSelect_IsStillSentToItsOwnWorkItem()
    {
        // Selected is not a safe guide to what a work item holds (a withdrawn ORS stays on an approved item), so every
        // work item that covered the ORS is named; Case Management leaves alone a site an item does not hold.
        var ors = Ors(1, "100", Renumbered, Interim(2, "SN-0101"));
        ors.Selected = false;
        var application = Application(ApplicationWorkItem, ors);

        var workItems = For(Renumbering("100", application), [application], [Request(application, ChangeSite(1, ChangeWorkItem))]);

        Assert.Equal([ApplicationWorkItem, ChangeWorkItem], workItems.Select(w => w.WorkItemId));
    }

    [Fact]
    public void For_AHolderWithNoWorkItemAndNoChangeRequests_NamesNothing()
    {
        var application = Application(null, Ors(1, "100", Renumbered, Interim(2, "SN-0101")));

        Assert.Empty(For(Renumbering("100", application), [application]));
    }
}
