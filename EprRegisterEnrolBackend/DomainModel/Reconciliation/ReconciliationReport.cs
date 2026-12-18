using MongoDB.Bson;

namespace EprRegisterEnrolBackend.DomainModel.Reconciliation;

/// <summary>
/// Counts, field paths and application ids only: no names, addresses, contact details or values, so a report is safe
/// to log. <see cref="AcceptedConflicts"/> are applications whose every difference is explained by a conflict listed for
/// them in <c>migrationConflicts</c>; they are counted apart and not in the fields below. Phase 5 needs <see cref="WithDifferences"/>, <see cref="NotMigrated"/> and <see cref="Unreadable"/> at zero.
/// </summary>
public sealed record ReconciliationReport(
    long Applications,
    long Matching,
    long WithDifferences,
    long AcceptedConflicts,
    long NotMigrated,
    long Unreadable,
    IReadOnlyDictionary<string, long> UnreadableByKind,
    IReadOnlyDictionary<string, long> DifferencesByField,
    IReadOnlyDictionary<string, long> ModelOnlyByField,
    IReadOnlyList<ObjectId> SampleApplicationIds
)
{
    /// <summary>
    /// RA-905: applications whose every value only the model holds is accounted for by another application, or by the
    /// exporter flag. Counted apart from <see cref="WithDifferences"/>, which they stay in: nothing is accepted.
    /// </summary>
    public long ModelOnlyExplained { get; init; }

    /// <summary>RA-905: applications with at least one value only the model holds that nothing in legacy accounts for.</summary>
    public long ModelOnlyUnexplained { get; init; }

    /// <summary>RA-905: per field and reason, how many applications. Field paths and reason names only.</summary>
    public IReadOnlyList<ModelOnlyReasonCount> ModelOnlyReasons { get; init; } = [];

    /// <summary>RA-905: each application with a model-only value, with each field's reason. Ids and paths only.</summary>
    public IReadOnlyList<ModelOnlyApplication> ModelOnlyApplications { get; init; } = [];

    public string ToLogLine() =>
        $"applications={Applications} matching={Matching} withDifferences={WithDifferences} acceptedConflicts={AcceptedConflicts} "
        + $"notMigrated={NotMigrated} unreadable={Unreadable} "
        + $"modelOnlyExplained={ModelOnlyExplained} modelOnlyUnexplained={ModelOnlyUnexplained}";
}

public sealed record ModelOnlyReasonCount(string Field, string Reason, long Applications);

public sealed record ModelOnlyPathReason(string Field, string Reason);

public sealed record ModelOnlyApplication(ObjectId Id, IReadOnlyList<ModelOnlyPathReason> Fields);
