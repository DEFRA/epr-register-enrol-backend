using EprRegisterEnrolBackend.AccreditationChanges;
using EprRegisterEnrolBackend.DomainModel.Entities;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// RA-659 task 007: after a grant, the registration view (the manage page's source for a registration-only operator)
// lists the new ORS as a Registered site valid from its grant date, with no valid-to date, and no longer as a new ORS
// in flight. A refused new ORS is not listed at all, and its ORS id stays used (Submit_NewOrssOnly_... gives the next
// new ORS the id after it, so a refused site added again gets a new id).
public sealed partial class RegistrationChangeRequestsEndpointTests
{
    [Fact]
    public async Task View_AfterAGrant_ListsTheNewOrsAsRegisteredFromTheGrantDate()
    {
        using var factory = Factory();
        using var client = FrontendClient(factory);
        var registration = await SeedRegistration(factory);
        var granted = Ors(registration.EntityId, "017", "Lisbon Plastics");
        granted.Origin = SiteOrigin.Operator;
        granted.RecordFirstApproval(
            new DateTime(2026, 5, 20, 0, 0, 0, DateTimeKind.Utc),
            FirstApprovalSource.RegisteredByChangeRequest
        );
        await SeedOrs(factory, granted, Ors(registration.EntityId, "004", "From ReEx"));
        var grantedRequest = NewSitesDraft(NewSiteItem(-1, "Lisbon Plastics", "017"));
        grantedRequest.Status = ChangeRequestStatus.Submitted;
        grantedRequest.Sites[0].Status = ChangeItemStatus.Approved;
        var refusedRequest = NewSitesDraft(NewSiteItem(-1, "Porto Plastics", "018"));
        refusedRequest.Status = ChangeRequestStatus.Submitted;
        refusedRequest.Sites[0].Status = ChangeItemStatus.Rejected;
        await SeedRequests(factory, grantedRequest, refusedRequest);

        var view = await GetView(client);

        var sites = view.GetProperty("sites").EnumerateArray().ToList();
        sites.Select(s => (s.GetProperty("orsId").GetString(), s.GetProperty("accreditationStatus").GetString()))
            .Should()
            .Equal(("004", "Registered"), ("017", "Registered"));
        var site = sites[1].GetProperty("site");
        site.GetProperty("validFrom")
            .GetString()
            .Should()
            .Be(SiteApprovalDate.Format(new DateTime(2026, 5, 20, 0, 0, 0, DateTimeKind.Utc)));
        site.GetProperty("selected").GetBoolean().Should().BeFalse();
        sites[0].GetProperty("site").GetProperty("validFrom").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        view.GetProperty("pendingOrsIds").GetArrayLength().Should().Be(0);
    }
}
