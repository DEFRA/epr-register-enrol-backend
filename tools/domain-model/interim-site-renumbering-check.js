// RA-872: read-only checks on the interim site renumberings Case Management has to be told about. Safe in any
// environment: find and countDocuments only (no aggregate, which production blocks).
//   mongosh "<connection string>/<database>" --file interim-site-renumbering-check.js
//
// The domain model migration renumbers some interim sites (SN-0101 becomes 003). It records each one in
// interimSiteRenumberings, in the same transaction, and a sender in the backend asks Case Management to renumber its
// work items, marking each Done, NeedsAttention (Case Management could not settle a work item) or leaving it Pending.
//   A. renumberings by status, and those needing attention. Before phase 5: pending 0, needsAttention 0.
//   B. InterimSiteRenumbered conflicts with no renumbering: a renumbering Case Management will never be told about.
//      The startup backfill records those from before RA-872, so once it has run: unrecorded 0.
//   C. renumberings whose ORS in the model does not hold the new number with the old one as a previous number: the
//      record and the model disagree. Expected: notHeld 0.
// It prints ids, ORS ids and interim site numbers only: no names, addresses or contact details.

const TAG = "QA-RA872"; // the fixture script's marker; ignored here
const SHOWN = 50; // entries listed per check; the counts are always complete
const renumberings = db.getCollection("interimSiteRenumberings");
const conflicts = db.getCollection("migrationConflicts");
const overseasSiteVersions = db.getCollection("overseasSiteVersions");
const real = { reExRegistrationId: { $ne: TAG } };

// A.
print(
    "A. interim site renumberings by status (expected before phase 5: pending 0, needsAttention 0)",
);
printjson({
    pending: renumberings.countDocuments({ ...real, status: "Pending" }),
    done: renumberings.countDocuments({ ...real, status: "Done" }),
    needsAttention: renumberings.countDocuments({
        ...real,
        status: "NeedsAttention",
    }),
    needingAttention: renumberings
        .find(
            { ...real, status: "NeedsAttention" },
            {
                _id: 1,
                reExRegistrationId: 1,
                orsId: 1,
                oldSiteNumber: 1,
                newSiteNumber: 1,
                attempts: 1,
                lastError: 1,
            },
        )
        .limit(SHOWN)
        .toArray(),
});

// B. A conflict names its registration, ORS ID and the old number; its renumbering holds the same three.
print(
    "B. renumbering conflicts with no renumbering for Case Management (expected: unrecorded 0 once the backfill has run)",
);
{
    const unrecorded = [];
    let checked = 0;
    conflicts
        .find(
            { ...real, kind: "InterimSiteRenumbered" },
            {
                _id: 1,
                reExRegistrationId: 1,
                registrationId: 1,
                orsId: 1,
                siteNumber: 1,
            },
        )
        .toArray()
        .forEach((conflict) => {
            checked++;
            const recorded =
                conflict.registrationId != null &&
                conflict.siteNumber != null &&
                renumberings.countDocuments({
                    registrationId: conflict.registrationId,
                    orsId: conflict.orsId ?? null,
                    oldSiteNumber: conflict.siteNumber,
                }) > 0;
            if (!recorded) {
                unrecorded.push(conflict);
            }
        });
    printjson({
        conflicts: checked,
        unrecorded: unrecorded.length,
        shown: unrecorded.slice(0, SHOWN),
    });
}

// C. The ORS's current version must hold an interim site numbered as the renumbering says, renumbered from its old number.
print(
    "C. renumberings the model's ORS does not hold as renumbered (expected: notHeld 0)",
);
{
    const notHeld = [];
    let checked = 0;
    renumberings
        .find(real, {
            _id: 1,
            overseasSiteId: 1,
            orsId: 1,
            oldSiteNumber: 1,
            newSiteNumber: 1,
        })
        .toArray()
        .forEach((renumbering) => {
            checked++;
            const ors = overseasSiteVersions
                .find(
                    { entityId: renumbering.overseasSiteId, isCurrent: true },
                    { _id: 0, interimSites: 1 },
                )
                .limit(1)
                .toArray()[0];
            const held = (ors?.interimSites ?? []).some(
                (interim) =>
                    interim.siteNumber === renumbering.newSiteNumber &&
                    (interim.previousSiteNumbers ?? []).includes(
                        renumbering.oldSiteNumber,
                    ),
            );
            if (!held) {
                notHeld.push(renumbering);
            }
        });
    printjson({
        checked,
        notHeld: notHeld.length,
        shown: notHeld.slice(0, SHOWN),
    });
}
