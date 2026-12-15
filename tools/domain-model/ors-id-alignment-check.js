// RA-867: read-only check for ORS IDs an alignment cannot fix, or should look at first.
//   mongosh "<connection string>/<database>" --file ors-id-alignment-check.js
//
// The ORS ID alignment (PUT /admin/registrations/{registrationNumber}/overseas-sites/ors-ids) names an ORS by the ID
// it holds now. It cannot reach a site with no ID, and refuses a "from" held by two different sites in one year
// (ambiguous_ors_id): both are fixed by hand. A malformed ID (not 001 to 999) can be corrected through it. This lists,
// per registration number, leaving out withdrawn and rejected applications, as the alignment does:
//   A. sites with no ORS ID;
//   B. sites with a malformed ORS ID;
//   C. ORS IDs held by more than one site in the same year (the same application or two of one registration's);
//   D. ORS IDs that a registration's sites hold under different site names in different years (worth a look: one ID
//      should be one physical site).
//
// find with projections only, no aggregate, so it is safe to run against production. It prints registration numbers,
// years, site ids and ORS IDs only: no names or addresses, except the site names in D, which are business names.

const legacy = db.getCollection("accreditationApplications");
const valid = /^(?!000)\d{3}$/;
// How many entries of each list to print; the counts are always complete.
const SHOWN = 50;

const byRegistration = new Map();
legacy
    .find(
        {
            registrationReference: { $type: "string" },
            "overseasSites.sites.0": { $exists: true },
            applicationStatus: { $nin: ["Withdrawn", "Rejected"] },
        },
        {
            _id: 0,
            registrationReference: 1,
            year: 1,
            "overseasSites.sites.siteId": 1,
            "overseasSites.sites.orsId": 1,
            "overseasSites.sites.siteName": 1,
        },
    )
    .forEach((application) => {
        const rows =
            byRegistration.get(application.registrationReference) ?? [];
        for (const site of application.overseasSites.sites) {
            rows.push({
                year: application.year,
                siteId: site.siteId,
                orsId: site.orsId ?? null,
                siteName: site.siteName ?? "",
            });
        }
        byRegistration.set(application.registrationReference, rows);
    });

const missing = [];
const malformed = [];
const sharedInAYear = [];
const namesDiffer = [];
for (const [registrationNumber, rows] of byRegistration) {
    const perYear = new Map();
    const namesById = new Map();
    for (const row of rows) {
        if (row.orsId === null || row.orsId === "") {
            missing.push({
                registrationNumber,
                year: row.year,
                siteId: row.siteId,
            });
            continue;
        }
        if (!valid.test(row.orsId)) {
            malformed.push({
                registrationNumber,
                year: row.year,
                siteId: row.siteId,
                orsId: row.orsId,
            });
        }
        const key = `${row.year}|${row.orsId}`;
        perYear.set(key, (perYear.get(key) ?? 0) + 1);
        const names = namesById.get(row.orsId) ?? new Set();
        names.add(row.siteName.trim().toLowerCase());
        namesById.set(row.orsId, names);
    }
    for (const [key, count] of perYear) {
        if (count > 1) {
            const [year, orsId] = key.split("|");
            sharedInAYear.push({
                registrationNumber,
                year: Number(year),
                orsId,
                sites: count,
            });
        }
    }
    for (const [orsId, names] of namesById) {
        if (names.size > 1) {
            namesDiffer.push({
                registrationNumber,
                orsId,
                siteNames: [...names],
            });
        }
    }
}

print(`Registrations with overseas sites: ${byRegistration.size}`);
print(`A. sites with no ORS ID (fix by hand): ${missing.length}`);
printjson(missing.slice(0, SHOWN));
print(
    `B. sites with a malformed ORS ID (the alignment can correct these): ${malformed.length}`,
);
printjson(malformed.slice(0, SHOWN));
print(
    `C. ORS IDs held by more than one site in a year (ambiguous_ors_id; fix by hand): ${sharedInAYear.length}`,
);
printjson(sharedInAYear.slice(0, SHOWN));
print(
    `D. ORS IDs held under different site names in different years (check before aligning): ${namesDiffer.length}`,
);
printjson(namesDiffer.slice(0, SHOWN));
print(`Each list is cut at ${SHOWN} entries; the counts are complete.`);
