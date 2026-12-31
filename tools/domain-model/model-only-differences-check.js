// RA-905 / RA-931 read-only check of values only the model holds. Paste into mongosh after `use <your database>`.
// It answers what GET /admin/operator-journey/model-comparisons answers, independently, as a cross-check of it.
// Uses find / findOne / countDocuments with projections only. Never aggregate (production blocks it). Writes nothing.
// Prints ids, field names, held/blank, same/differs, version numbers and change reasons. Never prints a value, so
// its output can be pasted into the ticket.
//
// Names checked against epr-register-enrol-backend at c511bae6 (PR #373 merged):
//   collections   DomainModel/Persistence/DomainModelCollections.cs
//   field mapping DomainModel/ReadModel/ApplicationProjection.cs (legacy field -> model field)
//   groups        DomainModel/Reconciliation/ModelOnlyClassifier.cs (SameRegistration, s_registrationFields)
//   links         DomainModel/ReadModel/ApplicationReadModel.cs (applicationVersions -> registration, organisation)
// Organisations are NOT versioned (overwritten in place, RA-754 AC10), so organisation-level fields have no history:
// the script shows the organisation's source and updatedAt instead.

// 1. The ids: a Legacy application _id for each application to check, for example from the reconciler's
//    "DomainModelReconciliation model-only applications ..." log lines, or from the Admin UI.
const ids = [
    // "6650f1c2a4b3d2e1f0a9b8c7",
].map((s) => ObjectId(s));
if (ids.length === 0) {
    print(
        "Add the application ids to check to `ids` at the top of this script.",
    );
}

// Legacy field -> where the model holds it (ApplicationProjection.ToLegacy). `level` follows the classifier:
// registration-level fields are compared within the registration group, the rest across the whole organisation.
const fieldMap = {
    previousRegistrationNumbers: {
        level: "registration",
        model: "previousRegistrationNumbers",
    },
    permitNumbers: { level: "registration", model: "permitNumbers" },
    wasteProcessingType: {
        level: "registration",
        model: "wasteProcessingType",
        ignoreCase: true,
    },
    nation: { level: "registration", model: "nation" },
    glassRecyclingProcess: {
        level: "registration",
        model: "glassRecyclingProcess",
    },
    companiesHouseNumber: {
        level: "organisation",
        model: "companiesHouseNumber",
    },
    companyRegisteredAddress: {
        level: "organisation",
        model: "formattedRegisteredAddress",
    },
    companyRegisterAddressPostcode: {
        level: "organisation",
        model: "registeredAddress.postcode",
    },
    orgId: { level: "organisation", model: "organisationNumber" },
    submitterContactDetails: {
        level: "organisation",
        model: "submitterContactDetails",
    },
};
const fields = Object.keys(fieldMap);
const fieldsAt = (level) => fields.filter((f) => fieldMap[f].level === level);

const blank = (v) =>
    v === undefined ||
    v === null ||
    v === "" ||
    (Array.isArray(v) && v.length === 0);

const at = (doc, path) => path.split(".").reduce((v, k) => v?.[k], doc);

// Compares without printing. Objects (submitterContactDetails) compare by their JSON; the model and legacy shapes may
// differ for that field, so a "differs" on it needs a manual look in a terminal, never a paste into the ticket.
const norm = (v, ignoreCase) => {
    if (blank(v)) {
        return null;
    }
    const s = typeof v === "object" ? JSON.stringify(v) : String(v);
    return ignoreCase ? s.toLowerCase() : s;
};
const same = (a, b, ignoreCase) => {
    const x = norm(a, ignoreCase);
    const y = norm(b, ignoreCase);
    if (x === null || y === null) {
        return "n/a";
    }
    return x === y ? "same" : "differs";
};

const legacyProjection = {
    organisationId: 1,
    registrationId: 1,
    registrationReference: 1,
    applicationStatus: 1,
    updatedAt: 1,
    isExporter: 1,
};
fields.forEach((f) => {
    legacyProjection[f] = 1;
});

