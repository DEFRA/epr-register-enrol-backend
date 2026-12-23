// RA-872: fixture test for interim-site-renumbering-check.js and the interimSiteRenumberings collection. Inserts tagged
// documents, proves each check flags the case it exists for (and stops once it is fixed) and that the unique index
// refuses a second renumbering of one interim site, prints PASS/FAIL, and removes everything it inserted. Dev, test or
// local only: it writes to the database. Run it against a database the backend has started on, so the collection's
// indexes exist.
//   mongosh "<connection string>/<database>" --file interim-site-renumbering-qa.js

const TAG = "QA-RA872";
const results = [];
const renumberings = db.getCollection("interimSiteRenumberings");
const conflicts = db.getCollection("migrationConflicts");
const overseasSiteVersions = db.getCollection("overseasSiteVersions");

function check(name, fn) {
    try {
        results.push([fn() ? "PASS" : "FAIL", name]);
    } catch (e) {
        results.push(["FAIL", name + " (" + e.message + ")"]);
    }
}

const registrationId = new ObjectId();
const overseasSiteId = new ObjectId();
const now = new Date();

function cleanup() {
    renumberings.deleteMany({ reExRegistrationId: TAG });
    conflicts.deleteMany({ reExRegistrationId: TAG });
    overseasSiteVersions.deleteMany({ entityId: overseasSiteId });
}

// The same tests as the read-only checks, restricted to this script's fixtures.
const countWithStatus = (status) =>
    renumberings.countDocuments({ reExRegistrationId: TAG, status: status });

const unrecordedConflicts = () =>
    conflicts
        .find({ reExRegistrationId: TAG, kind: "InterimSiteRenumbered" })
        .toArray()
        .filter(
            (conflict) =>
                renumberings.countDocuments({
                    registrationId: conflict.registrationId,
                    orsId: conflict.orsId ?? null,
                    oldSiteNumber: conflict.siteNumber,
                }) === 0,
        ).length;

const notHeldByTheModel = () =>
    renumberings
        .find({ reExRegistrationId: TAG })
        .toArray()
        .filter((renumbering) => {
            const ors = overseasSiteVersions
                .find({ entityId: renumbering.overseasSiteId, isCurrent: true })
                .limit(1)
                .toArray()[0];
            return !(ors?.interimSites ?? []).some(
                (interim) =>
                    interim.siteNumber === renumbering.newSiteNumber &&
                    (interim.previousSiteNumbers ?? []).includes(
                        renumbering.oldSiteNumber,
                    ),
            );
        }).length;

function renumbering(oldSiteNumber, newSiteNumber) {
    return {
        _id: new ObjectId(),
        reExRegistrationId: TAG,
        registrationId: registrationId,
        overseasSiteId: overseasSiteId,
        orsId: "100",
        oldSiteNumber: oldSiteNumber,
        newSiteNumber: newSiteNumber,
        applicationIds: [],
        status: "Pending",
        attempts: 0,
        recordedAt: now,
    };
}

cleanup();

// The migration renumbered SN-0101 to 003 on ORS 100, and recorded the conflict, before it recorded renumberings.
overseasSiteVersions.insertOne({
    entityId: overseasSiteId,
    version: 1,
    isCurrent: true,
    registrationId: registrationId,
    orsId: "100",
    interimSites: [{ siteNumber: "003", previousSiteNumbers: ["SN-0101"] }],
    validFrom: now,
});
conflicts.insertOne({
    kind: "InterimSiteRenumbered",
    reExRegistrationId: TAG,
    registrationId: registrationId,
    orsId: "100",
    siteNumber: "SN-0101",
    applicationIds: [],
    recordedAt: now,
});

check(
    "B flags a renumbering conflict Case Management will never be told about",
    () => unrecordedConflicts() === 1,
);

// The backfill records it.
const recorded = renumbering("SN-0101", "003");
renumberings.insertOne(recorded);

check(
    "B clears once the renumbering is recorded",
    () => unrecordedConflicts() === 0,
);
check("A counts it as pending", () => countWithStatus("Pending") === 1);
check(
    "C finds the new number on the model's ORS",
    () => notHeldByTheModel() === 0,
);

check(
    "the unique index refuses a second renumbering of the same interim site",
    () => {
        try {
            renumberings.insertOne(renumbering("SN-0101", "003"));
        } catch (e) {
            return true;
        }
        return false;
    },
);

// A renumbering the model's ORS does not hold.
renumberings.insertOne(renumbering("SN-0102", "004"));
check(
    "C flags a renumbering the model's ORS does not hold",
    () => notHeldByTheModel() === 1,
);

// The sender settles the first; Case Management cannot settle the second.
renumberings.updateOne(
    { _id: recorded._id },
    { $set: { status: "Done", doneAt: now } },
);
renumberings.updateOne(
    { oldSiteNumber: "SN-0102", reExRegistrationId: TAG },
    { $set: { status: "NeedsAttention", lastError: "conflict: work item" } },
);
check(
    "A counts one done and one needing attention, none pending",
    () =>
        countWithStatus("Done") === 1 &&
        countWithStatus("NeedsAttention") === 1 &&
        countWithStatus("Pending") === 0,
);

cleanup();
check(
    "cleanup: no fixtures left",
    () =>
        renumberings.countDocuments({ reExRegistrationId: TAG }) +
            conflicts.countDocuments({ reExRegistrationId: TAG }) +
            overseasSiteVersions.countDocuments({
                entityId: overseasSiteId,
            }) ===
        0,
);

results.forEach(([r, name]) => print(r + "  " + name));
const failed = results.filter(([r]) => r === "FAIL").length;
print(
    failed === 0
        ? "ALL PASS (" + results.length + ")"
        : failed + " FAILED of " + results.length,
);
