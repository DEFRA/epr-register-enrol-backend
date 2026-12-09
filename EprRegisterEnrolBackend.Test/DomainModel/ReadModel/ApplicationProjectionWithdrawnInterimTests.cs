using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.ReadModel;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.Test.DomainModel.ReadModel;

/// <summary>
/// RA-869 (PR #338 review, ayshashaikh): the ORS entity is shared across the registration's applications, but which
/// interim sites a withdrawal took is per-application. The projection's <c>WithdrawnInterimSiteIds</c> must therefore
/// come from each application's own interim entries, not from the shared ORS — otherwise one application's withdrawal
/// leaks onto another that holds the same ORS.
/// </summary>
public class ApplicationProjectionWithdrawnInterimTests
{
    private static readonly DateTime WithdrawnOn = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void WithdrawnInterimSiteIds_ComeFromThisApplication_NotTheSharedOrs()
    {
        // One ORS, shared by two applications, whose interim site 001 is withdrawn on the shared entity.
        var registrationId = ObjectId.GenerateNewId();
        var ors = DomainModelBuilders.OverseasSite(registrationId, "001", "001");
        ors.EntityId = ObjectId.GenerateNewId();
        ors.InterimSites[0].Status = InterimSiteStatus.Withdrawn;
        ors.InterimSites[0].RemovedAt = WithdrawnOn;

        // Application A's own withdrawal took the interim site; application B merely holds the same ORS.
        var withdrew = Project(registrationId, ors, legacySiteId: 11, InterimWithdrawalCause.WithParentOrs);
        var sharing = Project(registrationId, ors, legacySiteId: 31, InterimWithdrawalCause.None);

        Assert.Equal([11], SiteOf(withdrew).WithdrawnInterimSiteIds);
        // B sees the shared interim site as withdrawn, but it was not B's ORS withdrawal that took it, so B lists none —
        // the per-application behaviour the shared-ORS version got wrong.
        Assert.Empty(SiteOf(sharing).WithdrawnInterimSiteIds);
    }

    // RA-869 review (item 4): the list must rely on the per-application cause alone, not on the projected RemovedAt.
    // If A and B share an ORS, both withdraw it and B adds it back, the shared ORS interim is active again, so A — with
    // no overlay — projects RemovedAt as null; but A has not added it back, so A must still list it.
    [Fact]
    public void WithdrawnInterimSiteIds_RelyOnTheCause_NotTheProjectedRemovedAt()
    {
        var registrationId = ObjectId.GenerateNewId();
        var ors = DomainModelBuilders.OverseasSite(registrationId, "001", "001");
        ors.EntityId = ObjectId.GenerateNewId();
        // The shared ORS interim is active (another application added the ORS back): no RemovedAt.
        Assert.Equal(InterimSiteStatus.Active, ors.InterimSites[0].Status);
        Assert.Null(ors.InterimSites[0].RemovedAt);

        var stillWithdrawn = Project(registrationId, ors, legacySiteId: 11, InterimWithdrawalCause.WithParentOrs);

        Assert.Null(SiteOf(stillWithdrawn).InterimSites[0].RemovedAt);
        Assert.Equal([11], SiteOf(stillWithdrawn).WithdrawnInterimSiteIds);
    }

    private static OverseasSiteModel SiteOf(AccreditationApplicationModel application) =>
        application.OverseasSites!.Sites.Single(s => s.OrsId == "001");

    private static AccreditationApplicationModel Project(
        ObjectId registrationId,
        OverseasSiteEntity ors,
        int legacySiteId,
        InterimWithdrawalCause cause
    )
    {
        var application = DomainModelBuilders.Application(registrationId);
        application.EntityId = ObjectId.GenerateNewId();
        application.AsAccreditation().ApplicationOverseasSites =
        [
            new ApplicationOverseasSiteEntry
            {
                SiteId = 1,
                OverseasSiteId = ors.EntityId,
                Selected = false,
                InterimSites =
                [
                    new ApplicationInterimSiteEntry
                    {
                        LegacySiteId = legacySiteId,
                        SiteNumber = "001",
                        WithdrawalCause = cause,
                    },
                ],
            },
        ];

        var sources = new ApplicationSources(
            application,
            Organisation: null,
            Registration: null,
            OverseasSites: new Dictionary<ObjectId, OverseasSiteEntity> { [ors.EntityId] = ors },
            Accreditation: null
        );
        return ApplicationProjection.ToLegacy(sources);
    }
}
