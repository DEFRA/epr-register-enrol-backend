using MongoDB.Bson;

namespace EprRegisterEnrolBackend.DomainModel.Reconciliation;

/// <summary>Why the model holds a value its application's legacy document does not (RA-905).</summary>
internal enum ModelOnlyReason
{
    /// <summary>Another application of the organisation (or registration) holds this value: the model's one shared copy.</summary>
    SiblingHoldsValue,

    /// <summary>Every number listed is one an application of the registration holds or held as its own reference.</summary>
    PreviousNumberOfSibling,

    /// <summary>The legacy document never stored the string; the model's matches what its exporter flag gives.</summary>
    DerivedFromFlag,

    /// <summary>Nothing in legacy accounts for it, so it came from somewhere else (a ReEx seed) or is a defect.</summary>
    NoSource,
}

internal sealed record ModelOnlyFinding(string Path, ModelOnlyReason Reason);

/// <summary>
/// Labels each value only the model holds as explained or not. It reads and labels; it never accepts a difference, so
/// a count of <see cref="ModelOnlyReason.NoSource"/> is the part of RA-905 still unexplained. Values are compared, never
/// returned, so the findings are safe to log.
/// </summary>
internal static class ModelOnlyClassifier
{
    // Held once per registration in the model, so only an application of the same registration can explain them.
    // Every other field is held once per organisation.
    private static readonly HashSet<string> s_registrationFields =
    [
        "permitNumbers",
        "nation",
        "glassRecyclingProcess",
        "previousRegistrationNumbers",
        "wasteProcessingType",
    ];

    public static bool IsExplained(ModelOnlyReason reason) => reason != ModelOnlyReason.NoSource;

    /// <param name="legacy">The application's own legacy document.</param>
    /// <param name="projected">The same application as the model projects it.</param>
    /// <param name="siblings">The organisation's other applications' legacy documents.</param>
    /// <param name="paths">The paths the model holds and the legacy document does not.</param>
    public static IReadOnlyList<ModelOnlyFinding> Classify(
        BsonDocument legacy,
        BsonDocument projected,
        IReadOnlyCollection<BsonDocument> siblings,
        IEnumerable<string> paths
    ) =>
        paths
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => new ModelOnlyFinding(path, ReasonFor(legacy, projected, siblings, path)))
            .ToList();

    private static ModelOnlyReason ReasonFor(
        BsonDocument legacy,
        BsonDocument projected,
        IReadOnlyCollection<BsonDocument> siblings,
        string path
    )
    {
        var modelValue = ValueAt(projected, path);
        if (modelValue is null)
        {
            return ModelOnlyReason.NoSource;
        }

        var field = path.Split('.')[0];
        var sameRegistration = siblings
            .Where(s => s.GetValue("registrationId", BsonNull.Value) == legacy.GetValue("registrationId", BsonNull.Value))
            .ToList();

        if (field == "wasteProcessingType")
        {
            return DerivedFrom(legacy, modelValue)
                ? ModelOnlyReason.DerivedFromFlag
                : ModelOnlyReason.NoSource;
        }

        if (field == "previousRegistrationNumbers")
        {
            return AllHeldByApplications(legacy, sameRegistration, modelValue)
                ? ModelOnlyReason.PreviousNumberOfSibling
                : ModelOnlyReason.NoSource;
        }

        var candidates = s_registrationFields.Contains(field) ? sameRegistration : siblings;
        return candidates.Any(s => modelValue.Equals(ValueAt(s, path)))
            ? ModelOnlyReason.SiblingHoldsValue
            : ModelOnlyReason.NoSource;
    }

    // RA-769's own rule: a blank string is answered from the exporter flag.
    private static bool DerivedFrom(BsonDocument legacy, BsonValue modelValue)
    {
        var flag = legacy.GetValue("isExporter", BsonNull.Value);
        return flag.IsBoolean && modelValue == (flag.AsBoolean ? "exporter" : "reprocessor");
    }

    private static bool AllHeldByApplications(
        BsonDocument legacy,
        List<BsonDocument> sameRegistration,
        BsonValue modelValue
    )
    {
        if (modelValue is not BsonArray numbers || numbers.Count == 0)
        {
            return false;
        }

        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (var application in sameRegistration.Append(legacy))
        {
            AddIfText(held, application.GetValue("registrationReference", BsonNull.Value));
            if (application.GetValue("previousRegistrationNumbers", BsonNull.Value) is BsonArray own)
            {
                own.ToList().ForEach(n => AddIfText(held, n));
            }
        }

        return numbers.All(n => n.IsString && held.Contains(n.AsString));
    }

    private static void AddIfText(HashSet<string> held, BsonValue value)
    {
        if (value.IsString && value.AsString.Length > 0)
        {
            held.Add(value.AsString);
        }
    }

    // A path through a list ("sites[]") has no single value to look up, so nothing here can explain it.
    private static BsonValue? ValueAt(BsonDocument document, string path)
    {
        if (path.Contains("[]", StringComparison.Ordinal))
        {
            return null;
        }

        BsonValue current = document;
        foreach (var name in path.Split('.'))
        {
            if (current is not BsonDocument inner || !inner.TryGetValue(name, out current!))
            {
                return null;
            }
        }

        return current.IsBsonNull ? null : current;
    }
}
