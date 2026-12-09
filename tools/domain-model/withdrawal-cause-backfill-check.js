// RA-869: read-only check for the population the withdrawal-cause backfill must classify in the domain model.
//   mongosh "<connection string>/<database>" --file withdrawal-cause-backfill-check.js
//
// The per-application withdrawal cause is set from the legacy application: an interim site in an ORS's
// overseasSites.sites[].withdrawnInterimSiteIds was withdrawn together with that ORS (WithParentOrs). Re-running the
// migration does NOT set it on existing records — ApplicationGroupMigrator skips applications already in the model —
// so WithdrawalCauseBackfill writes a new application version for each legacy application below. Count A is the
// population it addresses; after it has run, reconciliation of those applications reports no
// overseasSites.sites[].withdrawnInterimSiteIds difference (the authoritative completion signal).
//
// find/countDocuments only, no aggregate, so it is safe to run against production.

const legacy = db.getCollection("accreditationApplications");

// Legacy applications where some ORS recorded interim sites taken by its own withdrawal: the model must carry the
// WithParentOrs grouping for these, and only these need the backfill.
const withOrsWithdrawal = {
    _id: { $type: "objectId" },
    "overseasSites.sites.withdrawnInterimSiteIds.0": { $exists: true },
};

print(
    "A. legacy applications whose ORS withdrawal took interim sites (the backfill's population)",
);
print(legacy.countDocuments(withOrsWithdrawal));

// A sample of their ids so the backfill, or a targeted reconciliation, can be checked against them. Projection only.
print("   sample (up to 10):");
printjson(legacy.find(withOrsWithdrawal, { _id: 1 }).limit(10).toArray());
