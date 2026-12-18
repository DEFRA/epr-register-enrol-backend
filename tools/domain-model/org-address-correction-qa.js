// RA-883: QA fixtures and checks for the organisation address correction
// (OrganisationAddressCorrectionMigration, Migrations:Ra883OrganisationAddressCorrection).
//
// Run against LOCAL docker, dev or test only, never prod. Every mode refuses to run without confirmNotProd=true, and
// refuses a non-local host unless the exact database is named with var allowDatabase="<name>":
//   mongosh "<connection string>/<database>" --eval 'var mode="seed", confirmNotProd=true'    --file org-address-correction-qa.js
//   (start the backend with Migrations__Ra883OrganisationAddressCorrection__Enabled=true for the dry run, then with
//    __Apply=true and __SpotCheckConfirmedBy=<your name>; see org-address-correction-qa.md for each scenario)
//   mongosh "<connection string>/<database>" --eval 'var mode="check", confirmNotProd=true'   --file org-address-correction-qa.js
//   mongosh "<connection string>/<database>" --eval 'var mode="cleanup", confirmNotProd=true' --file org-address-correction-qa.js
//
// seed: three legacy applications for organisation 500038 (2026, 2027, and a 2027 draft that has no OrgId yet), each
//   holding the OLD registered address and postcode, a domain-model organisation holding the old address, and, as
//   decoys that must never change, a legacy application and a domain organisation for organisation 500039 holding the
//   same old text. The ReEx organisation id is QA-RA883, so none of this collides with a real organisation's data.
//   The migration is hard-coded to organisation 500038, so the fixtures use that number: only ever seed an empty QA
//   database, never one that holds the real Exim Routes UK Ltd (seed refuses if it finds such records).
// check: prints what each record holds now and PASS/FAIL against the invariants that must hold after a dry run (nothing
//   changed) or an apply (the address is the new one everywhere for 500038, the decoys are untouched, no document was
//   added or removed, and the fields the migration must not touch are as seeded).
// cleanup: removes the fixtures.

const ORG_NUMBER = 500038;
const OTHER_ORG_NUMBER = 500039;
const REEX_ID = "QA-RA883";
const OTHER_REEX_ID = "QA-RA883-OTHER";
const OLD_ADDRESS =
    "71-75 Shelton Street, Covent Garden, LONDON, London, WC2H 9JQ";
const OLD_POSTCODE = "WC2H 9JQ";
const NEW_ADDRESS = "40 Ada Lewis House, 1 Dalmeny Avenue, London, N7 0LD";
const NEW_POSTCODE = "N7 0LD";
const REFERENCE_PREFIX = "QA-RA883-";
const EARLIER_YEAR = 2026;
const LATER_YEAR = 2027;
const TARGET_APPLICATIONS = 3;
const FIXTURE_APPLICATIONS = 4;
const FIXTURE_ORGANISATIONS = 2;

const legacy = db.getCollection("accreditationApplications");
const organisations = db.getCollection("organisations");
const results = [];
// Set by --eval 'var mode="..."': a global in mongosh, read through globalThis so it is declared here.
const mode = globalThis.mode;

if (globalThis.confirmNotProd !== true) {
    throw new Error(
        "Refusing to run: pass --eval 'var confirmNotProd=true' to confirm this is not production.",
    );
}

// confirmNotProd is only a typed flag, so also check where the shell is connected: a local database, or one
// the caller names exactly (--eval 'var allowDatabase="<database name>"').
const LOCAL_URI =
    /^mongodb:\/\/([^@/]*@)?(localhost|127\.0\.0\.1|\[::1\]|mongodb|host\.docker\.internal)(:\d+)?([/?]|$)/i;
const targetUri = String(db.getMongo().getURI());
const targetDatabase = db.getName();
if (!LOCAL_URI.test(targetUri) && globalThis.allowDatabase !== targetDatabase) {
    throw new Error(
        `Refusing to run: connected to database "${targetDatabase}" on a host that is not local. ` +
            `Use a local docker database, or name this exact non-prod database with --eval 'var allowDatabase="${targetDatabase}"' after checking it is not production.`,
    );
}

