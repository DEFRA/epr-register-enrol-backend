using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Status;

namespace EprRegisterEnrolBackend.Test.DomainModel.Status;

public class TonnageBandHistoryProjectionTests
{
    private static readonly DateTime ApprovedAt = new(2026, 2, 10, 14, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime UpgradeApprovedOn = new(2026, 6, 10, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime SecondUpgradeApprovedOn = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static AccreditationEntity Version(
        long version,
        TonnageBand? band,
        DateTime? bandUpdatedAt = null,
        AccreditationStatus status = AccreditationStatus.Approved
    ) =>
        new()
        {
            Version = version,
            ValidFrom = Day(version),
            TonnageBand = band,
            TonnageBandUpdatedAt = bandUpdatedAt,
            Status = status,
        };

    // When the version was written: never what the history shows.
    private static DateTime Day(long version) =>
        new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc).AddDays(version);

    [Fact]
    public void ForAccreditation_SingleVersion_GivesOneEntryFromTheApproval()
    {
        var entry = Assert.Single(
            TonnageBandHistoryProjection.ForAccreditation([Version(1, TonnageBand.UpTo500)], ApprovedAt)
        );

        Assert.Equal("up_to_500", entry.TonnageBand);
        Assert.Equal(ApprovedAt, entry.RecordedAt);
    }

    // RA-497 G3: an in-year upgrade shows the old band from the approval and the new one from the upgrade's approval
    // date (TonnageBandUpdatedAt), not from when either version was written.
    [Fact]
    public void ForAccreditation_Upgraded_GivesTheOldBandFromTheApprovalAndTheNewFromTheUpgradesApproval()
    {
        var history = TonnageBandHistoryProjection.ForAccreditation(
            [Version(1, TonnageBand.UpTo500), Version(2, TonnageBand.UpTo5000, UpgradeApprovedOn)],
            ApprovedAt
        );

        Assert.Equal(["up_to_500", "up_to_5000"], history.Select(e => e.TonnageBand));
        Assert.Equal([ApprovedAt, UpgradeApprovedOn], history.Select(e => e.RecordedAt));
    }

    [Fact]
    public void ForAccreditation_ListsOnlyTheBandChanges()
    {
        var history = TonnageBandHistoryProjection.ForAccreditation(
            [
                Version(1, TonnageBand.UpTo500),
                Version(2, TonnageBand.UpTo500, status: AccreditationStatus.Suspended),
                Version(3, TonnageBand.UpTo5000, UpgradeApprovedOn),
                Version(4, TonnageBand.UpTo5000, UpgradeApprovedOn, AccreditationStatus.Approved),
                Version(5, TonnageBand.Over10000, SecondUpgradeApprovedOn),
            ],
            ApprovedAt
        );

        Assert.Equal(["up_to_500", "up_to_5000", "over_10000"], history.Select(e => e.TonnageBand));
        Assert.Equal(
            [ApprovedAt, UpgradeApprovedOn, SecondUpgradeApprovedOn],
            history.Select(e => e.RecordedAt)
        );
    }

    // A band change without an upgrade's date (not made by a granted upgrade) is dated when it was written.
    [Fact]
    public void ForAccreditation_LaterChangeWithoutAnUpgradeDate_IsDatedByItsVersion()
    {
        var history = TonnageBandHistoryProjection.ForAccreditation(
            [Version(1, TonnageBand.UpTo500), Version(2, TonnageBand.UpTo10000)],
            ApprovedAt
        );

        Assert.Equal([ApprovedAt, Day(2)], history.Select(e => e.RecordedAt));
    }

    // AC17: approved with no band, then granted one: the band is shown from the upgrade's approval date.
    [Fact]
    public void ForAccreditation_FirstBandGrantedByAnUpgrade_IsDatedByTheUpgrade()
    {
        var entry = Assert.Single(
            TonnageBandHistoryProjection.ForAccreditation(
                [Version(1, null), Version(2, TonnageBand.Over10000, UpgradeApprovedOn)],
                ApprovedAt
            )
        );

        Assert.Equal("over_10000", entry.TonnageBand);
        Assert.Equal(UpgradeApprovedOn, entry.RecordedAt);
    }

    [Fact]
    public void ForAccreditation_NoBandEver_IsEmpty() =>
        Assert.Empty(
            TonnageBandHistoryProjection.ForAccreditation([Version(1, null), Version(2, null)], ApprovedAt)
        );
}
