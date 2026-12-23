namespace EprRegisterEnrolBackend.DomainModel.Diagnostics;

/// <summary>
/// The outcome of one pre-migration check (RA-929): how many documents or groups have the problem, and every
/// application id involved. Ids and counts only, never a name, address, contact detail or free text, so a result is
/// safe to log. <see cref="ErrorKind"/> is the exception type when the check could not run, never its message.
/// </summary>
public record PreMigrationCheckResult(
    string Check,
    string Name,
    long Count,
    IReadOnlyList<string> ApplicationIds,
    string? ErrorKind = null
);
