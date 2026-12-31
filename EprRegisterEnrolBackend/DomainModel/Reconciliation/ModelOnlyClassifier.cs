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

    /// <summary>
    /// No application accounts for it, but the shared Organisation or Registration that holds it was last written by a
    /// ReEx seed. That says a seed touched the entity, not that this value came from it.
    /// </summary>
    SeededFromReEx,

    /// <summary>Nothing in legacy and no ReEx seed accounts for it: a defect until shown otherwise.</summary>
    NoSource,
}

/// <summary>Whether the shared Organisation and Registration behind an application were last written by a ReEx seed.</summary>
internal sealed record ModelOnlyOrigin(bool OrganisationFromReEx, bool RegistrationFromReEx);

internal sealed record ModelOnlyFinding(string Path, ModelOnlyReason Reason);

/// <summary>
/// Labels each value only the model holds as explained or not. It reads and labels; it never accepts a difference, so
/// a count of <see cref="ModelOnlyReason.NoSource"/> is the part of RA-905 still unexplained. Values are compared, never
/// returned, so the findings are safe to log.
/// </summary>
internal static class ModelOnlyClassifier
{
    // Held once per registration in the model, so only an application of the same registration can explain them: every
    // field ApplicationProjection takes from the Registration. Every other field is held once per organisation.
    private static readonly HashSet<string> s_registrationFields =
    [
        "siteAddress",
        "permitNumbers",
        "isExporter",
        "wasteProcessingType",
        "nation",
        "materialType",
        "glassRecyclingProcess",
        "registrationReference",
        "previousRegistrationNumbers",
    ];

    public static bool IsExplained(ModelOnlyReason reason) => reason != ModelOnlyReason.NoSource;

    /// <param name="legacy">The application's own legacy document.</param>
    /// <param name="projected">The same application as the model projects it.</param>
    /// <param name="siblings">The organisation's other applications' legacy documents.</param>
    /// <param name="paths">The paths the model holds and the legacy document does not.</param>
    /// <param name="origin">Where the shared entities came from; null when that is not known.</param>
    public static IReadOnlyList<ModelOnlyFinding> Classify(
        BsonDocument legacy,
        BsonDocument projected,
        IReadOnlyCollection<BsonDocument> siblings,
        IEnumerable<string> paths,
        ModelOnlyOrigin? origin = null
    ) =>
        paths
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => new ModelOnlyFinding(
                path,
                ReasonFor(legacy, projected, siblings, path, origin)
            ))
            .ToList();

    private static ModelOnlyReason ReasonFor(
        BsonDocument legacy,
        BsonDocument projected,
        IReadOnlyCollection<BsonDocument> siblings,
        string path,
        ModelOnlyOrigin? origin
    )
    {
        var modelValue = ValueAt(projected, path);
        if (modelValue is null)
        {
            return ModelOnlyReason.NoSource;
        }

        var field = path.Split('.')[0];
        var registrationLevel = s_registrationFields.Contains(field);
        var sameRegistration = SameRegistration(legacy, siblings);

        var reason = field switch
        {
            "wasteProcessingType" when DerivedFrom(legacy, modelValue) => ModelOnlyReason.DerivedFromFlag,
            "previousRegistrationNumbers" when AllHeldByApplications(legacy, sameRegistration, modelValue) =>
                ModelOnlyReason.PreviousNumberOfSibling,
            "wasteProcessingType" or "previousRegistrationNumbers" => ModelOnlyReason.NoSource,
            _ when (registrationLevel ? sameRegistration : siblings).Any(s => modelValue.Equals(ValueAt(s, path))) =>
                ModelOnlyReason.SiblingHoldsValue,
            _ => ModelOnlyReason.NoSource,
        };

        // Only what no application accounts for is looked at again, and only the entity that holds this field counts.
        var seeded = registrationLevel ? origin?.RegistrationFromReEx : origin?.OrganisationFromReEx;
        return reason == ModelOnlyReason.NoSource && seeded == true
            ? ModelOnlyReason.SeededFromReEx
            : reason;
    }

    // An application with no registrationId is a group of one (the migrator's rule), so no sibling is in its
    // registration, and two missing ids are not "the same" one.
    private static List<BsonDocument> SameRegistration(
        BsonDocument legacy,
        IReadOnlyCollection<BsonDocument> siblings
    )
    {
        var own = legacy.GetValue("registrationId", BsonNull.Value);
        return own.IsBsonNull
            ? []
            : siblings.Where(s => own.Equals(s.GetValue("registrationId", BsonNull.Value))).ToList();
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

    /// <summary>Whether the model holds the field once per registration (true) or once per organisation (false).</summary>
    internal static bool IsRegistrationField(string path) => s_registrationFields.Contains(path.Split('.')[0]);

    /// <summary>
    /// The siblings whose value can explain this field, as <see cref="Classify"/> picks them: the same registration's
    /// applications for a registration-level field, every other application of the organisation otherwise.
    /// </summary>
    internal static IReadOnlyList<BsonDocument> SiblingsThatCount(
        BsonDocument legacy,
        IReadOnlyCollection<BsonDocument> siblings,
        string path
    ) => IsRegistrationField(path) ? SameRegistration(legacy, siblings) : [.. siblings];

    // A path through a list ("sites[]") has no single value to look up, so nothing here can explain it.
    internal static BsonValue? ValueAt(BsonDocument document, string path)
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
