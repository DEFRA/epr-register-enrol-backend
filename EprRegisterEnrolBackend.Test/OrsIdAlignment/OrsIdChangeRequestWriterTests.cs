using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.OrsIdAlignment;
using FluentAssertions;
using MongoDB.Driver;
using NSubstitute;

namespace EprRegisterEnrolBackend.Test.OrsIdAlignment;

// RA-867: an alignment's new IDs written to the open in-year change requests, so their grants still find the site.
public class OrsIdChangeRequestWriterTests
{
    private readonly IChangeRequestPersistence _persistence = Substitute.For<IChangeRequestPersistence>();
    private readonly IClientSessionHandle _session = Substitute.For<IClientSessionHandle>();

    public OrsIdChangeRequestWriterTests() =>
        _persistence.UpdateAsync(default!, default, default).ReturnsForAnyArgs(true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ChangeRequestSite Item(
        string changeType,
        int siteId,
        string? orsId,
        ChangeItemStatus status = ChangeItemStatus.Submitted,
        bool? selected = true
    ) =>
        new()
        {
            ChangeType = changeType,
            SiteId = siteId,
            OrsId = orsId,
            SiteName = "Site",
            Status = status,
            Selected = selected,
        };

    private static AccreditationChangeRequest Request(params ChangeRequestSite[] sites) =>
        new()
        {
            OrganisationId = "org-1",
            RegistrationId = "reg-1",
            MaterialType = MaterialType.Plastic,
            Year = 2027,
            Sites = [.. sites],
        };

    private Task WriteAsync(AccreditationChangeRequest[] requests, params (string Old, string New)[] changes) =>
        OrsIdChangeRequestWriter.WriteAsync(
            _persistence,
            requests,
            changes.ToDictionary(c => c.Old, c => c.New),
            _session,
            Ct
        );

    [Fact]
    public async Task WriteAsync_GivesAnAccreditedSitesItemTheNewId_AndKeepsItsSiteId()
    {
        var update = Item(AccreditationChangeRequest.UpdateOverseasSiteChangeType, 7, "007");
        var withdraw = Item(AccreditationChangeRequest.WithdrawOverseasSiteChangeType, 7, "007");
        var request = Request(update, withdraw);

        await WriteAsync([request], ("007", "003"));

        update.Should().BeEquivalentTo(new { SiteId = 7, OrsId = "003" });
        withdraw.Should().BeEquivalentTo(new { SiteId = 7, OrsId = "003" });
        await _persistence.Received(1).UpdateAsync(request, Ct, _session);
    }

    [Fact]
    public async Task WriteAsync_GivesARegistrationOnlyItemTheNewSiteIdToo()
    {
        var registered = Item(AccreditationChangeRequest.UpdateOverseasSiteChangeType, 7, "007", selected: false);

        await WriteAsync([Request(registered)], ("007", "003"));

        registered.Should().BeEquivalentTo(new { SiteId = 3, OrsId = "003" });
    }

    [Fact]
    public async Task WriteAsync_LeavesClosedItemsNewSitesAndOtherIdsAlone()
    {
        var granted = Item(AccreditationChangeRequest.UpdateOverseasSiteChangeType, 7, "007", ChangeItemStatus.Approved);
        var newSite = Item(AccreditationChangeRequest.AddNewOverseasSiteChangeType, 90, "007", ChangeItemStatus.InProgress);
        var other = Item(AccreditationChangeRequest.UpdateOverseasSiteChangeType, 2, "002");
        var request = Request(granted, newSite, other);

        await WriteAsync([request], ("007", "003"));

        request.Sites.Select(s => s.OrsId).Should().Equal("007", "007", "002");
        await _persistence.DidNotReceiveWithAnyArgs().UpdateAsync(default!, Ct, default);
    }

    [Fact]
    public async Task WriteAsync_RefusesAConcurrentChangeToARequest()
    {
        _persistence.UpdateAsync(default!, default, default).ReturnsForAnyArgs(false);

        var write = () => WriteAsync([Request(Item(AccreditationChangeRequest.UpdateOverseasSiteChangeType, 7, "007"))], ("007", "003"));

        (await write.Should().ThrowAsync<OrsIdAlignmentRefusedException>()).Which.Problem.Code.Should().Be("concurrent_change");
    }
}
