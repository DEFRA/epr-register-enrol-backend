using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.ReadModel;
using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel.Reconciliation;

/// <summary>
/// Projects each migrated application through <see cref="ApplicationReadModel"/> and compares it with its legacy
/// document (design doc B10). Each comparison reads both sides from one snapshot, so a live write cannot show up as a
/// difference. It only reads.
/// </summary>
public sealed class ApplicationReconciler(
    IMongoDbClientFactory clientFactory,
    IAccreditationApplicationPersistence applications,
    ApplicationReadModel readModel,
    MigrationConflictPersistence conflicts,
    TimeProvider clock
)
{
    private const int MaxSampleIds = 20;

    /// <summary>Bookkeeping that belongs to each store, and the model's own foreign keys on the legacy document.</summary>
    private static readonly HashSet<string> s_ignored =
    [
        "_id",
        "version",
        "createdAt",
        "updatedAt",
        "caseManagementReference",
        "registrationEntityId",
        "accreditationEntityId",
        "overseasSites.sites[].overseasSiteEntityId",
        "overseasSites.sites[].previousSites[].overseasSiteEntityId",
        // RA-871: a saved version copies the current sites, key included; the model's saved versions never hold it.
        "overseasSites.versions[].sites[].overseasSiteEntityId",
    ];

    /// <summary>The unreadable kind for a legacy document whose <c>_id</c> isn't an ObjectId.</summary>
    internal const string OtherIdKind = "NonObjectIdId";

    internal int BatchSize { get; init; } = 100;

    /// <summary>Between batches, so a report doesn't hammer a shared test database.</summary>
    internal TimeSpan BatchPause { get; init; } = TimeSpan.FromMilliseconds(200);

    public async Task<ReconciliationReport> RunAsync(CancellationToken cancellationToken)
    {
        var tally = new Tally();
        ObjectId? after = null;
        while (true)
        {
            var ids = await NextBatchAsync(after, cancellationToken);
            foreach (var id in ids)
            {
                await CompareAsync(id, tally, cancellationToken);
            }

            if (ids.Count < BatchSize)
            {
                tally.RecordOtherIds(
                    await LegacyApplicationWalk.CountOtherIdsAsync(clientFactory, cancellationToken)
                );
                return tally.ToReport();
            }

            after = ids[^1];
            await Task.Delay(BatchPause, clock, cancellationToken);
        }
    }

    private async Task<List<ObjectId>> NextBatchAsync(
        ObjectId? after,
        CancellationToken cancellationToken
    )
    {
        var documents = await LegacyApplicationWalk.NextBatchAsync(
            clientFactory,
            after,
            BatchSize,
            Builders<BsonDocument>.Projection.Include("_id"),
            cancellationToken
        );
        return documents.ConvertAll(d => d["_id"].AsObjectId);
    }

    private async Task CompareAsync(ObjectId id, Tally tally, CancellationToken cancellationToken)
    {
        tally.Applications++;
        try
        {
            using var session = await clientFactory
                .GetClient()
                .StartSessionAsync(cancellationToken: cancellationToken);
            var comparison = await session.WithTransactionAsync(
                (s, token) => CompareInSnapshotAsync(id, s, token),
                // The shared options (primary reads, see DomainModelTransactions), with a snapshot so every
                // collection is read at one point in time.
                DomainModelTransactions.Options.With(readConcern: ReadConcern.Snapshot),
                cancellationToken
            );
            if (comparison is null)
            {
                tally.NotMigrated++;
                return;
            }

            tally.Record(id, comparison.Found, comparison.ConflictKinds, comparison.ModelOnly);
        }
        // One document that cannot be read or projected is a finding for the report, not a reason to lose the report.
        catch (Exception ex)
            when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested
            )
        {
            tally.RecordUnreadable(id, ex);
        }
    }

    private sealed record Comparison(
        DocumentDifferences Found,
        IReadOnlyCollection<MigrationConflictKind> ConflictKinds,
        IReadOnlyList<ModelOnlyFinding> ModelOnly
    );

    // Null when the application has not been migrated. Conflicts are only looked up for an application that differs.
    private async Task<Comparison?> CompareInSnapshotAsync(
        ObjectId id,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        var legacy = await applications.GetByObjectIdAsync(id, session, cancellationToken);
        var sources = await readModel.LoadAsync(id, session, cancellationToken);
        if (legacy is null || sources is null)
        {
            return null;
        }

        var (differences, legacyDocument, projectedDocument) = Differences(legacy, sources);
        IReadOnlyCollection<MigrationConflictKind> kinds =
            differences.Paths.Count > 0
                ? await conflicts.KindsForApplicationAsync(id, session, cancellationToken)
                : [];
        var modelOnly =
            differences.ModelOnly.Count > 0
                ? ModelOnlyClassifier.Classify(
                    legacyDocument,
                    projectedDocument,
                    await SiblingsAsync(id, legacy.OrganisationId, differences.ModelOnly, session, cancellationToken),
                    differences.ModelOnly,
                    new ModelOnlyOrigin(
                        sources.Organisation?.Source.System == SourceSystem.ReEx,
                        sources.Registration?.Source.System == SourceSystem.ReEx
                    )
                )
                : [];
        return new Comparison(differences, kinds, modelOnly);
    }

    // RA-905: the organisation's other applications, read only for an application with a model-only value, and only the
    // fields that could explain it. The same snapshot as the comparison, so a live write cannot change the answer.
    private async Task<List<BsonDocument>> SiblingsAsync(
        ObjectId id,
        string organisationId,
        IEnumerable<string> modelOnlyPaths,
        IClientSessionHandle session,
        CancellationToken cancellationToken
    )
    {
        var fields = modelOnlyPaths
            .Select(path => path.Split('.')[0].Replace("[]", string.Empty, StringComparison.Ordinal))
            .Concat(["registrationId", "registrationReference", "previousRegistrationNumbers"])
            .Distinct()
            .ToList();
        var projection = Builders<BsonDocument>.Projection.Include("_id");
        foreach (var field in fields)
        {
            projection = projection.Include(field);
        }

        var filter = Builders<BsonDocument>.Filter;
        return await clientFactory
            .GetCollection<BsonDocument>(DomainModelCollections.LegacyApplications)
            .Find(
                session,
                filter.Eq("organisationId", organisationId) & filter.Ne("_id", id)
            )
            .Project(projection)
            .ToListAsync(cancellationToken);
    }

    private static (
        DocumentDifferences Differences,
        BsonDocument Legacy,
        BsonDocument Projected
    ) Differences(AccreditationApplicationModel legacy, ApplicationSources sources)
    {
        NormaliseSites(legacy, sources);
        var projected = ApplicationProjection.ToLegacy(sources);
        // The model serves ReEx's string as received, or its date in one form for an ORS recorded before the string was
        // kept; both sides are compared as dates, so that is not a difference either.
        foreach (var site in projected.OverseasSites?.Sites ?? [])
        {
            NormaliseApprovalDate(site);
            // RA-869: the withdrawn-interim-site list is a set; sort it so order is not a difference (see NormaliseSites).
            site.WithdrawnInterimSiteIds.Sort();
        }

        var legacyDocument = legacy.ToBsonDocument();
        var projectedDocument = projected.ToBsonDocument();
        var differences = BsonDifferences.Compare(legacyDocument, projectedDocument);
        differences.Paths.ExceptWith(s_ignored);
        differences.ModelOnly.IntersectWith(differences.Paths);
        return (differences, legacyDocument, projectedDocument);
    }

    // What the migration does on purpose: promote a pre-RA-603 singular interim site, renumber once (Q30b), and turn
    // ReEx's raw date string into a date, so the same instant written differently is not a difference.
    private static void NormaliseSites(
        AccreditationApplicationModel legacy,
        ApplicationSources sources
    )
    {
        var renumbered = sources
            .OverseasSites.Values.SelectMany(site => site.InterimSites)
            .SelectMany(interim =>
                interim.PreviousSiteNumbers.Select(old => (Old: old, New: interim.SiteNumber))
            )
            .GroupBy(pair => pair.Old)
            .ToDictionary(group => group.Key, group => group.First().New);

        foreach (var site in legacy.OverseasSites?.Sites ?? [])
        {
            InterimSiteSync.Normalise(site);
            NormaliseApprovalDate(site);
            // RA-869: which interim sites an ORS withdrawal took is now stored on the model too (each interim entry's
            // WithdrawalCause) and rebuilt by the projection, so it is compared, not blanked. Only the pre-RA-667
            // grant recorded any; RA-667's leaves the list empty. It is a set, so sort both sides (see the projected
            // loop in Differences) to compare it order-insensitively.
            site.WithdrawnInterimSiteIds.Sort();

            foreach (
                var interim in site.InterimSites.Append(site.InterimSite).OfType<InterimSiteModel>()
            )
            {
                interim.SiteNumber = renumbered.GetValueOrDefault(
                    interim.SiteNumber,
                    interim.SiteNumber
                );
            }
        }
    }

    private static void NormaliseApprovalDate(OverseasSiteModel site)
    {
        if (SiteApprovalDate.Parse(site.ValidFrom) is { } approved)
        {
            site.ValidFrom = SiteApprovalDate.Format(approved);
        }
    }

    private sealed class Tally
    {
        private readonly Dictionary<string, long> _differences = [];
        private readonly Dictionary<string, long> _modelOnly = [];
        private readonly List<ObjectId> _sample = [];
        private long _matching;
        private long _withDifferences;
        private long _acceptedConflicts;
        private long _unreadable;
        private readonly Dictionary<string, long> _unreadableKinds = [];
        private readonly Dictionary<(string Field, ModelOnlyReason Reason), long> _modelOnlyReasons =
            [];
        private readonly List<ModelOnlyApplication> _modelOnlyApplications = [];
        private long _modelOnlyExplained;
        private long _modelOnlyUnexplained;

        public long Applications { get; set; }
        public long NotMigrated { get; set; }

        public void Record(
            ObjectId id,
            DocumentDifferences differences,
            IReadOnlyCollection<MigrationConflictKind> conflictKinds,
            IReadOnlyList<ModelOnlyFinding> modelOnlyFindings
        )
        {
            var paths = differences.Paths;
            var modelOnly = differences.ModelOnly;
            if (paths.Count == 0)
            {
                _matching++;
                return;
            }

            // A conflict accepts only the fields it explains. A value only the model holds is never accepted: nothing on
            // the legacy side explains it.
            paths.RemoveWhere(path =>
                !modelOnly.Contains(path) && ConflictExplanations.Explains(conflictKinds, path)
            );
            if (paths.Count == 0)
            {
                _acceptedConflicts++;
                return;
            }

            foreach (var path in paths)
            {
                var counts = modelOnly.Contains(path) ? _modelOnly : _differences;
                counts[path] = counts.GetValueOrDefault(path) + 1;
            }

            _withDifferences++;
            Sample(id);
            RecordModelOnlyReasons(id, modelOnlyFindings);
        }

        // RA-905: an application is explained only when every value only the model holds has a reason; one NoSource
        // makes it unexplained.
        private void RecordModelOnlyReasons(ObjectId id, IReadOnlyList<ModelOnlyFinding> findings)
        {
            if (findings.Count == 0)
            {
                return;
            }

            foreach (var finding in findings)
            {
                var key = (finding.Path, finding.Reason);
                _modelOnlyReasons[key] = _modelOnlyReasons.GetValueOrDefault(key) + 1;
            }

            if (findings.All(f => ModelOnlyClassifier.IsExplained(f.Reason)))
            {
                _modelOnlyExplained++;
            }
            else
            {
                _modelOnlyUnexplained++;
            }

            _modelOnlyApplications.Add(
                new ModelOnlyApplication(
                    id,
                    findings.Select(f => new ModelOnlyPathReason(f.Path, f.Reason.ToString())).ToList()
                )
            );
        }

        public void RecordUnreadable(ObjectId id, Exception ex)
        {
            _unreadable++;
            var kind = MongoErrors.Kind(ex);
            _unreadableKinds[kind] = _unreadableKinds.GetValueOrDefault(kind) + 1;
            Sample(id);
        }

        // Legacy documents the walk can't reach because their _id isn't an ObjectId. The migration skips them too, so
        // they are unmigrated, and counting them as unreadable stops the report reading as ready while they exist.
        public void RecordOtherIds(long count)
        {
            if (count == 0)
            {
                return;
            }

            Applications += count;
            _unreadable += count;
            _unreadableKinds[OtherIdKind] = _unreadableKinds.GetValueOrDefault(OtherIdKind) + count;
        }

        private void Sample(ObjectId id)
        {
            if (_sample.Count < MaxSampleIds)
            {
                _sample.Add(id);
            }
        }

        public ReconciliationReport ToReport() =>
            new(
                Applications,
                _matching,
                _withDifferences,
                _acceptedConflicts,
                NotMigrated,
                _unreadable,
                _unreadableKinds,
                _differences,
                _modelOnly,
                _sample
            )
            {
                ModelOnlyExplained = _modelOnlyExplained,
                ModelOnlyUnexplained = _modelOnlyUnexplained,
                ModelOnlyReasons =
                [
                    .. _modelOnlyReasons
                        .OrderBy(r => r.Key.Field, StringComparer.Ordinal)
                        .ThenBy(r => r.Key.Reason)
                        .Select(r => new ModelOnlyReasonCount(
                            r.Key.Field,
                            r.Key.Reason.ToString(),
                            r.Value
                        )),
                ],
                ModelOnlyApplications = _modelOnlyApplications,
            };
    }
}
