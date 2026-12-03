using System.Globalization;
using MongoDB.Bson;

namespace EprRegisterEnrolBackend.AdminApi.OperatorJourney;

/// <summary>
/// RA-754: builds a record's version list from the stored version documents. Read as raw documents,
/// not through the entity classes, because a class map fills a missing <c>version</c> or <c>isCurrent</c>
/// with a default. A value the list needs that is missing or of the wrong type fails the read
/// (<see cref="OperatorJourneyVersionUnreadableException"/>) rather than being listed as made up.
/// </summary>
internal static class OperatorJourneyVersionReader
{
    // The stored element names, from VersionedEntityBase and ChangeInfo (camelCase).
    internal const string VersionElement = "version";
    internal const string ValidFromElement = "validFrom";
    internal const string ValidToElement = "validTo";
    internal const string IsCurrentElement = "isCurrent";
    internal const string StatusElement = "status";
    internal const string LastChangeElement = "lastChange";
    private const string ReasonElement = "reason";
    private const string ChangedByElement = "changedBy";
    private const string CorrelationIdElement = "correlationId";
    private const string ApplicationIdElement = "applicationId";
    private const string DetailsElement = "details";

    /// <summary>The version list of <paramref name="entityId"/>, newest first, from its stored version documents.</summary>
    internal static OperatorJourneyVersionsDto Read(ObjectId entityId, IReadOnlyList<BsonDocument> documents)
    {
        var versions = documents.Select(document => ReadVersion(entityId, document)).OrderByDescending(v => v.Version).ToList();
        var current = versions.Count(v => v.IsCurrent);
        if (current != 1)
        {
            throw new OperatorJourneyVersionUnreadableException(
                entityId,
                null,
                current == 0
                    ? "the record has no current version."
                    : $"the record has {current} current versions, and only one is allowed."
            );
        }

        return new OperatorJourneyVersionsDto(entityId.ToString(), versions.Count, versions);
    }

    private static OperatorJourneyVersionDto ReadVersion(ObjectId entityId, BsonDocument document)
    {
        // The _id of a version is an ObjectId, written by the driver; one that is not can't be passed back to the read.
        if (!document.TryGetValue("_id", out var idValue) || !idValue.IsObjectId)
            throw new OperatorJourneyVersionUnreadableException(entityId, null, "_id is missing or is not an id.");
        var id = idValue.AsObjectId;
        BsonValue Required(BsonDocument from, string name, Func<BsonValue, bool> accepts, string expected, string prefix = "") =>
            from.TryGetValue(name, out var value) && accepts(value)
                ? value
                : throw new OperatorJourneyVersionUnreadableException(
                    entityId,
                    id,
                    $"{prefix}{name} is missing or is not {expected}."
                );
        T? Optional<T>(
            BsonDocument from,
            string name,
            Func<BsonValue, bool> accepts,
            Func<BsonValue, T> read,
            string expected,
            string prefix
        )
            where T : class
        {
            if (!from.TryGetValue(name, out var value))
                return null;
            if (!accepts(value))
            {
                throw new OperatorJourneyVersionUnreadableException(
                    entityId,
                    id,
                    $"{prefix}{name} is not {expected}."
                );
            }

            return read(value);
        }

        var version = Required(document, VersionElement, v => v.IsInt32 || v.IsInt64, "a whole number");
        var validFrom = Required(document, ValidFromElement, v => v.IsBsonDateTime, "a date");
        var validTo = Required(document, ValidToElement, v => v.IsBsonDateTime, "a date");
        var isCurrent = Required(document, IsCurrentElement, v => v.IsBoolean, "true or false");
        var status = Required(document, StatusElement, IsText, "text");
        var lastChange = Required(document, LastChangeElement, v => v.IsBsonDocument, "a document").AsBsonDocument;
        var change = LastChangeElement + ".";
        var reason = Required(lastChange, ReasonElement, IsText, "text", change);

        return new OperatorJourneyVersionDto(
            id.ToString(),
            version.ToInt64(),
            Utc(validFrom),
            Utc(validTo),
            isCurrent.AsBoolean,
            status.AsString,
            new OperatorJourneyChangeDto(
                reason.AsString,
                Optional(lastChange, ChangedByElement, v => v.IsString, v => v.AsString, "text", change),
                Optional(lastChange, CorrelationIdElement, v => v.IsString, v => v.AsString, "text", change),
                Optional(lastChange, ApplicationIdElement, v => v.IsObjectId, v => v.AsObjectId.ToString(), "an id", change),
                Optional(
                    lastChange,
                    DetailsElement,
                    v => v.IsBsonDocument && v.AsBsonDocument.All(pair => pair.Value.IsString),
                    v => v.AsBsonDocument.ToDictionary(pair => pair.Name, pair => pair.Value.AsString, StringComparer.Ordinal),
                    "a document of text values",
                    change
                )
            )
        );
    }

    private static string Utc(BsonValue date) =>
        date.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static bool IsText(BsonValue value) => value.IsString && value.AsString.Length > 0;
}

/// <summary>
/// A stored version lacks a value the version list needs, or a record has no current version or several. The
/// list can't be shown without making the value up, so the request fails.
/// </summary>
public sealed class OperatorJourneyVersionUnreadableException(
    ObjectId entityId,
    ObjectId? versionId,
    string problem
) : Exception($"Record {entityId}{(versionId is { } id ? $" version {id}" : "")}: {problem}")
{
    public ObjectId EntityId { get; } = entityId;
    public ObjectId? VersionId { get; } = versionId;
    public string Problem { get; } = problem;
}
