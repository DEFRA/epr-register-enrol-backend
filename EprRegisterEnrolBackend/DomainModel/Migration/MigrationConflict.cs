using System.Text.Json.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace EprRegisterEnrolBackend.DomainModel.Migration;

/// <summary>A conflict named by its id and kind only (RA-931), read without loading the whole conflict.</summary>
public sealed record MigrationConflictRef(ObjectId Id, MigrationConflictKind Kind);

/// <summary>
/// Something the migration could not settle by rule alone, held in <c>migrationConflicts</c> for the reconciliation
/// report (design doc §6.1). Ids, ORS ids and site numbers only: never names, addresses or contact details.
/// </summary>
public class MigrationConflict
{
    [BsonId]
    public ObjectId Id { get; set; }

    // Required when read back, as RecordedAt and ReExRegistrationId are: every writer sets them, and a document
    // without one fails to load rather than read as the first kind or the year 1 (RA-823's admin search reads them).
    // Only a whole conflict is checked: the migration's own reads (MigrationConflictPersistence's ExistsAsync and
    // ForApplicationAsync) never load one, so an older conflict missing one of these never stops them.
    [BsonRepresentation(BsonType.String)]
    [BsonRequired]
    public required MigrationConflictKind Kind { get; set; }

    [BsonRequired]
    public required string ReExRegistrationId { get; set; }

    /// <summary>The Registration's <c>entityId</c>, when the migration got that far.</summary>
    public ObjectId? RegistrationId { get; set; }

    public string? OrsId { get; set; }
    public string? SiteNumber { get; set; }

    /// <summary>The application whose values were kept, when one was chosen.</summary>
    public ObjectId? WinnerApplicationId { get; set; }

    /// <summary>The applications concerned; for a details conflict, the ones whose values were not kept.</summary>
    public List<ObjectId> ApplicationIds { get; set; } = [];

    [BsonRequired]
    public DateTime RecordedAt { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MigrationConflictKind
{
    /// <summary>Applications disagree on an ORS's details; the newest approved, else the newest, won.</summary>
    OrsDetailsDiffer,

    /// <summary>Applications disagree on an interim site's details.</summary>
    InterimSiteDetailsDiffer,

    /// <summary>A legacy site with no <c>orsId</c>: migrated as a Proposed ORS without one, never given an invented id (R3).</summary>
    OrsIdMissing,

    /// <summary>An interim site number not in the three-digit format, or already used in the registration, was renumbered.</summary>
    InterimSiteRenumbered,

    /// <summary>More than one live application for the same material and year: all linked, none merged (§6.3).</summary>
    DuplicateLiveApplications,

    /// <summary>An application holds a number the Registration has never held. A new Registration takes the newest approved application's, else the newest's; an existing one keeps its own.</summary>
    RegistrationNumberDiffers,

    /// <summary>An approved application with no accreditation number: its Accreditation was created without one.</summary>
    AccreditationNumberMissing,

    /// <summary>An approved application whose registration already has an Accreditation for that year.</summary>
    AccreditationAlreadyExists,

    /// <summary>A seed's ReEx details differ from an accredited ORS, which a seed never changes.</summary>
    ReExDetailsDiffer,

    /// <summary>An application holds a different name, Companies House number, address, contact or permit list from the one copy the Organisation or Registration keeps.</summary>
    SeededDetailsDiffer,

    /// <summary>Applications' copies of a site held different ReEx approval dates; the ORS keeps the earliest.</summary>
    SiteApprovalDatesDiffer,

    /// <summary>
    /// RA-763: an accreditation number for a year differs from the one the Registration held. From a seed, ReEx's
    /// replaced it and the seeded application is listed. From the migrator, the Registration kept its own and the
    /// applications holding another are listed, with the newest holding the kept one as the winner.
    /// </summary>
    AccreditationNumberDiffers,
}