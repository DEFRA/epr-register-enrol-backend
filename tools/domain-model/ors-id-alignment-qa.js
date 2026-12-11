// RA-867: QA fixtures and checks for the ORS ID alignment
// (PUT /admin/registrations/{registrationNumber}/overseas-sites/ors-ids).
//
// Run against LOCAL docker, dev or test only, never prod:
//   mongosh "<connection string>/<database>" --eval 'var mode="seed"'   --file ra-867-ors-id-alignment-qa.js
//   (call the endpoint, see ra-867-ors-id-alignment-qa.md for each scenario)
//   mongosh "<connection string>/<database>" --eval 'var mode="check"'  --file ra-867-ors-id-alignment-qa.js
//   mongosh "<connection string>/<database>" --eval 'var mode="cleanup"' --file ra-867-ors-id-alignment-qa.js
//
// seed: two legacy applications (2026, 2027) for registration number R27QA0000008670PL, organisation "QA-RA867",
//   each holding ORS 001 (Lisbon), 002 (Porto) and 007 (Faro). 2027's Faro has an undo copy (previousSites) holding
//   007. Neither has a Case Management work item, so Case Management is not called. The domain model gets them on the
//   first real (not dry-run) alignment, when the dual-write unit of work migrates the registration.
// check: prints the IDs everywhere they are held and PASS/FAIL on the invariants that must hold after ANY alignment.
// cleanup: removes the fixtures, their domain-model records and the alignment records.
//
// The backend must run with DomainModel__DualWrite=true and DomainModel__LegacyWrites=true (503 otherwise).

const NUMBER = "R27QA0000008670PL";
const ORG = "QA-RA867";
const REG = "QA-RA867-REG";
const ORG_NUMBER = 999867;
const EARLIER_YEAR = 2026;
const LATER_YEAR = 2027;
const FARO_SITE_ID = 7;
const SEEDED_ORS_COUNT = 3;
const VALID_ORS_ID = /^(?!000)\d{3}$/;
const legacy = db.getCollection("accreditationApplications");
const registrations = db.getCollection("registrationVersions");
const sites = db.getCollection("overseasSiteVersions");
const accreditations = db.getCollection("accreditationVersions");
const applicationVersions = db.getCollection("applicationVersions");
const alignments = db.getCollection("orsIdAlignments");
const results = [];
// Set by --eval 'var mode="..."': a global in mongosh, read through globalThis so it is declared here.
const mode = globalThis.mode;

function check(name, fn) {
    try {
        results.push([fn() ? "PASS" : "FAIL", name]);
    } catch (e) {
        results.push(["FAIL", name + " (" + e.message + ")"]);
    }
}

function site(siteId, orsId, siteName, previous) {
    const doc = {
        siteId,
        orsId,
        siteName,
        country: "Portugal",
        selected: true,
        operationCodes: [],
    };
    if (previous) {
        doc.previousSites = [
            {
                siteId,
                orsId: previous,
                siteName,
                country: "Portugal",
                operationCodes: [],
            },
        ];
    }
    return doc;
}

function modelRegistrationIds() {
    return registrations
        .find({ reExRegistrationId: REG }, { entityId: 1 })
        .toArray()
        .map((r) => r.entityId);
}

function cleanup() {
    const regIds = modelRegistrationIds();
    const appIds = legacy
        .find({ organisationId: ORG }, { _id: 1 })
        .toArray()
        .map((a) => a._id);
    print(
        "removed legacy: " +
            legacy.deleteMany({ organisationId: ORG }).deletedCount,
    );
    print(
        "removed model ORSs: " +
            sites.deleteMany({ registrationId: { $in: regIds } }).deletedCount,
    );
    print(
        "removed model accreditations: " +
            accreditations.deleteMany({ registrationId: { $in: regIds } })
                .deletedCount,
    );
    print(
        "removed model applications: " +
            applicationVersions.deleteMany({ entityId: { $in: appIds } })
                .deletedCount,
    );
    print(
        "removed model registrations: " +
            registrations.deleteMany({ reExRegistrationId: REG }).deletedCount,
    );
    print(
        "removed alignment records: " +
            alignments.deleteMany({ registrationNumber: NUMBER }).deletedCount,
    );
}