const registrationProjection = {
    version: 1,
    validFrom: 1,
    isCurrent: 1,
    "lastChange.reason": 1,
    "source.system": 1,
};
fieldsAt("registration").forEach((f) => {
    registrationProjection[fieldMap[f].model] = 1;
});

const organisationProjection = {
    updatedAt: 1,
    "source.system": 1,
    "source.importedAt": 1,
};
fieldsAt("organisation").forEach((f) => {
    organisationProjection[fieldMap[f].model] = 1;
});

// Same ranking the migrator uses to pick a group's "newest": approved first, then updatedAt, then _id.
const approved = (a) => (a.applicationStatus === "Approved" ? 1 : 0);
const compareDescending = (x, y) => {
    if (y > x) {
        return 1;
    }
    return y < x ? -1 : 0;
};
const rank = (a, b) =>
    approved(b) - approved(a) ||
    compareDescending(a.updatedAt, b.updatedAt) ||
    compareDescending(a._id, b._id);

const reasonOf = (version) => version.lastChange?.reason || "(no lastChange)";

// What a version did to the field, as the endpoint's RegistrationHistory.ChangeTo says it: nothing when both are
// blank or equal, "set" when only the previous one is blank, "cleared" when only this one is.
function changeTo(previous, value, ignoreCase) {
    if (blank(previous) && blank(value)) {
        return null;
    }
    if (blank(previous)) {
        return "set";
    }
    if (blank(value)) {
        return "cleared";
    }
    return same(previous, value, ignoreCase) === "same" ? null : "changed";
}

// Q3 for a registration-level field: the version that first set it, then each later change.
function printRegistrationHistory(registrationVersions, map) {
    const first = registrationVersions.find((v) => !blank(at(v, map.model)));
    if (!first) {
        print(
            "    Q3 no registration version holds it (unexpected: the current one does)",
        );
        return;
    }
    print(
        `    Q3 first set in registration v${first.version} at ${first.validFrom} by ${reasonOf(first)}`,
    );
    let previous = at(first, map.model);
    for (const v of registrationVersions.filter(
        (version) => version.version > first.version,
    )) {
        const value = at(v, map.model);
        const change = changeTo(previous, value, map.ignoreCase);
        if (change) {
            print(`       v${v.version} ${change} by ${reasonOf(v)}`);
        }
        previous = value;
    }
}

// Q1 to Q3 for one model-only field.
function printField(f, app, siblings, registrationVersions, modelValue) {
    const map = fieldMap[f];
    const pool =
        map.level === "registration"
            ? siblings.registration
            : siblings.organisation;
    const matches = pool.map((s) => ({
        id: s._id.toString(),
        cmp: same(s[f], modelValue, map.ignoreCase),
    }));
    const sameCount = matches.filter((m) => m.cmp === "same").length;
    const differsCount = matches.filter((m) => m.cmp === "differs").length;
    const blankCount = pool.length - sameCount - differsCount;

    print(`\n  ${f}  (${map.level}-level, model field ${map.model})`);
    print("    Q1 legacy: blank   model: held");
    print(
        `    Q2 ${pool.length} siblings in the ${map.level} group: ${sameCount} hold the same value, ${differsCount} hold a different value, ${blankCount} blank`,
    );
    matches
        .filter((m) => m.cmp !== "n/a")
        .forEach((m) => print(`       ${m.id} ${m.cmp}`));
    if (f === "wasteProcessingType") {
        print(`    DerivedFromFlag input: isExporter=${app.isExporter}`);
    }

    if (map.level === "registration") {
        printRegistrationHistory(registrationVersions, map);
    } else {
        print(
            "    Q3 organisation is not versioned: no history. Source above is the only provenance.",
        );
    }
}

const describeRegistration = (registration) =>
    registration
        ? `v${registration.version} source=${registration.source?.system}`
        : "none";
