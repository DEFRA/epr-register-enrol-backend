using EprRegisterEnrolBackend.DomainModel.Entities.Sections;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.DomainModel.Entities;

/// <summary>One entry per overseas site an application touches (was <c>siteSelections[]</c>).</summary>
public class ApplicationOverseasSiteEntry
{
    /// <summary>The existing per-application int, kept so <c>{siteId}</c> routes still resolve.</summary>
    public int SiteId { get; set; }

    public ObjectId? OverseasSiteId { get; set; }
    public bool Selected { get; set; } = true;

    /// <summary>
    /// RA-676: when the ORS was withdrawn from the accreditation (the legacy site's <c>validTo</c>), else null: the last
    /// day it is accredited, inclusive (review BE F8).
    /// </summary>
    public string? ValidTo { get; set; }

    /// <summary>
    /// RA-676: while the ORS is withdrawn, the date it was accredited from (the legacy site's <c>validFrom</c>), else
    /// null. The withdrawal removes the Accreditation's entry that held a granted date (3bb.43), so the date is kept
    /// here for the read model to serve, and the valid from and valid to dates are both retained (AC07).
    /// </summary>
    public string? ValidFrom { get; set; }
    public bool IsNewSite { get; set; }
    public bool RegisteredNowAccredited { get; set; }

    /// <summary>An overlay of the ORS fields edited in this application, applied to the ORS only on approval.</summary>
    public BsonDocument? ProposedChanges { get; set; }

    public List<BsonDocument> PreviousSites { get; set; } = [];
    public BesEvidence? BesEvidence { get; set; }
    public List<ApplicationInterimSiteEntry> InterimSites { get; set; } = [];
}
