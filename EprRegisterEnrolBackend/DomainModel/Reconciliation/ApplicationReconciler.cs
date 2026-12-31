using EprRegisterEnrolBackend.DomainModel.Migration;
using EprRegisterEnrolBackend.Utils.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel.Reconciliation;

/// <summary>
/// Compares each migrated application with its legacy document through <see cref="ApplicationComparer"/> (design doc
/// B10) and counts what it finds. It only reads.
/// </summary>
public sealed class ApplicationReconciler(
    IMongoDbClientFactory clientFactory,
    ApplicationComparer comparer,
    TimeProvider clock
)
{
    private const int MaxSampleIds = 20;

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
            var comparison = await comparer.CompareAsync(id, cancellationToken);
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
            var modelOnly = differences.ModelOnly;
            if (differences.Paths.Count == 0)
            {
                _matching++;
                return;
            }

            var paths = ConflictExplanations.Unaccepted(differences, conflictKinds);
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