function check(name, fn) {
    try {
        results.push([fn() ? "PASS" : "FAIL", name]);
    } catch (e) {
        results.push(["FAIL", `${name} (${e.message})`]);
    }
}

function referenceOf(reExId, year, status) {
    return `${REFERENCE_PREFIX}${reExId}-${year}-${status}`;
}

function application(reExId, orgId, year, status) {
    return {
        organisationId: reExId,
        orgId,
        organisationName: "QA RA-883 Exim Routes UK Ltd",
        companyRegisteredAddress: OLD_ADDRESS,
        companyRegisterAddressPostcode: OLD_POSTCODE,
        isUkRegisteredAddress: true,
        year,
        materialType: "Paper",
        applicationStatus: status,
        applicationReference: referenceOf(reExId, year, status),
        version: NumberLong(0),
        createdAt: new Date(),
        updatedAt: new Date(),
    };
}

function organisation(reExId, number) {
    return {
        reExOrganisationId: reExId,
        organisationNumber: number,
        name: "QA RA-883 Exim Routes UK Ltd",
        formattedRegisteredAddress: OLD_ADDRESS,
        registeredAddress: { postcode: OLD_POSTCODE },
        updatedAt: new Date(),
    };
}

function cleanup() {
    const removedLegacy = legacy.deleteMany({
        organisationId: { $in: [REEX_ID, OTHER_REEX_ID] },
    }).deletedCount;
    print(`removed legacy: ${removedLegacy}`);
    const removedOrganisations = organisations.deleteMany({
        reExOrganisationId: { $in: [REEX_ID, OTHER_REEX_ID] },
    }).deletedCount;
    print(`removed domain organisations: ${removedOrganisations}`);
}

function show(label, doc) {
    const held = {
        address: doc.companyRegisteredAddress ?? doc.formattedRegisteredAddress,
        postcode:
            doc.companyRegisterAddressPostcode ??
            doc.registeredAddress?.postcode,
        status: doc.applicationStatus,
        version: doc.version,
    };
    print(`${label}: ${JSON.stringify(held)}`);
}

function describeState(applied, untouched) {
    if (applied) {
        return "APPLIED";
    }
    return untouched ? "UNCHANGED (disabled or dry run)" : "MIXED";
}

function seed() {
    // The migration is hard-coded to organisation 500038, so seeding fixtures with that number next to the
    // real organisation's records would make a later run see two ReEx organisation ids and abort.
    const real =
        legacy.countDocuments({
            orgId: ORG_NUMBER,
            organisationId: { $ne: REEX_ID },
        }) +
        organisations.countDocuments({
            organisationNumber: ORG_NUMBER,
            reExOrganisationId: { $ne: REEX_ID },
        });
    if (real > 0) {
        throw new Error(
            `Refusing to seed: this database already holds ${real} record(s) for organisation ${ORG_NUMBER} that are not QA fixtures. Use an empty QA database.`,
        );
    }
    cleanup();
    legacy.insertOne(
        application(REEX_ID, ORG_NUMBER, EARLIER_YEAR, "Submitted"),
    );
    legacy.insertOne(application(REEX_ID, ORG_NUMBER, LATER_YEAR, "Approved"));
    legacy.insertOne(application(REEX_ID, null, LATER_YEAR, "Saved"));
    legacy.insertOne(
        application(OTHER_REEX_ID, OTHER_ORG_NUMBER, LATER_YEAR, "Approved"),
    );
    organisations.insertOne(organisation(REEX_ID, ORG_NUMBER));
    organisations.insertOne(organisation(OTHER_REEX_ID, OTHER_ORG_NUMBER));
    print(
        "seeded: 3 applications and 1 domain organisation for 500038, plus a decoy application and organisation " +
            "for 500039, all holding the OLD address.",
    );
}

