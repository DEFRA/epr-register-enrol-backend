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
/// One application's comparison: the differences, the conflicts recorded for it, and why the model holds each value
/// the legacy document does not, with the documents and sources that answer came from.
/// </summary>
internal sealed record ApplicationComparison(
    DocumentDifferences Found,
    IReadOnlyList<MigrationConflictRef> Conflicts,
    IReadOnlyList<ModelOnlyFinding> ModelOnly,
    BsonDocument Legacy,
    BsonDocument Projected,
    IReadOnlyList<BsonDocument> Siblings,
    ApplicationSources Sources
)
{
    /// <summary>The kinds of the recorded conflicts, worked out once.</summary>
    public IReadOnlyCollection<MigrationConflictKind> ConflictKinds { get; } = [.. Conflicts.Select(c => c.Kind)];
}

/// <summary>
/// Projects one migrated application through <see cref="ApplicationReadModel"/> and compares it with its legacy
/// document (design doc B10). Both sides are read from one snapshot, so a live write cannot show up as a difference.
/// It only reads. The reconciler runs it over every application; the admin API (RA-931) runs it for one registration
/// group on request.
/// </summary>
public sealed class ApplicationComparer(
    IMongoDbClientFactory clientFactory,
    // The Legacy collection's own persistence, not IAccreditationApplicationPersistence: after the cut that interface is
    // the model-backed one, and the comparison would compare the model with itself (as Program does for the admin
    // search, RA-740).
    AccreditationApplicationPersistence applications,
    ApplicationReadModel readModel,
    MigrationConflictPersistence conflicts
)
{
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

    /// <summary>The comparison in its own snapshot transaction. Null when the application has not been migrated.</summary>
    internal async Task<ApplicationComparison?> CompareAsync(ObjectId id, CancellationToken cancellationToken)
    {
        using var session = await clientFactory
            .GetClient()
            .StartSessionAsync(cancellationToken: cancellationToken);
        // The caller's token goes to the work, not to WithTransactionAsync (as InsertRaceRetry does, RA-941): the driver
        // aborts with the token it is given, so a cancelled one would skip the abort and leave the snapshot transaction
        // open on the server for 60 s. Inside an HTTP request (RA-931) a cancel is routine. The check after the work
        // throws inside the transaction, so the driver aborts it and rethrows.
        return await session.WithTransactionAsync(
            async (s, _) =>
            {
                var comparison = await CompareInSnapshotAsync(id, s, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return comparison;
            },
            // The shared options (primary reads, see DomainModelTransactions), with a snapshot so every collection is
            // read at one point in time.
            DomainModelTransactions.Options.With(readConcern: ReadConcern.Snapshot),
            CancellationToken.None
        );
    }

    // Conflicts are only looked up for an application that differs.
    private async Task<ApplicationComparison?> CompareInSnapshotAsync(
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
        IReadOnlyList<MigrationConflictRef> recorded =
            differences.Paths.Count > 0
                ? await conflicts.ForApplicationAsync(id, session, cancellationToken)
                : [];
        IReadOnlyList<BsonDocument> siblings =
            differences.ModelOnly.Count > 0
                ? await SiblingsAsync(id, legacy.OrganisationId, differences.ModelOnly, session, cancellationToken)
                : [];
        var modelOnly =
            differences.ModelOnly.Count > 0
                ? ModelOnlyClassifier.Classify(
                    legacyDocument,
                    projectedDocument,
                    [.. siblings],
                    differences.ModelOnly,
                    new ModelOnlyOrigin(
                        sources.Organisation?.Source.System == SourceSystem.ReEx,
                        sources.Registration?.Source.System == SourceSystem.ReEx
                    )
                )
                : [];
        return new ApplicationComparison(
            differences,
            recorded,
            modelOnly,
            legacyDocument,
            projectedDocument,
            siblings,
            sources
        );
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
}