const describeOrganisation = (organisation) =>
    organisation
        ? `source=${organisation.source?.system} importedAt=${organisation.source?.importedAt} updatedAt=${organisation.updatedAt} (not versioned)`
        : "none";

const summary = [];

for (const id of ids) {
    print(`\n==================== ${id} ====================`);
    const app = db.accreditationApplications.findOne(
        { _id: id },
        legacyProjection,
    );
    if (!app) {
        print("NOT FOUND in accreditationApplications");
        continue;
    }

    // Model links: the application's current version names its Registration and Organisation.
    const appVersion = db.applicationVersions.findOne(
        { entityId: id, isCurrent: true },
        { registrationId: 1, reExOrganisationId: 1 },
    );
    const registrationVersions = appVersion?.registrationId
        ? db.registrationVersions
              .find(
                  { entityId: appVersion.registrationId },
                  registrationProjection,
              )
              .sort({ version: 1 })
              .toArray()
        : [];
    const registration = registrationVersions.find((r) => r.isCurrent) || null;
    const organisation = appVersion
        ? db.organisations.findOne(
              { reExOrganisationId: appVersion.reExOrganisationId },
              organisationProjection,
          )
        : null;

    // Groups as the classifier builds them: every other application of the organisation, and within that the same
    // registrationId. An application with no registrationId is a registration group of one.
    const noRegistrationId =
        app.registrationId === undefined || app.registrationId === null;
    const orgSiblings = db.accreditationApplications
        .find(
            { organisationId: app.organisationId, _id: { $ne: id } },
            legacyProjection,
        )
        .toArray();
    const regSiblings = noRegistrationId
        ? []
        : orgSiblings.filter(
              (s) => String(s.registrationId) === String(app.registrationId),
          );
    const regGroup = [app, ...regSiblings].sort(rank);
    const position = regGroup.findIndex((g) => g._id.equals(id)) + 1;

    const newest = position === 1 ? "  (NEWEST)" : "";
    const alone = noRegistrationId ? "  (no registrationId: group of one)" : "";
    print(
        `status=${app.applicationStatus}  registration group rank ${position} of ${regGroup.length}${newest}${alone}`,
    );
    print(
        `model links: applicationVersion ${appVersion ? "found" : "MISSING"}  registration ${describeRegistration(registration)}  organisation ${describeOrganisation(organisation)}`,
    );

    const siblings = { registration: regSiblings, organisation: orgSiblings };
    const modelOnly = [];
    for (const f of fields) {
        const entity =
            fieldMap[f].level === "registration" ? registration : organisation;
        const modelValue = entity ? at(entity, fieldMap[f].model) : undefined;
        // Only a value the model holds and this application's legacy document does not.
        if (blank(app[f]) && !blank(modelValue)) {
            modelOnly.push(f);
            printField(f, app, siblings, registrationVersions, modelValue);
        }
    }

    if (modelOnly.length === 0) {
        print("\n  no model-only values among the listed fields");
    }

    // Q4: migration conflicts naming this application.
    const conflicts = db.migrationConflicts
        .find(
            { applicationIds: id },
            { kind: 1, applicationIds: 1, recordedAt: 1 },
        )
        .toArray();
    print(`\n  Q4 migration conflicts naming it: ${conflicts.length}`);
    conflicts.forEach((c) =>
        print(
            `    ${c._id}  ${c.kind}  ${c.applicationIds.length} apps  ${c.recordedAt}`,
        ),
    );

    summary.push({
        id: id.toString(),
        newest: position === 1,
        groupOfOne: regGroup.length === 1,
        modelOnly,
    });
}

print("\n==================== Summary ====================");
print(`applications found: ${summary.length} / ${ids.length}`);
print(
    `the registration group's newest: ${summary.filter((s) => s.newest).length}`,
);
print(
    `registration groups of one: ${summary.filter((s) => s.groupOfOne).length}`,
);
summary.forEach((s) =>
    print(`  ${s.id}  model-only: ${s.modelOnly.join(", ") || "(none)"}`),
);
