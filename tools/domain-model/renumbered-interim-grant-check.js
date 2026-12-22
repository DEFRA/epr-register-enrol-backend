// RA-933: read-only check for queried interim site changes the domain model may have missed on grant.
//   mongosh "<connection string>/<database>" --file renumbered-interim-grant-check.js
//
// Before RA-933, granting a change request item applied the operator's queried answers to an interim site in the model
// only when the model held that interim site under the legacy site's number. The migration renumbers an SN-000N (or
// clashing) interim site into the model's numbers and records the old one in previousSiteNumbers, while legacy keeps the
// old number until the cut, so the change reached legacy and silently missed the model. This lists, for each change
// request item with queried interim site answers (not rejected or withdrawn):
//   A. Approved items whose interim site the migration renumbered, where an answered field now differs between legacy
//      and the model: the change may have been lost. These need a look, not a bulk correction: values are compared with
//      surrounding whitespace trimmed and operation codes in any order, but case counts (a case-only rename is a real
//      change), so a difference that does not matter is listed too;
//   B. items whose legacy interim site the model holds under no number: drift worth a look (the unit of work's sync adds
//      it to the model, under its legacy number, on the application's next write);
//   C. counts only: renumbered interim sites that agree or whose item is not yet approved, items with no accreditation
//      application (registration-only), items whose site is no longer on the legacy application, and items whose
//      application or ORS is not in the model (not migrated).
//
// find with projections only, no aggregate, so it is safe to run against production. It prints request ids, ORS ids,
// interim site numbers and the names of the fields that differ: no names, addresses or contact details.

const changeRequests = db.getCollection("accreditationChangeRequests");
const legacyApplications = db.getCollection("accreditationApplications");
const applicationVersions = db.getCollection("applicationVersions");
const overseasSiteVersions = db.getCollection("overseasSiteVersions");
const FINISHED = new Set(["Rejected", "Withdrawn"]);
// AccreditationChangeRequest.IsAccreditationChangeType: the item kinds that belong to an accreditation application.
const ACCREDITATION_CHANGE_TYPES = new Set([
    "add-overseas-site",
    "update-overseas-site",
    "withdraw-overseas-site",
    "upgrade-tonnage-band",
]);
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
        (l) => sortedCodes(l.operationCodes),
        (m) => sortedCodes(m.operationCodes),
    ],
];

const report = {
    itemsChecked: 0,
    lost: [],
    missing: [],
    agreeing: 0,
    registrationOnly: 0,
    legacySiteMissing: 0,
    notInModel: 0,
};

// Operation codes are a set: the order legacy and the model hold them in is not a difference.
function sortedCodes(codes) {
    return [...(codes ?? [])].sort((a, b) => a.localeCompare(b)).join(",");
}

// The ids are stored as strings; one that is not a 24-character hex ObjectId names no application.
function objectIdOrNull(value) {
    return /^[0-9a-f]{24}$/i.test(value ?? "") ? ObjectId(value) : null;
}

// Surrounding whitespace is not a difference; case is.
function normalise(value) {
    return value === undefined || value === null ? "" : String(value).trim();
}

// As AccreditationChangeRequest.AccreditationApplicationIdOf: the item's own, or for an accreditation item stored
// before items carried one, the request's; never for a registered ORS update (an update of an unselected site).
function accreditationApplicationIdOf(request, item) {
    if (item.accreditationApplicationId) {
        return item.accreditationApplicationId;
    }
    const changeType = item.changeType ?? "add-overseas-site";
    const registeredUpdate =
        changeType === "update-overseas-site" && item.selected === false;
    return ACCREDITATION_CHANGE_TYPES.has(changeType) && !registeredUpdate
        ? request.applicationId
        : null;
}

// The legacy site the item is on, matched by site id and ORS id as the grant matches it (ChangeRequestGrant.IsItemSite).
function findLegacySite(applicationId, item) {
    const legacy = legacyApplications.findOne(
        { _id: applicationId },
        { "overseasSites.sites": 1 },
    );
    return (legacy?.overseasSites?.sites ?? []).find(
        (s) => s.siteId === item.siteId && s.orsId === item.orsId,
    );
}

// The item's ORS in the model: the application's current version names the registration.
function findModelOrs(applicationId, item) {
    const application = applicationVersions.findOne(
        { entityId: applicationId, isCurrent: true },
        { registrationId: 1 },
    );
    if (!application?.registrationId) {
        return null;
    }
    return overseasSiteVersions.findOne(
        {
            registrationId: application.registrationId,
            orsId: item.orsId,
            isCurrent: true,
        },
        { orsId: 1, interimSites: 1 },
    );
}

// The legacy site's interim sites, the pre-RA-603 singular one included.
function legacyInterims(site) {
    const list = site.interimSites ?? [];
    return list.length === 0 && site.interimSite ? [site.interimSite] : list;
}

