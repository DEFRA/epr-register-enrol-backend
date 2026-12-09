// RA-869: read-only check for the population the withdrawal-cause backfill must classify in the domain model.
//   mongosh "<connection string>/<database>" --file withdrawal-cause-backfill-check.js
//
// The per-application withdrawal cause is set from the legacy application: an interim site in an ORS's
// overseasSites.sites[].withdrawnInterimSiteIds was withdrawn together with that ORS (WithParentOrs). Re-running the
// migration does NOT set it on existing records — ApplicationGroupMigrator skips applications already in the model —
// so WithdrawalCauseBackfill writes a new application version for each legacy application below. Count A is the
// population it addresses; count B is how many current model versions already carry a WithParentOrs cause. B should
// reach A once the backfill has run (it runs only where migration is enabled). Reconciliation of those applications
// reporting no overseasSites.sites[].withdrawnInterimSiteIds difference remains the authoritative signal where it runs.
//
// find/countDocuments only, no aggregate, so it is safe to run against production.

const legacy = db.getCollection("accreditationApplications");
const applications = db.getCollection("applicationVersions");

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

// B. current application versions already carrying a WithParentOrs cause: the backfill's progress. Equals A when done.
print(
    "B. current application versions with a WithParentOrs interim-site cause (should reach A once backfilled)",
);
print(
    applications.countDocuments({
        isCurrent: true,
        "details.applicationOverseasSites.interimSites.withdrawalCause":
            "WithParentOrs",
    }),
);
