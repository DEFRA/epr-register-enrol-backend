using System.Text.Json.Serialization;
using EprRegisterEnrolBackend.Utils;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.AccreditationApplication.Models;

public class AccreditationApplicationOverseasSites
{
    public List<OverseasSiteModel> Sites { get; set; } = [];

    public SectionStatus SectionStatus { get; set; } = SectionStatus.NotStarted;

    // Snapshotted on Submit and on each resubmit-after-query — never sent to the FE (RA-311 §6).
    [JsonIgnore]
    public List<OverseasSitesSnapshot> Versions { get; set; } = [];
}

public class OverseasSitesSnapshot
{
    public List<OverseasSiteModel> Sites { get; set; } = [];
    public DateTime VersionedAt { get; set; }
}

/// <summary>
/// RA-682: the ORS details an operator may change in year, as an ORS, an in-year update's PATCH body and the update's
/// own <c>OverseasSiteDetails</c> all hold them, so they are read in one place (<c>OverseasSiteDetails.From</c>).
/// </summary>
public interface IOverseasSiteDetailsFields
{
    string? SiteName { get; }
    string? AddressLine1 { get; }
    string? AddressLine2 { get; }
    string? TownOrCity { get; }
    string? ContactName { get; }
    string? ContactEmail { get; }
    string? ContactPhone { get; }
    string? RepatriatedLoads { get; }
}

public class OverseasSiteModel : IOverseasSiteDetailsFields
{
    public required int SiteId { get; set; }
    public string? OrsId { get; set; }

    // Domain model FK (B5): the OverseasSite entityId this selection points at. Stamped by the migration and
    // dual-write, never sent to the FE, and absent from stored documents until set.
    [JsonIgnore]
    public ObjectId? OverseasSiteEntityId { get; set; }

    public required string SiteName { get; set; }
    public string? SiteAddress { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? TownOrCity { get; set; }

    // RA-683: held on a registered ORS (from the domain model) so its details can be shown and changed.
    public string? StateOrRegion { get; set; }
    public string? Postcode { get; set; }
    public string? Country { get; set; }

    // RA-914: trimmed to 10 d.p. as it is set, so a site saved with more before that rule (there is no migration) is
    // trimmed when it is read, sent on or saved, and the selection save (PATCH .../overseas-sites) stores it trimmed.
    public string? Coordinates
    {
        get;
        set => field = CoordinatesValidation.TrimToMaxDecimalPlaces(value);
    }
    public string? ContactName { get; set; }
    public string? ContactEmail { get; set; }
    public string? ContactPhone { get; set; }
    public List<string> OperationCodes { get; set; } = [];
    public string? Code1 { get; set; }
    public string? Code2 { get; set; }
    public string? Code3 { get; set; }
    public string? RepatriatedLoads { get; set; }
    public bool? ConditionsOfExport { get; set; }
    public bool IsEu { get; set; }
    public bool IsOecd { get; set; }

    // RA-580-1: raw ISO date-time pass-through of ReEx's ORS-A ValidFrom (the site's approval
    // date for this accreditation) — null means the site is registered but not yet accredited.
    // Kept as a plain string, matching this codebase's convention for other ReEx-sourced dates
    // (e.g. OrganisationDto.ValidFrom/ValidTo), rather than parsed, since nothing here needs to
    // do date arithmetic on it — see MapOverseasSite, which only checks it for null/non-null.
    public string? ValidFrom { get; set; }

    // RA-676: when the ORS was withdrawn from the accreditation, in the one form SiteApprovalDate.Format writes: the
    // effective date the caseworker entered, the last day the ORS is accredited (inclusive, review BE F8). Set with
    // Selected = false by the withdrawal's grant and cleared when the ORS is added again. Null for an ORS never
    // withdrawn.
    public string? ValidTo { get; set; }

    // Legacy-data compatibility (RA-676 AC05, pre-RA-667): the SiteIds of the interim sites a withdrawal grant from
    // before RA-667 withdrew with the ORS. RA-667's withdrawal leaves interim sites alone and never sets it, but an ORS
    // withdrawn earlier may still hold it: the add-ORS grant restores those interim sites when it adds the ORS again,
    // then clears it (ChangeRequestGrant.RestoreLegacyWithdrawnInterimSites). Kept on the model so it is read from, and
    // not dropped on the next write of, a document that holds it. Server-owned: not taken from a request.
    [JsonIgnore]
    public List<int> WithdrawnInterimSiteIds { get; set; } = [];

    // RA-580-1: when populated from ReEx (HttpReExApiAdapter.MapOverseasSite), this means "this
    // overseas site is approved/included in the accreditation", derived from whether ValidFrom
    // above is non-null — never a hardcoded literal. ReEx's ORS-A always returns every site on
    // the registration, approved or not (confirmed against epr-backend's own implementation and
    // test suite), so this is NOT derived from whether the id appears in a particular ReEx
    // result set. Once persisted, the same field doubles as a user-editable UI selection (see
    // AccreditationApplicationEndpoints' Promote/Revert/PatchSites handlers) — the two meanings
    // share a wire property so the frontend contract doesn't change, but only the initial
    // ReEx-derived value follows the rule above.
    public bool Selected { get; set; } = true;
    public BesEvidenceModel? BesEvidence { get; set; }

    // RA-292 AC01: drives the regulator's "new" badge, so it defaults to false and is set
    // explicitly where a site is genuinely created (AddOverseasSite). Defaulting to true made
    // every site with no stored value — a legacy document, or a PATCH body that omitted the key —
    // arrive flagged, which is indistinguishable from the badge being broken. Server-owned:
    // OverseasSiteMerge re-derives it on PATCH so a client can neither set nor clear it.
    public bool IsNewSite { get; set; }
    public bool RegisteredNowAccredited { get; set; } = false;

    // Undo stack for promote/revert (RA-298/RA-300): promoting a registered site pushes its
    // pre-promotion field values here before overwriting them; reverting pops the last entry
    // back over the current fields. Backend-internal only — never sent to the FE.
    [JsonIgnore]
    public List<OverseasSiteModel> PreviousSites { get; set; } = [];

    // RA-603: retained as a MIRROR of the first non-withdrawn entry in
    // <see cref="InterimSites"/>, so consumers that have not moved to the list yet keep working.
    // It is derived, never authoritative - InterimSiteSync.SyncMirror re-points it after every
    // mutation. Deliberately the first *active* site rather than InterimSites[0]: a withdrawn
    // interim site must never be the one a legacy consumer displays.
    public InterimSiteModel? InterimSite { get; set; }

    // RA-603: the authoritative collection. Includes withdrawn entries (RemovedAt set), which is
    // what makes AC05's "persist in the database for reporting purposes" true - anything that
    // renders this list has to filter them out for itself.
    public List<InterimSiteModel> InterimSites { get; set; } = [];
}

/// <summary>
/// RA-682: an interim site's own details, as both the stored interim site and a request to add or change one hold
/// them, so they are read into an in-year change's <c>InterimSiteDetails</c> in one place.
/// </summary>
public interface IInterimSiteFields
{
    string Country { get; }
    string SiteName { get; }
    string AddressLine1 { get; }
    string? AddressLine2 { get; }
    string TownOrCity { get; }
    string? StateOrRegion { get; }
    string? Postcode { get; }
    string ContactName { get; }
    string ContactEmail { get; }
    string ContactPhone { get; }
    List<string> OperationCodes { get; }
}

public class InterimSiteModel : IInterimSiteFields
{
    public required int SiteId { get; set; }
    public required string SiteNumber { get; set; }
    public required string Country { get; set; }
    public required string SiteName { get; set; }
    public required string AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public required string TownOrCity { get; set; }
    public string? StateOrRegion { get; set; }
    public string? Postcode { get; set; }
    public required string ContactName { get; set; }
    public required string ContactEmail { get; set; }
    public required string ContactPhone { get; set; }

