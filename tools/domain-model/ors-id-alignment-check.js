// RA-867: read-only check for ORS IDs an alignment cannot fix, or should look at first.
//   mongosh "<connection string>/<database>" --file ors-id-alignment-check.js
//
// The ORS ID alignment (PUT /admin/registrations/{registrationNumber}/overseas-sites/ors-ids) names an ORS by the ID
// it holds now. It cannot reach a site with no ID, and refuses a "from" held by two different sites in one year
// (ambiguous_ors_id): both are fixed by hand. A malformed ID (not 001 to 999) can be corrected through it. This lists,
// per registration number:
//   A. sites with no ORS ID;
//   B. sites with a malformed ORS ID;
//   C. ORS IDs on records of one year that are not shown to be one site: twice on one application, or on two of a
//      registration's applications with a different or missing name, address or country. One site on both is not listed;
//   D. ORS IDs that a registration's sites hold under different site names in different years (worth a look: one ID
//      should be one physical site).
//
// find with projections only, no aggregate, so it is safe to run against production. It prints registration numbers,
// years, site ids and ORS IDs only: no names or addresses, except the site names in D, which are business names.

const legacy = db.getCollection("accreditationApplications");
const valid = /^(?!000)\d{3}$/;
// How many entries of each list to print; the counts are always complete.
const SHOWN = 50;

const normalise = (value) => (value ?? "").trim().toLowerCase();

// The same comparison as OrsIdRegistrationReader.AddressOf and OrsIdAlignmentPlanner.AreOneSite.
const addressOf = (site) => {
    const parts = [
        site.addressLine1,
        site.addressLine2,
        site.townOrCity,
        site.stateOrRegion,
        site.postcode,
    ]
        .map(normalise)
        .filter((part) => part !== "");
    if (parts.length === 0) {
        return site.siteAddress;
    }
    return normalise(site.addressLine1) === "" ? null : parts.join(", ");
};
const areOneSite = (records) =>
    records.length === 1 ||
    (new Set(records.map((r) => r.applicationId)).size === records.length &&
        records.every((r) => r.details.every((detail) => detail !== "")) &&
        new Set(records.map((r) => JSON.stringify(r.details))).size === 1);

const byRegistration = new Map();
legacy
    .find(
        {
            registrationReference: { $type: "string" },
            "overseasSites.sites.0": { $exists: true },
        },
        {
            registrationReference: 1,
            year: 1,
            "overseasSites.sites.siteId": 1,
            "overseasSites.sites.orsId": 1,
            "overseasSites.sites.siteName": 1,
            "overseasSites.sites.siteAddress": 1,
            "overseasSites.sites.addressLine1": 1,
            "overseasSites.sites.addressLine2": 1,
            "overseasSites.sites.townOrCity": 1,
            "overseasSites.sites.stateOrRegion": 1,
            "overseasSites.sites.postcode": 1,
            "overseasSites.sites.country": 1,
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
                applicationId: application._id.toString(),
                details: [site.siteName, addressOf(site), site.country].map(
                    normalise,
                ),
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
        perYear.set(key, [...(perYear.get(key) ?? []), row]);
        const names = namesById.get(row.orsId) ?? new Set();
        names.add(row.siteName.trim().toLowerCase());
        namesById.set(row.orsId, names);
    }
    for (const [key, records] of perYear) {
        if (!areOneSite(records)) {
            const [year, orsId] = key.split("|");
            sharedInAYear.push({
                registrationNumber,
                year: Number(year),
                orsId,
                sites: records.length,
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
    `C. ORS IDs on records of one year not shown to be one site (ambiguous_ors_id; fix by hand): ${sharedInAYear.length}`,
);
printjson(sharedInAYear.slice(0, SHOWN));
print(
    `D. ORS IDs held under different site names in different years (check before aligning): ${namesDiffer.length}`,
);
printjson(namesDiffer.slice(0, SHOWN));
print(`Each list is cut at ${SHOWN} entries; the counts are complete.`);
