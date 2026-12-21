// RA-933: read-only check for queried interim site changes the domain model may have missed on grant.
//   mongosh "<connection string>/<database>" --file renumbered-interim-grant-check.js
//
// Before RA-933, granting a change request item applied the operator's queried answers to an interim site in the model
// only when the model held that interim site under the legacy site's number. The migration renumbers an SN-000N (or
// clashing) interim site into the model's numbers and records the old one in previousSiteNumbers, while legacy keeps the
// old number until the cut, so the change reached legacy and silently missed the model. This lists, for each change
// request item with queried interim site answers:
//   A. Approved items whose interim site the migration renumbered, where an answered field now differs between legacy
//      and the model: the change was most likely lost and needs correcting in the model;
//   B. items whose legacy interim site the model does not hold under any number: once RA-933 is deployed, granting an
//      in-flight one fails (and rolls back) rather than skipping it, so it needs looking at before it is approved;
//   C. counts only: renumbered sites that already agree, and items whose application or ORS is not in the model.
//
// find with projections only, no aggregate, so it is safe to run against production. It prints request ids, ORS ids,
// interim site numbers and the names of the fields that differ: no names, addresses or contact details.

const changeRequests = db.getCollection("accreditationChangeRequests");
const legacyApplications = db.getCollection("accreditationApplications");
const applicationVersions = db.getCollection("applicationVersions");
const overseasSiteVersions = db.getCollection("overseasSiteVersions");
const FINISHED = ["Rejected", "Withdrawn"];
// How many entries of each list to print; the counts are always complete.
const SHOWN = 50;

// Each answered interim site field, read from a legacy interim site and from a model interim site entry.
const FIELDS = [
    ["siteName", (l) => l.siteName, (m) => m.siteName],
    ["country", (l) => l.country, (m) => m.address?.country],
    ["addressLine1", (l) => l.addressLine1, (m) => m.address?.line1],
    ["addressLine2", (l) => l.addressLine2, (m) => m.address?.line2],
    ["townOrCity", (l) => l.townOrCity, (m) => m.address?.townOrCity],
    ["stateOrRegion", (l) => l.stateOrRegion, (m) => m.address?.region],
    ["postcode", (l) => l.postcode, (m) => m.address?.postcode],
    ["contactName", (l) => l.contactName, (m) => m.contact?.fullName],
    ["contactEmail", (l) => l.contactEmail, (m) => m.contact?.email],
    ["contactPhone", (l) => l.contactPhone, (m) => m.contact?.phone],
    [
        "operationCodes",
        (l) => (l.operationCodes ?? []).join(","),
        (m) => (m.operationCodes ?? []).join(","),
    ],
];

function objectIdOrNull(value) {
    try {
        return value ? ObjectId(value) : null;
    } catch (e) {
        return null;
    }
}

// The legacy site's interim sites, the pre-RA-603 singular one included.
function legacyInterims(site) {
    const list = site.interimSites ?? [];
    if (list.length === 0 && site.interimSite) {
        return [site.interimSite];
    }
    return list;
}

// As LegacySiteMapper.FindInterim: by the current number, or the one the migration renumbered it from.
function findModelInterim(ors, siteNumber) {
    return (ors.interimSites ?? []).find(
        (i) =>
            i.siteNumber === siteNumber ||
            (i.previousSiteNumbers ?? []).includes(siteNumber),
    );
}

function normalise(value) {
    return value === undefined || value === null ? "" : String(value);
}

const lost = [];
const missing = [];
let agreeing = 0;
let notInModel = 0;
let itemsChecked = 0;

changeRequests
    .find(
        { "sites.answers.interimSites.0": { $exists: true } },
        {
            applicationId: 1,
            "sites.siteId": 1,
            "sites.orsId": 1,
            "sites.status": 1,
            "sites.accreditationApplicationId": 1,
            "sites.answers.interimSites": 1,
        },
    )
    .forEach((request) => {
        for (const item of request.sites ?? []) {
            const answers = item.answers?.interimSites ?? [];
            if (answers.length === 0 || FINISHED.includes(item.status)) {
                continue;
            }
            itemsChecked++;
            const applicationId = objectIdOrNull(
                item.accreditationApplicationId ?? request.applicationId,
            );
            const legacy =
                applicationId &&
                legacyApplications.findOne(
                    { _id: applicationId },
                    { "overseasSites.sites": 1 },
                );
            const legacySite = (legacy?.overseasSites?.sites ?? []).find(
                (s) => s.siteId === item.siteId,
            );
            const application =
                applicationId &&
                applicationVersions.findOne(
                    { entityId: applicationId, isCurrent: true },
                    { registrationId: 1 },
                );
            const ors =
                application?.registrationId &&
                overseasSiteVersions.findOne(
                    {
                        registrationId: application.registrationId,
                        orsId: item.orsId,
                        isCurrent: true,
                    },
                    { orsId: 1, interimSites: 1 },
                );
            if (!legacySite || !ors) {
                notInModel++;
                continue;
            }

            for (const answer of answers) {
                const legacyInterim = legacyInterims(legacySite).find(
                    (i) => i.siteId === answer.siteId,
                );
                if (!legacyInterim) {
                    // An answer for an interim site legacy no longer holds changed nothing there either.
                    continue;
                }
                const modelInterim = findModelInterim(
                    ors,
                    legacyInterim.siteNumber,
                );
                const row = {
                    requestId: request._id,
                    itemStatus: item.status,
                    orsId: item.orsId,
                    legacyNumber: legacyInterim.siteNumber,
                };
                if (!modelInterim) {
                    missing.push(row);
                    continue;
                }
                if (modelInterim.siteNumber === legacyInterim.siteNumber) {
                    // Not renumbered: the grant always found these.
                    continue;
                }
                const differing = FIELDS.filter(
                    ([name, ofLegacy, ofModel]) =>
                        answer[name] !== undefined &&
                        answer[name] !== null &&
                        normalise(ofLegacy(legacyInterim)) !==
                            normalise(ofModel(modelInterim)),
                ).map(([name]) => name);
                if (item.status === "Approved" && differing.length > 0) {
                    lost.push({
                        ...row,
                        modelNumber: modelInterim.siteNumber,
                        differing: differing.join(","),
                    });
                } else {
                    agreeing++;
                }
            }
        }
    });

print(
    `Items with queried interim site answers checked (not rejected or withdrawn): ${itemsChecked}`,
);
print(
    `\nA. Approved, renumbered interim site, answered field differs between legacy and the model: ${lost.length}`,
);
lost.slice(0, SHOWN).forEach((r) =>
    print(
        `  request ${r.requestId}  ORS ${r.orsId}  interim ${r.legacyNumber} -> ${r.modelNumber}  differs: ${r.differing}`,
    ),
);
print(
    `\nB. Legacy interim site not in the model under any number (a grant fails once RA-933 is deployed): ${missing.length}`,
);
missing
    .slice(0, SHOWN)
    .forEach((r) =>
        print(
            `  request ${r.requestId}  item ${r.itemStatus}  ORS ${r.orsId}  interim ${r.legacyNumber}`,
        ),
    );
print(
    `\nC. Renumbered interim sites that agree, or whose item is not yet approved: ${agreeing}`,
);
print(
    `   Items whose legacy site, application or ORS is not in the model (not migrated): ${notInModel}`,
);
print(
    lost.length + missing.length === 0
        ? "\nNOTHING TO FIX"
        : "\nREVIEW THE LISTS ABOVE",
);
