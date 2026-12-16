using EprRegisterEnrolBackend.AccreditationApi;
using EprRegisterEnrolBackend.DomainModel.Entities;

namespace EprRegisterEnrolBackend.DomainModel.Status;

/// <summary>
/// The v2 API's <c>tonnageBandHistory[]</c>, projected from an Accreditation's versions (design §4.4, D2): one entry
/// per version whose band changed, dated when the band took effect, not when the version was written (RA-497 G3).
/// </summary>
public static class TonnageBandHistoryProjection
{
    /// <param name="versions">Every version of the Accreditation.</param>
    /// <param name="approvedAt">
    /// When the accreditation was approved, as its <c>statusHistory</c> records it: the date of the band it was
    /// approved on.
    /// </param>
    /// <remarks>
    /// A band granted by an in-year tonnage band upgrade is dated by the version's <c>TonnageBandUpdatedAt</c> (the
    /// upgrade's approval date). The first band, without one, is the band the accreditation was approved on, dated
    /// <paramref name="approvedAt"/>. A later change without one (made by no upgrade) is dated when it was written.
    /// </remarks>
    public static IReadOnlyList<TonnageBandHistoryEntryDto> ForAccreditation(
        IEnumerable<AccreditationEntity> versions,
        DateTime approvedAt
    )
    {
        var first = true;
        return HistoryProjection.Changes(
            versions,
            v => v.TonnageBand,
            (v, band) =>
            {
                var recordedAt = v.TonnageBandUpdatedAt ?? (first ? approvedAt : v.ValidFrom);
                first = false;
                return new TonnageBandHistoryEntryDto
                {
                    TonnageBand = TonnageBandConversion.ToReExName(band),
                    RecordedAt = recordedAt,
                };
            }
        );
    }
}
