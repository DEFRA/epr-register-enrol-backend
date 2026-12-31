namespace EprRegisterEnrolBackend.AdminApi.ModelComparison;

// RA-931: GET /admin/operator-journey/model-comparisons. Ids, field paths, reason names, version numbers and change
// reasons; a value only where PersonalData allows it. The shapes are in docs/openapi/admin-api.yaml.

/// <summary>
/// Which identifier the comparison was asked for, and its registration groups, each ranked as the migrator ranks it
/// (approved first, then most recently updated). <c>LegacyState</c> is <c>current</c>, <c>frozen</c> (after the cut
/// Legacy no longer changes) or <c>notDualWritten</c> (Legacy and the model drift by design): in the last two a
/// difference can be an ordinary edit. <c>ApplicationsLeftOut</c> counts what was found but not compared, over the limit
/// of 50 or past the time limit.
/// </summary>
public sealed record ModelComparisonDto(
    string LookupBy,
    string LookupValue,
    string LegacyState,
    IReadOnlyList<ModelComparisonGroupDto> Groups,
    int ApplicationsLeftOut
);

/// <summary>
/// One registration group: an organisation's applications with the same <c>registrationId</c>. An application with no
/// <c>registrationId</c> is a group of one.
/// </summary>
public sealed record ModelComparisonGroupDto(
    string? OrganisationId,
    string? RegistrationId,
    IReadOnlyList<ApplicationModelComparisonDto> Applications
);

/// <summary>
/// One application compared with the model. <c>Outcome</c> is the reconciler's: <c>matching</c>,
/// <c>acceptedConflicts</c>, <c>withDifferences</c>, <c>notMigrated</c> or <c>unreadable</c>.
/// <c>ConflictsUnreadableKind</c> is set when the conflicts naming the application could not be read: then
/// <c>Conflicts</c> is empty because they are unknown, not because there are none.
/// </summary>
public sealed record ApplicationModelComparisonDto(
    string ApplicationId,
    string? ApplicationStatus,
    DateTime? UpdatedAt,
    string? RegistrationReference,
    string? AccreditationReference,
    string Outcome,
    string? UnreadableKind,
    IReadOnlyList<ModelComparisonDifferenceDto> Differences,
    IReadOnlyList<ModelOnlyFieldDto> ModelOnly,
    IReadOnlyList<ModelComparisonConflictDto> Conflicts,
    string? ConflictsUnreadableKind
);

/// <summary>
/// A field that differs. <c>Kind</c> is <c>modelOnly</c> (the model holds a value the legacy document does not),
/// <c>legacyOnly</c> (the legacy document holds a value the model does not) or <c>differs</c> (both hold it, or a path
/// inside a list). Only model-only values are labelled; the rest are not explained by this comparison. The values are
/// given only for a field that is not personal and not inside a list, and never for a model-only one.
/// </summary>
public sealed record ModelComparisonDifferenceDto(
    string Path,
    string Kind,
    bool AcceptedByConflict,
    string? LegacyValue,
    string? ModelValue
);

/// <summary>
/// A value only the model holds, with the classifier's reason and the evidence behind it. <c>Level</c> is
/// <c>registration</c>, <c>organisation</c> or <c>application</c> (the application or its accreditation): the record the
/// projection takes it from. Only a registration field has a history, and only an organisation field a source.
/// </summary>
public sealed record ModelOnlyFieldDto(
    string Path,
    string Reason,
    bool Explained,
    string Level,
    bool Personal,
    string? ModelValue,
    IReadOnlyList<SiblingValueDto> Siblings,
    RegistrationHistoryDto? RegistrationHistory,
    OrganisationSourceDto? OrganisationSource
);

/// <summary>A sibling's own legacy value for the field, against the model's: <c>same</c>, <c>differs</c> or <c>blank</c>.</summary>
public sealed record SiblingValueDto(string ApplicationId, string Value);

/// <summary>The Registration version that first set the field, and each later version that changed it.</summary>
public sealed record RegistrationHistoryDto(
    string RegistrationId,
    RegistrationVersionChangeDto? FirstSet,
    IReadOnlyList<RegistrationVersionChangeDto> LaterChanges
);

/// <summary>A version's number, when it took effect, why it was written, and what it did to the field.</summary>
public sealed record RegistrationVersionChangeDto(long Version, DateTime ValidFrom, string Reason, string Change);

/// <summary>Organisations are overwritten in place, so there is no history: where the record came from instead.</summary>
public sealed record OrganisationSourceDto(string System, DateTime? ImportedAt, DateTime UpdatedAt, bool Versioned);

/// <summary>A migration conflict naming the application.</summary>
public sealed record ModelComparisonConflictDto(string Id, string Kind);
