using System.Text.Json.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace EprRegisterEnrolBackend.DomainModel.Migration;

/// <summary>
/// RA-872: an interim site the migration renumbered (for example <c>SN-0101</c> to <c>003</c>) that Case Management
/// has still to be told about, held in <c>interimSiteRenumberings</c>. The migration writes one in the same transaction
/// as the renumbering, so a renumbering is never committed without it; a sender then asks Case Management to renumber
/// its work items and marks it done once Case Management confirms. Ids and site numbers only: never names, addresses
/// or contact details.
/// </summary>
public class InterimSiteRenumbering
{
    [BsonId]
    public ObjectId Id { get; set; }

    [BsonRequired]
    public required string ReExRegistrationId { get; set; }

    /// <summary>The Registration's <c>entityId</c>.</summary>
    [BsonRequired]
    public required ObjectId RegistrationId { get; set; }

    /// <summary>The ORS's <c>entityId</c>, which identifies it even when it has no ORS ID.</summary>
    [BsonRequired]
    public required ObjectId OverseasSiteId { get; set; }

    public string? OrsId { get; set; }

    /// <summary>The number the legacy application, and so Case Management, holds.</summary>
    [BsonRequired]
    public required string OldSiteNumber { get; set; }

    /// <summary>The number the model holds.</summary>
    [BsonRequired]
    public required string NewSiteNumber { get; set; }

    /// <summary>The legacy applications holding the interim site under <see cref="OldSiteNumber"/>.</summary>
    public List<ObjectId> ApplicationIds { get; set; } = [];

    [BsonRepresentation(BsonType.String)]
    public InterimSiteRenumberingStatus Status { get; set; } = InterimSiteRenumberingStatus.Pending;

    /// <summary>How many times it has been sent to Case Management.</summary>
    public int Attempts { get; set; }

    /// <summary>When it was last sent. The sender takes the least recently tried first, so failures go to the back.</summary>
    public DateTime? LastAttemptAt { get; set; }

    /// <summary>Why the last send did not settle it: an error kind or a Case Management outcome, never personal data.</summary>
    public string? LastError { get; set; }

    [BsonRequired]
    public DateTime RecordedAt { get; set; }

    public DateTime? DoneAt { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InterimSiteRenumberingStatus
{
    /// <summary>Not yet confirmed by Case Management; the sender keeps trying.</summary>
    Pending,

    /// <summary>Case Management confirmed every work item holding the site shows the new number.</summary>
    Done,

    /// <summary>Case Management could not settle a work item (missing, or holding some other number): a person must look.</summary>
    NeedsAttention,
}
