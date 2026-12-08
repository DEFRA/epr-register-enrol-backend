using MongoDB.Bson;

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
}
