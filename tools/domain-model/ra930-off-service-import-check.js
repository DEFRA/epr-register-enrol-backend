// RA-930: read-only check of the 2027 accreditations imported as approved off service, for the reviewer of the dry run
// (before: nothing holds the numbers) and to confirm an apply (after: each is held once, approved and linked to its
// case). Safe in prod: find and countDocuments with projections only, no aggregate, no writes.
//
//   mongosh "<connection string>/<database>" \
//     --eval "RA930_ACCREDITATION_NUMBERS=['A27EX5009300001PL','A27ER5009310001GL']" \
//     --file ra930-off-service-import-check.js
//
// For each accreditation number it prints the legacy applications holding it (what the accreditation API serves today,
// with ReadFromModel off) and the current domain-model accreditations holding it, then a verdict:
//   PASS  exactly one application holds it: approved, 2027, approved from a date, linked to its case, no payment
//   NONE  nothing holds it (expected before the apply, or after a dry run)
//   FAIL  anything else, with the reasons
// The domain-model accreditation is reported, not judged: it is written through the seed dual writer, which depends
// on the environment's DomainModel flags.
//
// It prints numbers, ids, statuses and dates only: no names, addresses or contact details.

const numbers =
    typeof RA930_ACCREDITATION_NUMBERS !== "undefined" &&
    Array.isArray(RA930_ACCREDITATION_NUMBERS)
        ? RA930_ACCREDITATION_NUMBERS
        : [];
if (numbers.length === 0) {
    throw new Error(
        "ra930-off-service-import-check: set RA930_ACCREDITATION_NUMBERS to the accreditation numbers to check, with --eval.",
    );
}

const legacy = db.getCollection("accreditationApplications");
const accreditationVersions = db.getCollection("accreditationVersions");

const applicationProjection = {
    _id: 1,
    year: 1,
    orgId: 1,
    registrationReference: 1,
    applicationStatus: 1,
    accreditedFrom: 1,
    caseManagementWorkItemId: 1,
    applicationReference: 1,
    paymentReference: 1,
    "overseasSites.sites.selected": 1,
};

const IMPORT_YEAR = 2027;

function problemsOf(application) {
    const problems = [];
    if (application.applicationStatus !== "Approved") {
        problems.push(`status ${application.applicationStatus}`);
    }
    if (application.year !== IMPORT_YEAR) {
        problems.push(`year ${application.year}`);
    }
    if (!application.accreditedFrom) {
        problems.push("no accreditedFrom");
    }
    if (!application.caseManagementWorkItemId) {
        problems.push("no case linked");
    }
    if (application.paymentReference) {
        problems.push("has a payment reference");
    }
    return problems;
}

let failures = 0;
for (const number of numbers) {
    const applications = legacy
        .find({ accreditationReference: number }, applicationProjection)
        .toArray();
    const models = accreditationVersions
        .find(
            { accreditationNumber: number, isCurrent: true },
            { _id: 0, entityId: 1, year: 1, status: 1 },
        )
        .toArray();

    let verdict;
    const reasons = [];
    if (applications.length === 0) {
        verdict = "NONE";
    } else if (applications.length > 1) {
        verdict = "FAIL";
        reasons.push(`${applications.length} applications hold it`);
    } else {
        reasons.push(...problemsOf(applications[0]));
        verdict = reasons.length === 0 ? "PASS" : "FAIL";
    }
    if (verdict === "FAIL") {
        failures++;
    }

    const why = reasons.length > 0 ? ": " + reasons.join("; ") : "";
    print(`${verdict}  ${number}${why}`);
    printjson({
        applications: applications.map((a) => ({
            id: a._id,
            year: a.year,
            orgId: a.orgId,
            registrationReference: a.registrationReference,
            applicationStatus: a.applicationStatus,
            accreditedFrom: a.accreditedFrom,
            caseManagementWorkItemId: a.caseManagementWorkItemId ?? null,
            applicationReference: a.applicationReference ?? null,
            selectedOverseasSites: (a.overseasSites?.sites ?? []).filter(
                (s) => s.selected,
            ).length,
        })),
        domainModelAccreditations: models,
    });
}

print(`${numbers.length} checked, ${failures} failing`);
