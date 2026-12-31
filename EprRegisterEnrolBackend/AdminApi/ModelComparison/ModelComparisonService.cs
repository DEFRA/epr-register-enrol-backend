using System.Text.Json;
using EprRegisterEnrolBackend.Auth;
using EprRegisterEnrolBackend.DomainModel;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.ReadModel;
using EprRegisterEnrolBackend.DomainModel.Reconciliation;
using EprRegisterEnrolBackend.Utils.Mongo;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.AdminApi.ModelComparison;

/// <summary>The identifier a comparison is looked up by.</summary>
public enum ModelComparisonLookupBy
{
    ApplicationId,
    RegistrationNumber,
    AccreditationNumber,
    OrganisationNumber,
    OrganisationId,
}

/// <summary>What to compare: the registration groups of the applications this identifier finds.</summary>
public sealed record ModelComparisonLookup(ModelComparisonLookupBy By, string Value);

/// <summary>
/// RA-931: compares one lookup's registration groups with the model, on request, so a value only the model holds can
/// be found and explained in any environment, production included, where the reconciler never runs. Each application
/// goes through <see cref="ApplicationComparer"/>, so its labels are the reconciler's; the evidence beside each label
/// (the siblings' own values, the Registration version that first set the field, the Organisation's source, the
/// conflicts) is what lets a person judge the label. It only reads, and never returns a personal value.
/// </summary>
public sealed class ModelComparisonService(
    IMongoDbClientFactory clientFactory,
    ApplicationComparer comparer,
    ApplicationGroupStores stores,
    IOptions<ServiceClientsConfig> config,
    IOptions<DomainModelConfig> domainModel,
    TimeProvider clock,
    ILogger<ModelComparisonService> logger
)
{
    private const string Approved = "Approved";
    private const string PreviousRegistrationNumbers = "previousRegistrationNumbers";

    private static readonly JsonWriterSettings s_relaxed = new() { OutputMode = JsonOutputMode.RelaxedExtendedJson };

    // The Legacy fields ApplicationProjection takes from the Organisation. Registration-level fields are the
    // classifier's (ModelOnlyClassifier.IsRegistrationField); every other field comes from the application or its
    // accreditation.
    private static readonly HashSet<string> s_organisationFields =
    [
        "orgId",
        "organisationName",
        "companiesHouseNumber",
        "companyRegisteredAddress",
        "companyRegisterAddressPostcode",
        "isUkRegisteredAddress",
        "submitterContactDetails",
    ];

    private static readonly ProjectionDefinition<BsonDocument> s_summary = Builders<BsonDocument>
        .Projection.Include("_id")
        .Include("organisationId")
        .Include("registrationId")
        .Include("applicationStatus")
        .Include("updatedAt")
        .Include("registrationReference")
        .Include("accreditationReference");

    /// <summary>The most applications one lookup compares; the rest are counted, not compared.</summary>
    internal int MaxApplications { get; init; } = 50;

    /// <summary>
    /// How long one lookup may spend comparing, kept under the Admin UI's 12 s client timeout so the caller gets what was
    /// compared, with the rest counted, rather than nothing. An application started before it passes is finished.
    /// </summary>
    internal TimeSpan Deadline { get; init; } = TimeSpan.FromSeconds(9);

    public async Task<ModelComparisonDto> CompareAsync(
        ModelComparisonLookup lookup,
        CancellationToken cancellationToken
    )
    {
        var groups = await GroupsAsync(lookup, cancellationToken);
        var total = groups.Sum(group => group.Members.Count);
        var stopAt = clock.GetUtcNow() + Deadline;
        var comparedCount = 0;
        var compared = new List<ModelComparisonGroupDto>();
        foreach (var group in groups)
        {
            var applications = new List<ApplicationModelComparisonDto>();
            foreach (var member in group.Members)
            {
                if (comparedCount == MaxApplications || clock.GetUtcNow() >= stopAt)
                {
                    break;
                }

                applications.Add(await CompareApplicationAsync(member, cancellationToken));
                comparedCount++;
            }

            if (applications.Count > 0)
            {
                compared.Add(new ModelComparisonGroupDto(group.OrganisationId, group.RegistrationId, applications));
            }
        }

        return new ModelComparisonDto(
            JsonNamingPolicy.CamelCase.ConvertName(lookup.By.ToString()),
            lookup.Value,
            LegacyState(),
            compared,
            total - comparedCount
        );
    }

    // Whether Legacy is still kept in step with the model. After the cut Legacy no longer changes, and without dual-write
    // the two drift by design: either way a difference can be an ordinary edit, which the page says.
    private string LegacyState()
    {
        if (!domainModel.Value.LegacyWrites)
        {
            return "frozen";
        }

        return domainModel.Value.DualWrite ? "current" : "notDualWritten";
    }

    private sealed record Group(string? OrganisationId, string? RegistrationId, List<BsonDocument> Members);

    // The applications the identifier finds, then every registration group they belong to (for an organisation, every
    // group of it), each ranked as the migrator ranks it, the group with the first-ranked application first.
    private async Task<List<Group>> GroupsAsync(ModelComparisonLookup lookup, CancellationToken cancellationToken)
    {
        var options = new FindOptions { MaxTime = config.Value.QueryTimeout };
        if (await SeedFilterAsync(lookup, options, cancellationToken) is not { } seedFilter)
        {
            return [];
        }

        var legacy = clientFactory.GetCollection<BsonDocument>(DomainModelCollections.LegacyApplications);
        var seeds = await legacy.Find(seedFilter, options).Project(s_summary).ToListAsync(cancellationToken);
        if (seeds.Count == 0)
        {
            return [];
        }

        var organisations = seeds.Select(s => s.GetValue("organisationId", BsonNull.Value)).Distinct().ToList();
        var members = await legacy
            .Find(Builders<BsonDocument>.Filter.In("organisationId", organisations), options)
            .Project(s_summary)
            .ToListAsync(cancellationToken);
        var wholeOrganisation =
            lookup.By is ModelComparisonLookupBy.OrganisationNumber or ModelComparisonLookupBy.OrganisationId;
        var seedKeys = seeds.Select(GroupKey).ToHashSet();
        return
        [
            .. members
                .GroupBy(GroupKey)
                .Where(group => wholeOrganisation || seedKeys.Contains(group.Key))
                .Select(group => new Group(
                    Text(group.First(), "organisationId"),
                    Text(group.First(), "registrationId"),
                    Ranked(group)
                ))
                .OrderBy(group => group.Members[0], Newest.Instance),
        ];
    }

    // A registration or organisation number is matched on the Legacy documents and on the model too: a number only the
    // model holds is one of the differences this exists to show, so it must still find the applications.
    private async Task<FilterDefinition<BsonDocument>?> SeedFilterAsync(
        ModelComparisonLookup lookup,
        FindOptions options,
        CancellationToken cancellationToken
    )
    {
        var filter = Builders<BsonDocument>.Filter;
        switch (lookup.By)
        {
            case ModelComparisonLookupBy.ApplicationId:
                return ObjectId.TryParse(lookup.Value, out var id) ? filter.Eq("_id", id) : null;
            case ModelComparisonLookupBy.AccreditationNumber:
                return filter.Eq("accreditationReference", lookup.Value);
            case ModelComparisonLookupBy.OrganisationId:
                return filter.Eq("organisationId", lookup.Value);
            case ModelComparisonLookupBy.RegistrationNumber:
                var registrations = await ModelIdsAsync(
                    DomainModelCollections.RegistrationVersions,
                    filter.Eq("registrationNumber", lookup.Value) & filter.Eq("isCurrent", true),
                    "reExRegistrationId",
                    options,
                    cancellationToken
                );
                return filter.Eq("registrationReference", lookup.Value) | filter.In("registrationId", registrations);
            default:
                if (!int.TryParse(lookup.Value, out var number))
                {
                    return null;
                }

                var reExOrganisations = await ModelIdsAsync(
                    DomainModelCollections.Organisations,
                    filter.Eq("organisationNumber", number),
                    "reExOrganisationId",
                    options,
                    cancellationToken
                );
                return filter.Eq("orgId", number) | filter.In("organisationId", reExOrganisations);
        }
    }

    // The ReEx ids the model's records hold for a number, which is how the Legacy documents name them.
    private async Task<List<string>> ModelIdsAsync(
        string collection,
        FilterDefinition<BsonDocument> filter,
        string field,
        FindOptions options,
        CancellationToken cancellationToken
    )
    {
        var found = await clientFactory
            .GetCollection<BsonDocument>(collection)
            .Find(filter, options)
            .Project(Builders<BsonDocument>.Projection.Include(field))
            .ToListAsync(cancellationToken);
        return [.. found.Select(d => Text(d, field)).OfType<string>().Distinct()];
    }

    // An organisation's applications with the same registrationId; one with none is a group of one, as the
    // classifier treats it.
    private static string GroupKey(BsonDocument application) =>
        Text(application, "registrationId") is { } registrationId
            ? $"{Text(application, "organisationId")}|{registrationId}"
            : $"alone|{application["_id"]}";

    private static List<BsonDocument> Ranked(IEnumerable<BsonDocument> group) => [.. group.OrderBy(a => a, Newest.Instance)];

    // The migrator's order (ApplicationGroupMigrator.Ranked): an approved application first, then the most recently
    // updated, then the latest id.
    private sealed class Newest : IComparer<BsonDocument>
    {
        public static readonly Newest Instance = new();

        public int Compare(BsonDocument? x, BsonDocument? y)
        {
            var approved = IsApproved(y!).CompareTo(IsApproved(x!));
            if (approved != 0)
            {
                return approved;
            }

            var updated = UpdatedAt(y!).CompareTo(UpdatedAt(x!));
            return updated != 0 ? updated : y!["_id"].CompareTo(x!["_id"]);
        }

        private static bool IsApproved(BsonDocument application) => Text(application, "applicationStatus") == Approved;

        private static DateTime UpdatedAt(BsonDocument application) => UpdatedAtOf(application) ?? DateTime.MinValue;
    }

    private static DateTime? UpdatedAtOf(BsonDocument application) =>
        application.GetValue("updatedAt", BsonNull.Value) is BsonDateTime updated ? updated.ToUniversalTime() : null;

    private async Task<ApplicationModelComparisonDto> CompareApplicationAsync(
        BsonDocument summary,
        CancellationToken cancellationToken
    )
    {
        var id = summary["_id"];
        // Question 4 is answered for every application, whatever the comparison finds or whether it can run.
        var conflicts = await ConflictsAsync(id, cancellationToken);
        try
        {
            var comparison = id is BsonObjectId objectId
                ? await comparer.CompareAsync(objectId.Value, cancellationToken)
                : null;
            if (comparison is null)
            {
                return Summary(summary, "notMigrated", null, [], [], conflicts);
            }

            var history = new RegistrationHistory(stores, comparison.Sources, cancellationToken);
            var modelOnly = new List<ModelOnlyFieldDto>();
            foreach (var finding in comparison.ModelOnly)
            {
                modelOnly.Add(await ModelOnlyAsync(comparison, finding, history));
            }

            return Summary(
                summary,
                Outcome(comparison.Found, comparison.ConflictKinds),
                null,
                [.. comparison.Found.Paths.Order(StringComparer.Ordinal).Select(path => Difference(comparison, path))],
                modelOnly,
                conflicts
            );
        }
        // One application that cannot be read, projected or explained is shown as unreadable, not a reason to lose the
        // page. Only the error's kind and where it was thrown are logged: the message can quote document values (design
        // doc §6.1, MongoErrors).
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(
                "Admin model comparison: application {ApplicationId} can't be compared: {Error}",
                id.ToString(),
                MongoErrors.Describe(ex)
            );
            return Summary(summary, "unreadable", MongoErrors.Kind(ex), [], [], conflicts);
        }
    }

    // The conflicts that name the application. One that cannot be read loses only this list, not the comparison or the
    // page, and the caller is told it is unknown: an empty list alone would read as "no conflicts". Logged as the
    // comparison's failures are, the error's kind and where it was thrown only.
    private async Task<(IReadOnlyList<ModelComparisonConflictDto> List, string? UnreadableKind)> ConflictsAsync(
        BsonValue id,
        CancellationToken cancellationToken
    )
    {
        if (id is not BsonObjectId named)
        {
            return ([], null);
        }

        try
        {
            var found = await stores.Conflicts.NamingApplicationAsync(named.Value, cancellationToken);
            return ([.. found.Select(c => new ModelComparisonConflictDto(c.Id.ToString(), c.Kind.ToString()))], null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(
                "Admin model comparison: the conflicts naming application {ApplicationId} can't be read: {Error}",
                id.ToString(),
                MongoErrors.Describe(ex)
            );
            return ([], MongoErrors.Kind(ex));
        }
    }

    private static ApplicationModelComparisonDto Summary(
        BsonDocument summary,
        string outcome,
        string? unreadableKind,
        IReadOnlyList<ModelComparisonDifferenceDto> differences,
        IReadOnlyList<ModelOnlyFieldDto> modelOnly,
        (IReadOnlyList<ModelComparisonConflictDto> List, string? UnreadableKind) conflicts
    ) =>
        new(
            summary["_id"].ToString()!,
            Text(summary, "applicationStatus"),
            UpdatedAtOf(summary),
            Text(summary, "registrationReference"),
            Text(summary, "accreditationReference"),
            outcome,
            unreadableKind,
            differences,
            modelOnly,
            conflicts.List,
            conflicts.UnreadableKind
        );

    private static ModelComparisonDifferenceDto Difference(ApplicationComparison comparison, string path)
    {
        var accepted = ConflictExplanations.Accepts(comparison.Found, comparison.ConflictKinds, path);
        if (comparison.Found.ModelOnly.Contains(path))
        {
            return new ModelComparisonDifferenceDto(path, "modelOnly", accepted, null, null);
        }

        var legacy = ModelOnlyClassifier.ValueAt(comparison.Legacy, path);
        var model = ModelOnlyClassifier.ValueAt(comparison.Projected, path);
        // A path inside a list has no single value, so it can only be said to differ.
        var legacyOnly = !BsonDifferences.IsBlank(legacy) && BsonDifferences.IsBlank(model);
        return new ModelComparisonDifferenceDto(
            path,
            legacyOnly ? "legacyOnly" : "differs",
            accepted,
            Shown(path, legacy),
            Shown(path, model)
        );
    }

    private static async Task<ModelOnlyFieldDto> ModelOnlyAsync(
        ApplicationComparison comparison,
        ModelOnlyFinding finding,
        RegistrationHistory history
    )
    {
        var path = finding.Path;
        var modelValue = ModelOnlyClassifier.ValueAt(comparison.Projected, path);
        var level = LevelOf(path);
        var organisation = comparison.Sources.Organisation;
        return new ModelOnlyFieldDto(
            path,
            finding.Reason.ToString(),
            ModelOnlyClassifier.IsExplained(finding.Reason),
            level,
            PersonalData.IsPersonal(path),
            Shown(path, modelValue),
            [
                .. ModelOnlyClassifier
                    .SiblingsThatCount(comparison.Legacy, [.. comparison.Siblings], path)
                    .Select(sibling => new SiblingValueDto(
                        sibling["_id"].ToString()!,
                        SiblingMatch(path, modelValue, sibling)
                    )),
            ],
            level == "registration" ? await history.ForAsync(path) : null,
            level == "organisation" && organisation is not null
                ? new OrganisationSourceDto(
                    organisation.Source.System.ToString(),
                    organisation.Source.ImportedAt,
                    organisation.UpdatedAt,
                    Versioned: false
                )
                : null
        );
    }

    // Which shared record the projection takes the field from.
    private static string LevelOf(string path)
    {
        if (ModelOnlyClassifier.IsRegistrationField(path))
        {
            return "registration";
        }

        return s_organisationFields.Contains(path.Split('.')[0]) ? "organisation" : "application";
    }

    // The reconciler's outcome for an application it could compare.
    private static string Outcome(DocumentDifferences found, IReadOnlyCollection<MigrationConflictKind> kinds)
    {
        if (found.Paths.Count == 0)
        {
            return "matching";
        }

        return ConflictExplanations.Unaccepted(found, kinds).Count == 0 ? "acceptedConflicts" : "withDifferences";
    }

    // Compared, never returned: the person sees whether a sibling's own value is the model's. A previous registration
    // number is judged as PreviousNumberOfSibling judges it: held when it is the sibling's own registrationReference or
    // one of its previous numbers.
    private static string SiblingMatch(string path, BsonValue? modelValue, BsonDocument sibling)
    {
        if (path != PreviousRegistrationNumbers)
        {
            return Match(modelValue, ModelOnlyClassifier.ValueAt(sibling, path));
        }

        var held = new HashSet<string>(StringComparer.Ordinal);
        AddText(held, sibling.GetValue("registrationReference", BsonNull.Value));
        if (sibling.GetValue(PreviousRegistrationNumbers, BsonNull.Value) is BsonArray previous)
        {
            foreach (var number in previous)
            {
                AddText(held, number);
            }
        }

        if (held.Count == 0)
        {
            return "blank";
        }

        var numbers = modelValue is BsonArray list ? list.Where(n => n.IsString).Select(n => n.AsString) : [];
        return numbers.Any(held.Contains) ? "same" : "differs";
    }

    private static void AddText(HashSet<string> held, BsonValue value)
    {
        if (value is BsonString { Value.Length: > 0 } text)
        {
            held.Add(text.Value);
        }
    }

    private static string Match(BsonValue? modelValue, BsonValue? siblingValue)
    {
        if (BsonDifferences.IsBlank(siblingValue))
        {
            return "blank";
        }

        return siblingValue!.Equals(modelValue) ? "same" : "differs";
    }

    private static string? Shown(string path, BsonValue? value)
    {
        if (BsonDifferences.IsBlank(value) || !PersonalData.MayShow(path, value!))
        {
            return null;
        }

        return value is BsonString text ? text.Value : value.ToJson(s_relaxed);
    }

    private static string? Text(BsonDocument document, string name) =>
        document.GetValue(name, BsonNull.Value) is { IsBsonNull: false } value ? value.ToString() : null;

    // The application's Registration versions, read once and only when a registration-level field needs them, each
    // projected the way the current one is, so a field is read from a version exactly as the comparison read it.
    private sealed class RegistrationHistory(
        ApplicationGroupStores stores,
        ApplicationSources sources,
        CancellationToken cancellationToken
    )
    {
        private List<(RegistrationEntity Version, BsonDocument Projected)>? _versions;

        public async Task<RegistrationHistoryDto?> ForAsync(string path)
        {
            if (sources.Registration is not { } registration)
            {
                return null;
            }

            _versions ??=
            [
                .. (await stores.Registrations.Versions.GetVersionsAsync(registration.EntityId, null, cancellationToken))
                    .Select(version => (
                        version,
                        ApplicationProjection.ToLegacy(sources with { Registration = version }).ToBsonDocument()
                    )),
            ];

            RegistrationVersionChangeDto? firstSet = null;
            var laterChanges = new List<RegistrationVersionChangeDto>();
            BsonValue? previous = null;
            foreach (var (version, projected) in _versions)
            {
                var value = ModelOnlyClassifier.ValueAt(projected, path);
                if (firstSet is null)
                {
                    if (!BsonDifferences.IsBlank(value))
                    {
                        firstSet = Change(version, "set");
                    }
                }
                else if (ChangeTo(previous, value) is { } change)
                {
                    laterChanges.Add(Change(version, change));
                }

                previous = value;
            }

            return new RegistrationHistoryDto(registration.EntityId.ToString(), firstSet, laterChanges);
        }

        private static string? ChangeTo(BsonValue? previous, BsonValue? value) =>
            (BsonDifferences.IsBlank(previous), BsonDifferences.IsBlank(value)) switch
            {
                (false, true) => "cleared",
                (true, false) => "set",
                (false, false) when !value!.Equals(previous) => "changed",
                _ => null,
            };

        private static RegistrationVersionChangeDto Change(RegistrationEntity version, string change) =>
            new(version.Version, version.ValidFrom, version.LastChange.Reason.ToString(), change);
    }
}
