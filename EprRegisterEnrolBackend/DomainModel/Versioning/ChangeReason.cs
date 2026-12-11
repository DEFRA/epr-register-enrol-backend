using System.Text.Json.Serialization;

namespace EprRegisterEnrolBackend.DomainModel.Versioning;

/// <summary>
/// Why a new version of an entity was written (docs/analysis/register-enrol-domain-model-design.md, §4.2).
/// Stored as a string on <see cref="ChangeInfo.Reason"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ChangeReason
{
    ReExImport,
    ReExRefresh,
    ApplicationApproved,
    Suspended,
    Unsuspended,
    Cancelled,
    Reinstated,
    RegistrationCancelled,
    InterimSiteAdded,
    InterimSiteUpdated,
    InterimSiteRemoved,
    InterimSiteReadded,
    OrsSuspended,
    OrsUnsuspended,
    TonnageBandChanged,
    NumberRegenerated,
    LegacySiteNumberRenumbered,
    Migration,

    /// <summary>An operator added a site in an application: the new ORS is Proposed (B8c, option B).</summary>
    SiteProposed,

    /// <summary>The application that proposed a site edited it before a decision: written through to the ORS.</summary>
    ProposedSiteEdited,

    /// <summary>The application that proposed a site removed it before a decision.</summary>
    ProposedSiteDiscarded,

    /// <summary>The application that proposed an interim site dropped it before a decision (B8d).</summary>
    ProposedInterimSiteDiscarded,

    /// <summary>
    /// A Registration with no number was given one (B8e). An issued number is never changed by a write path.
    /// </summary>
    RegistrationNumberIssued,

    /// <summary>A write path changed the legacy application; its Application version follows it.</summary>
    ApplicationEdited,

    /// <summary>
    /// RA-763: a Registration with no accreditation number for a year was given the one an application holds as last
    /// year's. A number already held for the year is never changed by a write path.
    /// </summary>
    AccreditationNumberAdded,

    /// <summary>
    /// RA-785: an Accreditation issued the wrong number was given the right one by the accreditation number correction.
    /// The details hold <c>from</c>, <c>to</c> and the ticket as <c>reason</c>.
    /// </summary>
    AccreditationNumberCorrected,

    /// <summary>
    /// An Application version written before the model held createdAt
    /// was given it from the legacy document (RA-706).
    /// </summary>
    CreatedAtBackfilled,

    /// <summary>
    /// RA-495: Case Management granted an in-year change request item adding a registered ORS to an existing
    /// Accreditation: the Accreditation gains the site, and the ORS its first approved date if it had none.
    /// </summary>
    ChangeRequestGranted,

    /// <summary>
    /// RA-676: Case Management granted the withdrawal of an approved ORS from an Accreditation: the Accreditation
    /// loses its entry for the ORS, and the ORS's interim sites are withdrawn.
    /// </summary>
    ChangeRequestWithdrawalGranted,

    /// <summary>
    /// RA-868: an Application version written before the model held interim sites' status history was given it from
    /// the legacy document.
    /// </summary>
    InterimSiteStatusHistoryBackfilled,

    /// <summary>
    /// RA-869: an Application version written before the model held the per-application interim-site withdrawal
    /// cause was given it from the legacy document.
    /// </summary>
    WithdrawalCauseBackfilled,

    /// <summary>
    /// RA-867: an ORS ID alignment gave an ORS a corrected ORS ID, released a discarded ORS's ID for reuse, or updated
    /// an Accreditation's copy of a corrected ID. The details hold <c>from</c>, <c>to</c> (empty when released or
    /// cleared on the way to a swap) and the alignment's <c>reason</c>.
    /// </summary>
    OrsIdCorrected,
}
