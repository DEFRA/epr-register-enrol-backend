// RA-883: QA fixtures and checks for the organisation address correction
// (OrganisationAddressCorrectionMigration, Migrations:Ra883OrganisationAddressCorrection).
//
// Run against LOCAL docker, dev or test only, never prod. Every mode refuses to run without confirmNotProd=true:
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
//   database, never one that holds the real Exim Routes UK Ltd.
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

function check(name, fn) {
    try {
        results.push([fn() ? "PASS" : "FAIL", name]);
    } catch (e) {
        results.push(["FAIL", name + " (" + e.message + ")"]);
    }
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
        applicationReference:
            REFERENCE_PREFIX + reExId + "-" + year + "-" + status,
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
    print(
        "removed legacy: " +
            legacy.deleteMany({
                organisationId: { $in: [REEX_ID, OTHER_REEX_ID] },
            }).deletedCount,
    );
    print(
        "removed domain organisations: " +
            organisations.deleteMany({
                reExOrganisationId: { $in: [REEX_ID, OTHER_REEX_ID] },
            }).deletedCount,
    );
}

function show(label, doc) {
    print(
        label +
            ": " +
            JSON.stringify({
                address:
                    doc.companyRegisteredAddress ??
                    doc.formattedRegisteredAddress,
                postcode:
                    doc.companyRegisterAddressPostcode ??
                    doc.registeredAddress?.postcode,
                status: doc.applicationStatus,
                version: doc.version,
            }),
    );
}

if (mode === "cleanup") {
    cleanup();
} else if (mode === "seed") {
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
            "Refusing to seed: this database already holds " +
                real +
                " record(s) for organisation " +
                ORG_NUMBER +
                " that are not QA fixtures. Use an empty QA database.",
        );
    }
    cleanup();
    legacy.insertOne(application(REEX_ID, ORG_NUMBER, 2026, "Submitted"));
    legacy.insertOne(application(REEX_ID, ORG_NUMBER, 2027, "Approved"));
    legacy.insertOne(application(REEX_ID, null, 2027, "Saved"));
    legacy.insertOne(
        application(OTHER_REEX_ID, OTHER_ORG_NUMBER, 2027, "Approved"),
    );
    organisations.insertOne(organisation(REEX_ID, ORG_NUMBER));
    organisations.insertOne(organisation(OTHER_REEX_ID, OTHER_ORG_NUMBER));
    print(
        "seeded: 3 applications and 1 domain organisation for 500038, plus a decoy application and organisation " +
            "for 500039, all holding the OLD address.",
    );
} else if (mode === "check") {
    const targets = legacy
        .find({ organisationId: REEX_ID })
        .sort({ year: 1, applicationStatus: 1 })
        .toArray();
    const decoy = legacy.findOne({ organisationId: OTHER_REEX_ID });
    const org = organisations.findOne({ reExOrganisationId: REEX_ID });
    const decoyOrg = organisations.findOne({
        reExOrganisationId: OTHER_REEX_ID,
    });

    targets.forEach((a) =>
        show("application " + a.year + " " + a.applicationStatus, a),
    );
    if (org) show("domain organisation", org);
    if (decoy) show("decoy application (500039)", decoy);

    const applied = targets.every(
        (a) =>
            a.companyRegisteredAddress === NEW_ADDRESS &&
            a.companyRegisterAddressPostcode === NEW_POSTCODE,
    );
    const untouched = targets.every(
        (a) =>
            a.companyRegisteredAddress === OLD_ADDRESS &&
            a.companyRegisterAddressPostcode === OLD_POSTCODE,
    );

    check(
        "the three fixture applications are still there",
        () => targets.length === 3,
    );
    const state = applied
        ? "APPLIED"
        : untouched
          ? "UNCHANGED (disabled or dry run)"
          : "MIXED";
    print("state: " + state);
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
        () =>
            org !== null &&
            (applied
                ? org.formattedRegisteredAddress === NEW_ADDRESS &&
                  org.registeredAddress?.postcode === NEW_POSTCODE
                : org.formattedRegisteredAddress === OLD_ADDRESS &&
                  org.registeredAddress?.postcode === OLD_POSTCODE),
    );
    check("status and references are as seeded", () =>
        targets.every(
            (a) =>
                a.applicationReference ===
                REFERENCE_PREFIX +
                    REEX_ID +
                    "-" +
                    a.year +
                    "-" +
                    a.applicationStatus,
        ),
    );
    check(
        "the decoy application for 500039 is untouched",
        () =>
            decoy !== null &&
            decoy.companyRegisteredAddress === OLD_ADDRESS &&
            decoy.companyRegisterAddressPostcode === OLD_POSTCODE &&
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
            }) === 4 &&
            organisations.countDocuments({
                reExOrganisationId: { $in: [REEX_ID, OTHER_REEX_ID] },
            }) === 2,
    );

    for (const [verdict, name] of results) {
        print(verdict + "  " + name);
    }
    const failed = results.filter(([verdict]) => verdict === "FAIL");
    print(
        failed.length === 0
            ? "ALL PASS (" + state + ")"
            : failed.length + " FAIL (" + state + ")",
    );
} else {
    print(
        'Set mode: --eval \'var mode="seed"|"check"|"cleanup", confirmNotProd=true\'',
    );
}
