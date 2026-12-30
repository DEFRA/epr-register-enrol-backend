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
    ILogger<ModelComparisonService> logger
)
{
    private const string Approved = "Approved";

    private static readonly JsonWriterSettings s_relaxed = new() { OutputMode = JsonOutputMode.RelaxedExtendedJson };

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

    public async Task<ModelComparisonDto> CompareAsync(
        ModelComparisonLookup lookup,
        CancellationToken cancellationToken
    )
    {
        var groups = await GroupsAsync(lookup, cancellationToken);
        var total = groups.Sum(group => group.Members.Count);
        var budget = MaxApplications;
        var compared = new List<ModelComparisonGroupDto>();
        foreach (var group in groups)
        {
            if (budget == 0)
            {
                break;
            }

            var members = group.Members.Take(budget).ToList();
            budget -= members.Count;
            var applications = new List<ApplicationModelComparisonDto>();
            foreach (var member in members)
            {
                applications.Add(await CompareApplicationAsync(member, cancellationToken));
            }

            compared.Add(new ModelComparisonGroupDto(group.OrganisationId, group.RegistrationId, applications));
        }

        return new ModelComparisonDto(
            JsonNamingPolicy.CamelCase.ConvertName(lookup.By.ToString()),
            lookup.Value,
            compared,
            total - (MaxApplications - budget)
        );
    }

    private sealed record Group(string? OrganisationId, string? RegistrationId, List<BsonDocument> Members);

    // The applications the identifier finds, then every registration group they belong to (for an organisation number,
    // every group of the organisation), each ranked newest first, the group with the newest application first.
    private async Task<List<Group>> GroupsAsync(ModelComparisonLookup lookup, CancellationToken cancellationToken)
    {
        if (SeedFilter(lookup) is not { } seedFilter)
        {
            return [];
        }

        var legacy = clientFactory.GetCollection<BsonDocument>(DomainModelCollections.LegacyApplications);
        var options = new FindOptions { MaxTime = config.Value.QueryTimeout };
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
        var seedKeys = seeds.Select(GroupKey).ToHashSet();
        return
        [
            .. members
                .GroupBy(GroupKey)
                .Where(group => lookup.By == ModelComparisonLookupBy.OrganisationNumber || seedKeys.Contains(group.Key))
                .Select(group => new Group(
                    Text(group.First(), "organisationId"),
                    Text(group.First(), "registrationId"),
                    Ranked(group)
                ))
                .OrderBy(group => group.Members[0], Newest.Instance),
        ];
    }

    private static FilterDefinition<BsonDocument>? SeedFilter(ModelComparisonLookup lookup)
    {
        var filter = Builders<BsonDocument>.Filter;
        return lookup.By switch
        {
            ModelComparisonLookupBy.ApplicationId => ObjectId.TryParse(lookup.Value, out var id)
                ? filter.Eq("_id", id)
                : null,
            ModelComparisonLookupBy.RegistrationNumber => filter.Eq("registrationReference", lookup.Value),
            ModelComparisonLookupBy.AccreditationNumber => filter.Eq("accreditationReference", lookup.Value),
            _ => int.TryParse(lookup.Value, out var number) ? filter.Eq("orgId", number) : null,
        };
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

        private static DateTime UpdatedAt(BsonDocument application) =>
            application.GetValue("updatedAt", BsonNull.Value) is BsonDateTime updated
                ? updated.ToUniversalTime()
                : DateTime.MinValue;
    }

    private async Task<ApplicationModelComparisonDto> CompareApplicationAsync(
        BsonDocument summary,
        CancellationToken cancellationToken
    )
    {
        var id = summary["_id"];
        ApplicationComparison? comparison;
        try
        {
            comparison = id is BsonObjectId objectId
                ? await comparer.CompareAsync(objectId.Value, cancellationToken)
                : null;
        }
        // One application that cannot be read or projected is shown as unreadable, not a reason to lose the page.
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var kind = MongoErrors.Kind(ex);
            logger.LogError(
                ex,
                "Admin model comparison: application {ApplicationId} can't be compared: {Kind}",
                id.ToString(),
                kind
            );
            return Summary(summary, "unreadable", kind, [], [], []);
        }

        if (comparison is null)
        {
            return Summary(summary, "notMigrated", null, [], [], []);
        }

        var found = comparison.Found;
        var kinds = comparison.ConflictKinds;
        var outcome = Outcome(found, kinds);
        var differences = found
            .Paths.Order(StringComparer.Ordinal)
            .Select(path => Difference(comparison, path))
            .ToList();
        var history = new RegistrationHistory(stores, comparison.Sources, cancellationToken);
        var modelOnly = new List<ModelOnlyFieldDto>();
        foreach (var finding in comparison.ModelOnly)
        {
            modelOnly.Add(await ModelOnlyAsync(comparison, finding, history));
        }

        return Summary(
            summary,
            outcome,
            null,
            differences,
            modelOnly,
            [.. comparison.Conflicts.Select(c => new ModelComparisonConflictDto(c.Id.ToString(), c.Kind.ToString()))]
        );
    }

    private static ApplicationModelComparisonDto Summary(
        BsonDocument summary,
        string outcome,
        string? unreadableKind,
        IReadOnlyList<ModelComparisonDifferenceDto> differences,
        IReadOnlyList<ModelOnlyFieldDto> modelOnly,
        IReadOnlyList<ModelComparisonConflictDto> conflicts
    ) =>
        new(
            summary["_id"].ToString()!,
            Text(summary, "applicationStatus"),
            summary.GetValue("updatedAt", BsonNull.Value) is BsonDateTime updated ? updated.ToUniversalTime() : null,
            Text(summary, "registrationReference"),
            Text(summary, "accreditationReference"),
            outcome,
            unreadableKind,
            differences,
            modelOnly,
            conflicts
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
        var registrationLevel = ModelOnlyClassifier.IsRegistrationField(path);
        var organisation = comparison.Sources.Organisation;
        return new ModelOnlyFieldDto(
            path,
            finding.Reason.ToString(),
            ModelOnlyClassifier.IsExplained(finding.Reason),
            registrationLevel ? "registration" : "organisation",
            PersonalData.IsPersonal(path),
            Shown(path, modelValue),
            [
                .. ModelOnlyClassifier
                    .SiblingsThatCount(comparison.Legacy, [.. comparison.Siblings], path)
                    .Select(sibling => new SiblingValueDto(
                        sibling["_id"].ToString()!,
                        Match(modelValue, ModelOnlyClassifier.ValueAt(sibling, path))
                    )),
            ],
            registrationLevel ? await history.ForAsync(path) : null,
            !registrationLevel && organisation is not null
                ? new OrganisationSourceDto(
                    organisation.Source.System.ToString(),
                    organisation.Source.ImportedAt,
                    organisation.UpdatedAt,
                    Versioned: false
                )
                : null
        );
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

    // Compared, never returned: the person sees whether a sibling's own value is the model's.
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
