using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;

namespace EprRegisterEnrolBackend.AdminApi.OperatorJourney;

// RA-753: one search result row per record type (docs/openapi/admin-api.yaml). Each carries what the
// Admin UI shows (AC09): the record's id and reference, status, organisation and last changed date. No
// contact details, addresses or users: the one personal-data field is the organisation's name (AC14).

/// <summary>The organisation a record belongs to, as <c>organisations</c> holds it now.</summary>
public sealed record OperatorJourneyOrganisationDto(string Id, string? Name, int? Number);

/// <summary>
/// RA-497 T6 (RA-838 AC04): <c>TonnageBandUpdatedAt</c> is when the band was last set: the approval date of the
/// in-year upgrade that granted it, else when the accreditation was approved. Null when neither is known.
/// </summary>
public sealed record OperatorJourneyAccreditationDto(
    string Id,
    string? AccreditationNumber,
    AccreditationStatus Status,
    int Year,
    TonnageBand? TonnageBand,
    DateTime? TonnageBandUpdatedAt,
    string RegistrationId,
    string? RegistrationNumber,
    MaterialType Material,
    OperatorJourneyOrganisationDto Organisation,
    DateTime UpdatedAt
);

/// <summary>
/// RA-824: an application of any type. <c>AccreditationNumber</c> and <c>Year</c> are an accreditation application's
/// own, so they are null for every other type.
/// </summary>
public sealed record OperatorJourneyApplicationDto(
    string Id,
    ApplicationType ApplicationType,
    string? ApplicationReference,
    string? AccreditationNumber,
    ApplicationStatus Status,
    int? Year,
    string? RegistrationId,
    string? RegistrationNumber,
    MaterialType? Material,
    Nation? Nation,
    OperatorJourneyOrganisationDto Organisation,
    DateTime UpdatedAt
);

public sealed record OperatorJourneyRegistrationDto(
    string Id,
    string? RegistrationNumber,
    RegistrationStatus Status,
    MaterialType Material,
    Nation? Nation,
    WasteProcessingKind WasteProcessingType,
    OperatorJourneyOrganisationDto Organisation,
    DateTime UpdatedAt
);

public sealed record OperatorJourneyOrganisationItemDto(
    string Id,
    OperatorJourneyOrganisationDto Organisation,
    int RegistrationCount,
    DateTime UpdatedAt
);

public sealed record OperatorJourneyOverseasSiteDto(
    string Id,
    string? OrsId,
    string? SiteName,
    string? Country,
    OverseasSiteStatus Status,
    string RegistrationId,
    string? RegistrationNumber,
    OperatorJourneyOrganisationDto Organisation,
    DateTime UpdatedAt
);

/// <summary>
/// RA-823: one recorded migration conflict (AC04). Ids, ORS ids and site numbers only, as stored. The ReEx registration
/// id is the stored text, which is blank when the Legacy application held none.
/// </summary>
public sealed record OperatorJourneyMigrationConflictDto(
    string Id,
    MigrationConflictKind Kind,
    string ReExRegistrationId,
    string? RegistrationId,
    string? OrsId,
    string? SiteNumber,
    int ApplicationCount,
    DateTime RecordedAt
);

/// <summary>The countries current overseas sites hold, for the <c>country</c> filter.</summary>
public sealed record OverseasSiteCountriesDto(IReadOnlyList<string> Items);

// RA-754: one record's versions, for the Admin UI's Versions tab (docs/openapi/admin-api.yaml).

/// <summary>Why and by whom a version was written: the stored <c>lastChange</c>.</summary>
public sealed record OperatorJourneyChangeDto(
    string Reason,
    string? ChangedBy,
    string? CorrelationId,
    string? ApplicationId,
    IReadOnlyDictionary<string, string>? Details
);

/// <summary>
/// One version. <c>Id</c> is the version's own <c>_id</c>, which the read-by-id path takes. The dates are text, in
/// the millisecond form Mongo stores (<c>2026-11-01T10:00:00.000Z</c>): a <see cref="DateTime"/> would write the
/// current version's <c>validTo</c> sentinel (the largest BSON date) as <c>9999-12-31T23:59:59.9999999Z</c>.
/// </summary>
public sealed record OperatorJourneyVersionDto(
    string Id,
    long Version,
    string ValidFrom,
    string ValidTo,
    bool IsCurrent,
    string Status,
    OperatorJourneyChangeDto LastChange
);

public sealed record OperatorJourneyVersionsDto(
    string EntityId,
    int TotalVersions,
    IReadOnlyList<OperatorJourneyVersionDto> Items
);
