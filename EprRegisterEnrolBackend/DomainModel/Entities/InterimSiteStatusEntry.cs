namespace EprRegisterEnrolBackend.DomainModel.Entities;

/// <summary>
/// RA-868: one status change of an interim site, as an application holds it (legacy <c>InterimSiteStatusChange</c>).
/// </summary>
public class InterimSiteStatusEntry
{
    public required string Status { get; set; }
    public required DateTime RecordedAt { get; set; }
}
