// RA-869: read-only check that every withdrawn interim site in the model records why it was withdrawn
// (withdrawalCause), which a re-add of its ORS needs once the legacy document is gone (phase 5).
//   mongosh "<connection string>/<database>" --file withdrawal-cause-backfill-check.js
//
// Documents migrated before RA-869 have no withdrawalCause on their interim sites, so a withdrawn interim site reads
// as "None" (the default). A re-add of such an ORS after phase 5 could not tell the interim sites the ORS's own
// withdrawal took from ones an in-year update withdrew, and the reconciler now reports the difference. Before phase 5,
// A must be 0. The migration sets the cause only on entries it builds fresh, so dropping the migrated model data and
// re-running the migration from scratch fixes these; an in-place re-run does not reclassify entries already in the model.
//
// find/countDocuments only, no aggregate, so it is safe to run against production.

const current = { isCurrent: true };
const ors = db.getCollection("overseasSiteVersions");

// A withdrawn interim site with no cause recorded: either the field is absent (pre-RA-869) or still the "None" default.
const unclassifiedWithdrawnInterim = {
    $elemMatch: {
        status: "Withdrawn",
        $or: [
            { withdrawalCause: { $exists: false } },
            { withdrawalCause: "None" },
        ],
    },
};

// A. current ORS versions with a withdrawn interim site that has no withdrawal cause (expected: 0 before phase 5).
print(
    "A. current ORS versions with an unclassified withdrawn interim site (expected: 0 before phase 5)",
);
print(
    ors.countDocuments({
        ...current,
        interimSites: unclassifiedWithdrawnInterim,
    }),
);

// A sample of their orsId/registrationId so a from-scratch re-migration (or a backfill) can target them. Projection only.
print("   sample (up to 10):");
printjson(
    ors
        .find(
            { ...current, interimSites: unclassifiedWithdrawnInterim },
            { _id: 0, orsId: 1, registrationId: 1 },
        )
        .limit(10)
        .toArray(),
);

// B. sanity: how many current ORS versions hold any withdrawn interim site at all, classified or not.
print(
    "B. current ORS versions with any withdrawn interim site (context for A)",
);
print(ors.countDocuments({ ...current, "interimSites.status": "Withdrawn" }));
