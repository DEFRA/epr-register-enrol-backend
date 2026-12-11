using System.Text.Json.Serialization;

namespace EprRegisterEnrolBackend.DomainModel.Entities;

/// <summary>
/// RA-676/RA-869: why an interim site is withdrawn, which decides whether re-adding its ORS restores it. Stored on
/// the interim entry so the model can make that decision on its own, once the legacy document is gone (phase 5),
/// rather than from the legacy ORS's <c>WithdrawnInterimSiteIds</c>. It is meaningful only while the entry is
/// <see cref="InterimSiteStatus.Withdrawn"/>; an active entry is <see cref="None"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InterimWithdrawalCause
{
    /// <summary>Not withdrawn (active or proposed), or withdrawn before this was recorded.</summary>
    None,

    /// <summary>
    /// Withdrawn as part of its parent ORS's withdrawal under the pre-RA-667 grant (RA-676): restored when that ORS
    /// is added back. Legacy data only, as RA-667's withdrawal leaves the interim sites as they were.
    /// </summary>
    WithParentOrs,

    /// <summary>
    /// Withdrawn on its own by an in-year update, not its ORS's withdrawal: stays withdrawn when the ORS is added
    /// back, even if it was withdrawn on the same date the ORS was.
    /// </summary>
    Independent,
}