if (mode === "cleanup") {
    cleanup();
} else if (mode === "seed") {
    cleanup();
    for (const year of [EARLIER_YEAR, LATER_YEAR]) {
        legacy.insertOne({
            organisationId: ORG,
            registrationId: REG,
            registrationReference: NUMBER,
            organisationName: "QA RA-867 Exporter Ltd",
            orgId: ORG_NUMBER,
            nation: "England",
            materialType: "Plastic",
            year,
            applicationStatus: "Approved",
            version: NumberLong(0),
            createdAt: new Date(),
            updatedAt: new Date(),
            overseasSites: {
                sites: [
                    site(1, "001", "Lisbon"),
                    site(2, "002", "Porto"),
                    site(FARO_SITE_ID, "007", "Faro", year === LATER_YEAR ? "007" : null),
                ],
            },
        });
    }
    print(
        "seeded " +
            NUMBER +
            ": 2026 and 2027, ORS 001 Lisbon, 002 Porto, 007 Faro",
    );
} else if (mode === "check") {
    const apps = legacy
        .find({ registrationReference: NUMBER })
        .sort({ year: 1 })
        .toArray();
    const regIds = modelRegistrationIds();
    const current = sites
        .find({ registrationId: { $in: regIds }, isCurrent: true })
        .toArray();

    print("Legacy, by year (siteName: orsId [undo copies]):");
    for (const a of apps) {
        print(
            "  " +
                a.year +
                ": " +
                a.overseasSites.sites
                    .map(
                        (s) =>
                            s.siteName +
                            ": " +
                            s.orsId +
                            (s.previousSites
                                ? " [" +
                                  s.previousSites
                                      .map((p) => p.orsId)
                                      .join(",") +
                                  "]"
                                : ""),
                    )
                    .join("; "),
        );
    }
    print(
        "Domain model current ORSs (orsId, status): " +
            current.map((o) => (o.orsId ?? "null") + " " + o.status).join("; "),
    );
    print(
        "Alignment records: " +
            alignments.countDocuments({ registrationNumber: NUMBER }),
    );

    check("AC2: a site keeps one ORS ID across years", () =>
        ["Lisbon", "Porto", "Faro"].every(
            (name) =>
                new Set(
                    apps.map(
                        (a) =>
                            a.overseasSites.sites.find(
                                (s) => s.siteName === name,
                            ).orsId,
                    ),
                ).size === 1,
        ),
    );
    check("AC2: no two different sites share an ORS ID", () => {
        const latest = apps[apps.length - 1].overseasSites.sites.map(
            (s) => s.orsId,
        );
        return new Set(latest).size === latest.length;
    });
    check("AC2: every ORS ID is 001 to 999", () =>
        apps.every((a) =>
            a.overseasSites.sites.every((s) =>
                VALID_ORS_ID.test(s.orsId),
            ),
        ),
    );
    check("Undo copies follow the live site's ID", () =>
        apps.every((a) =>
            a.overseasSites.sites.every(
                (s) =>
                    !s.previousSites ||
                    s.previousSites.every((p) => p.orsId === s.orsId),
            ),
        ),
    );
    check("SiteIds are never changed (1, 2, 7)", () =>
        apps.every(
            (a) =>
                a.overseasSites.sites.map((s) => s.siteId).join() === "1,2,7",
        ),
    );
    if (current.length > 0) {
        check("Legacy and the domain model hold the same ORS IDs", () => {
            const legacyIds = new Set(
                apps.flatMap((a) => a.overseasSites.sites.map((s) => s.orsId)),
            );
            const modelIds = new Set(
                current
                    .filter((o) => o.status !== "Discarded")
                    .map((o) => o.orsId),
            );
            return (
                legacyIds.size === modelIds.size &&
                [...legacyIds].every((id) => modelIds.has(id))
            );
        });
        check(
            "No current ORS was created by the alignment (still three)",
            () =>
                current.filter((o) => o.status !== "Discarded").length ===
                SEEDED_ORS_COUNT,
        );
        check(
            "Every corrected ORS version says why (reason OrsIdCorrected)",
            () =>
                sites
                    .find({
                        registrationId: { $in: regIds },
                        "lastChange.reason": "OrsIdCorrected",
                    })
                    .toArray()
                    .every((o) => Boolean(o.lastChange.details?.from)),
        );
    } else {
        print("(no domain model records yet: run a real alignment first)");
    }
    results.forEach(([r, n]) => print(r + "  " + n));
    print(results.every(([r]) => r === "PASS") ? "ALL PASS" : "SOME FAILED");
} else {
    print('Set mode: --eval \'var mode="seed"\' (or "check", "cleanup")');
}