    // RA-486: mandatory ≥1 of R12/R13, optional R3/R4/R5 (the inverse mandatory/optional split
    // from the parent ORS's OperationCodes) - see RecyclingOperationCodes.HasMandatoryInterimCode.
    // Material type is inherited from the parent ORS and is not re-validated here.
    public List<string> OperationCodes { get; set; } = [];

    // RA-292 AC02 — same reasoning as OverseasSiteModel.IsNewSite above. Set explicitly by
    // AddInterimSite, preserved across PATCH by OverseasSiteMerge.
    public bool IsNewSite { get; set; }

    // RA-603 AC05. Stamped when the interim site is created. Nullable, and deliberately NOT
    // backfilled for documents that predate this field: null means "unknown, created before this
    // was recorded". Inventing a plausible timestamp would be fabricating audit data on the one
    // field that exists for auditability.
    public DateTime? CreatedAt { get; set; }

    // RA-603 AC05. Null means active. Withdrawing an interim site stamps this instead of deleting
    // the record, so it stays available for reporting; restoring clears it and touches nothing
    // else, so the same site comes back with its original SiteId, SiteNumber, CreatedAt and
    // IsNewSite and the withdraw/restore sequence stays legible.
    public DateTime? RemovedAt { get; set; }

    // RA-781. The status changes of this interim site, oldest first: approved when it is added,
    // withdrawn each time it is withdrawn, approved each time it is restored. Optional: a document
    // written before this field has none, and the API then builds the history from CreatedAt and
    // RemovedAt. Server-owned (see InterimSiteStatusHistory); not taken from a request.
    // Not in the HTTP responses of the application endpoints: only the accreditation API serves it, as statusHistory.
    [JsonIgnore]
    public List<InterimSiteStatusChange> StatusHistory { get; set; } = [];
}

/// <summary>RA-781: one status change of an interim site: its status, and when it was recorded.</summary>
public class InterimSiteStatusChange
{
    public required string Status { get; set; }
    public required DateTime RecordedAt { get; set; }
}

public class BesEvidenceModel
{
    public List<BesEvidenceFileModel> BesEvidenceUploads { get; set; } = [];
    public bool DoYouWantToUploadMoreEvidence { get; set; } = true;
}

public class BesEvidenceFileModel
{
    public required string FileId { get; set; }
    public required string Filename { get; set; }
    public string? ContentType { get; set; }
    public string? ScanStatus { get; set; }
    public string? BesEvidenceValidFromDate { get; set; }
    public string? BesEvidenceExpiryDate { get; set; }
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
    public string? UploadedBy { get; set; }
    public required string S3Key { get; set; }
    public string? S3Bucket { get; set; }
}

public class AccreditationApplicationBesEvidence
{
    public SectionStatus SectionStatus { get; set; } = SectionStatus.NotStarted;

    // Snapshotted on Submit and on each resubmit-after-query — never sent to the FE (RA-311 §6).
    [JsonIgnore]
    public List<BesEvidenceSnapshot> Versions { get; set; } = [];
}

public class BesEvidenceSnapshot
{
    public DateTime VersionedAt { get; set; }
}