function readFixtures() {
    return {
        targets: legacy
            .find({ organisationId: REEX_ID })
            .sort({ year: 1, applicationStatus: 1 })
            .toArray(),
        decoy: legacy.findOne({ organisationId: OTHER_REEX_ID }),
        org: organisations.findOne({ reExOrganisationId: REEX_ID }),
        decoyOrg: organisations.findOne({ reExOrganisationId: OTHER_REEX_ID }),
    };
}

function printFixtures({ targets, decoy, org }) {
    for (const a of targets) {
        show(`application ${a.year} ${a.applicationStatus}`, a);
    }
    if (org) {
        show("domain organisation", org);
    }
    if (decoy) {
        show("decoy application (500039)", decoy);
    }
}

function holdsAddress(a, address, postcode) {
    return (
        a.companyRegisteredAddress === address &&
        a.companyRegisterAddressPostcode === postcode
    );
}

function checkTargets({ targets, org }, applied, untouched) {
    check(
        "the three fixture applications are still there",
        () => targets.length === TARGET_APPLICATIONS,
    );
    check(
        "every application holds one address, all old or all new, never a mixture",
        () => applied || untouched,
    );
    check(
        "a run that wrote nothing left every version at 0",
        () => !untouched || targets.every((a) => Number(a.version) === 0),
    );
    check(
        "the domain organisation holds the same address as the applications",
        () => {
            if (org === null) {
                return false;
            }
            const expectedAddress = applied ? NEW_ADDRESS : OLD_ADDRESS;
            const expectedPostcode = applied ? NEW_POSTCODE : OLD_POSTCODE;
            return (
                org.formattedRegisteredAddress === expectedAddress &&
                org.registeredAddress?.postcode === expectedPostcode
            );
        },
    );
    check("status and references are as seeded", () =>
        targets.every(
            (a) =>
                a.applicationReference ===
                referenceOf(REEX_ID, a.year, a.applicationStatus),
        ),
    );
}

function checkDecoys({ decoy, decoyOrg }) {
    check(
        "the decoy application for 500039 is untouched",
        () =>
            decoy !== null &&
            holdsAddress(decoy, OLD_ADDRESS, OLD_POSTCODE) &&
            Number(decoy.version) === 0,
    );
    check(
        "the decoy domain organisation for 500039 is untouched",
        () =>
            decoyOrg !== null &&
            decoyOrg.formattedRegisteredAddress === OLD_ADDRESS &&
            decoyOrg.registeredAddress?.postcode === OLD_POSTCODE,
    );
    check(
        "nothing else was added: exactly 4 fixture applications and 2 organisations",
        () =>
            legacy.countDocuments({
                organisationId: { $in: [REEX_ID, OTHER_REEX_ID] },
            }) === FIXTURE_APPLICATIONS &&
            organisations.countDocuments({
                reExOrganisationId: { $in: [REEX_ID, OTHER_REEX_ID] },
            }) === FIXTURE_ORGANISATIONS,
    );
}

function verify() {
    const fixtures = readFixtures();
    printFixtures(fixtures);

    const applied = fixtures.targets.every((a) =>
        holdsAddress(a, NEW_ADDRESS, NEW_POSTCODE),
    );
    const untouched = fixtures.targets.every((a) =>
        holdsAddress(a, OLD_ADDRESS, OLD_POSTCODE),
    );
    const state = describeState(applied, untouched);
    print(`state: ${state}`);

    checkTargets(fixtures, applied, untouched);
    checkDecoys(fixtures);

    for (const [verdict, name] of results) {
        print(`${verdict}  ${name}`);
    }
    const failed = results.filter(([verdict]) => verdict === "FAIL");
    print(
        failed.length === 0
            ? `ALL PASS (${state})`
            : `${failed.length} FAIL (${state})`,
    );
}

if (mode === "cleanup") {
    cleanup();
} else if (mode === "seed") {
    seed();
} else if (mode === "check") {
    verify();
} else {
    print(
        'Set mode: --eval \'var mode="seed"|"check"|"cleanup", confirmNotProd=true\'',
    );
}