// As LegacySiteMapper.FindInterim: by the current number, or the one the migration renumbered it from.
function findModelInterim(ors, siteNumber) {
    return (ors.interimSites ?? []).find(
        (i) =>
            i.siteNumber === siteNumber ||
            (i.previousSiteNumbers ?? []).includes(siteNumber),
    );
}

// The answered fields whose value differs between the legacy interim site and the model's.
function differingFields(answer, legacyInterim, modelInterim) {
    return FIELDS.filter(
        ([name, ofLegacy, ofModel]) =>
            answer[name] !== undefined &&
            answer[name] !== null &&
            normalise(ofLegacy(legacyInterim)) !==
                normalise(ofModel(modelInterim)),
    ).map(([name]) => name);
}

// Records one queried interim site answer under A, B or C. An answer for an interim site legacy no longer holds
// changed nothing there either, and one on a site the migration did not renumber was always found: neither is counted.
function checkAnswer(row, answer, legacySite, ors) {
    const legacyInterim = legacyInterims(legacySite).find(
        (i) => i.siteId === answer.siteId,
    );
    if (!legacyInterim) {
        return;
    }
    const modelInterim = findModelInterim(ors, legacyInterim.siteNumber);
    if (!modelInterim) {
        report.missing.push({ ...row, legacyNumber: legacyInterim.siteNumber });
        return;
    }
    if (modelInterim.siteNumber === legacyInterim.siteNumber) {
        return;
    }
    const differing = differingFields(answer, legacyInterim, modelInterim);
    if (row.itemStatus === "Approved" && differing.length > 0) {
        report.lost.push({
            ...row,
            legacyNumber: legacyInterim.siteNumber,
            modelNumber: modelInterim.siteNumber,
            differing: differing.join(","),
        });
    } else {
        report.agreeing++;
    }
}

function checkItem(request, item) {
    report.itemsChecked++;
    const applicationId = objectIdOrNull(
        accreditationApplicationIdOf(request, item),
    );
    if (!applicationId) {
        report.registrationOnly++;
        return;
    }
    const legacySite = findLegacySite(applicationId, item);
    if (!legacySite) {
        report.legacySiteMissing++;
        return;
    }
    const ors = findModelOrs(applicationId, item);
    if (!ors) {
        report.notInModel++;
        return;
    }
    const row = {
        requestId: request._id,
        itemStatus: item.status,
        orsId: item.orsId,
    };
    for (const answer of item.answers.interimSites) {
        checkAnswer(row, answer, legacySite, ors);
    }
}

function hasOpenInterimAnswers(item) {
    return (
        (item.answers?.interimSites ?? []).length > 0 &&
        !FINISHED.has(item.status)
    );
}

changeRequests
    .find(
        { "sites.answers.interimSites.0": { $exists: true } },
        {
            applicationId: 1,
            "sites.changeType": 1,
            "sites.selected": 1,
            "sites.siteId": 1,
            "sites.orsId": 1,
            "sites.status": 1,
            "sites.accreditationApplicationId": 1,
            "sites.answers.interimSites": 1,
        },
    )
    .forEach((request) =>
        (request.sites ?? [])
            .filter(hasOpenInterimAnswers)
            .forEach((item) => checkItem(request, item)),
    );

print(
    `Items with queried interim site answers checked (not rejected or withdrawn): ${report.itemsChecked}`,
);
print(
    `\nA. Approved, renumbered interim site, answered field differs between legacy and the model (check each by hand): ${report.lost.length}`,
);
report.lost
    .slice(0, SHOWN)
    .forEach((r) =>
        print(
            `  request ${r.requestId}  ORS ${r.orsId}  interim ${r.legacyNumber} -> ${r.modelNumber}  differs: ${r.differing}`,
        ),
    );
print(
    `\nB. Legacy interim site in the model under no number (the sync adds it on the next write): ${report.missing.length}`,
);
report.missing
    .slice(0, SHOWN)
    .forEach((r) =>
        print(
            `  request ${r.requestId}  item ${r.itemStatus}  ORS ${r.orsId}  interim ${r.legacyNumber}`,
        ),
    );
print(
    `\nC. Renumbered interim sites that agree, or whose item is not yet approved: ${report.agreeing}`,
);
print(
    `   Items with no accreditation application (registration-only): ${report.registrationOnly}`,
);
print(
    `   Items whose site is no longer on the legacy application: ${report.legacySiteMissing}`,
);
print(
    `   Items whose application or ORS is not in the model (not migrated): ${report.notInModel}`,
);
print(
    report.lost.length === 0
        ? "\nNOTHING TO CHECK (A is empty)"
        : "\nCHECK EACH ROW IN A BY HAND BEFORE CORRECTING THE MODEL",
);
