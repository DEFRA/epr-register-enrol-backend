using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace EprRegisterEnrolBackend.DomainModel.Entities;

/// <summary>An interim site selection. The interim site has no id, so it is referred to by <see cref="SiteNumber"/> within its ORS.</summary>
public class ApplicationInterimSiteEntry
{
    public int LegacySiteId { get; set; }
    public required string SiteNumber { get; set; }
    public bool IsNewSite { get; set; }

    /// <summary>
    /// RA-868: this application's record of the site being approved, withdrawn and restored. <c>RemovedAt</c> only
    /// says whether it is withdrawn now.
    /// </summary>
    public List<InterimSiteStatusEntry> StatusHistory { get; set; } = [];
    public BsonDocument? ProposedChanges { get; set; }

    /// <summary>
    /// RA-869: why this application withdrew this interim site, so re-adding the ORS on this application restores
    /// only the ones its own withdrawal took. Per-application (the ORS entity is shared across the registration's
    /// applications, but legacy's <c>WithdrawnInterimSiteIds</c> is per-application): set from this application's own
    /// legacy site by <c>LegacySiteMapper.WithdrawalCause</c> where the entry is built. Meaningful only while this
    /// application sees the interim site as withdrawn; <see cref="InterimWithdrawalCause.None"/> otherwise.
    /// </summary>
    [BsonRepresentation(BsonType.String)]
    public InterimWithdrawalCause WithdrawalCause { get; set; } = InterimWithdrawalCause.None;
}
