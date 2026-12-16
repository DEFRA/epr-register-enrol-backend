// RA-883: read-only check of where organisation 500038 (Exim Routes UK Ltd) holds its registered address, for the
// reviewer of the dry run and to confirm an apply. Safe in prod: find and countDocuments with projections only, no
// aggregate, no writes.
//   mongosh "<connection string>/<database>" --file org-address-correction-check.js
//
// Prints, for organisation 500038: every distinct (address, postcode) pair its legacy applications hold with the years
// and counts, the domain-model organisation's formatted and structured registered address, and its separate Address.
// The addresses are a company's registered office, which is public at Companies House. No contact details are read.
//
// Read it against the migration's expectations (OrganisationAddressCorrectionMigration):
//   - every application holds the OLD address, the NEW address, or none; anything else aborts the migration
//   - the domain organisation's formatted address is old or new, its structured address is absent, postcode-only, or the
//     full old or new address, and its separate Address does not hold the old address

const OLD_ADDRESS =
    "71-75 Shelton Street, Covent Garden, LONDON, London, WC2H 9JQ";
const NEW_ADDRESS = "40 Ada Lewis House, 1 Dalmeny Avenue, London, N7 0LD";
const ORG_NUMBER = 500038;

const collapse = (value) =>
    typeof value === "string"
        ? value
              .split(/\s+/)
              .filter((part) => part.length > 0)
              .join(" ")
        : value;
const classify = (address) =>
    address === undefined || address === null || String(address).trim() === ""
        ? "none"
        : collapse(address) === OLD_ADDRESS
          ? "OLD"
          : collapse(address) === NEW_ADDRESS
            ? "NEW"
            : "OTHER (the migration would abort)";

const legacy = db.getCollection("accreditationApplications");
const organisations = db.getCollection("organisations");

const projection = {
    _id: 0,
    year: 1,
    orgId: 1,
    organisationId: 1,
    applicationStatus: 1,
    companyRegisteredAddress: 1,
    companyRegisterAddressPostcode: 1,
};
const byOrgId = legacy.find({ orgId: ORG_NUMBER }, projection).toArray();
const reExIds = [...new Set(byOrgId.map((a) => a.organisationId))];
print(
    "organisation " +
        ORG_NUMBER +
        ": " +
        byOrgId.length +
        " application(s) by OrgId, ReEx organisation id(s) " +
        JSON.stringify(reExIds),
);
if (reExIds.length !== 1) {
    print(
        "  expected exactly one ReEx organisation id; the migration would abort",
    );
}

const drafts = reExIds.length
    ? legacy
          .find({ organisationId: { $in: reExIds }, orgId: null }, projection)
          .toArray()
    : [];
const strangers = reExIds.length
    ? legacy
          .find(
              {
                  organisationId: { $in: reExIds },
                  orgId: { $nin: [null, ORG_NUMBER] },
              },
              projection,
          )
          .toArray()
    : [];
print("  drafts under that ReEx id with no OrgId yet: " + drafts.length);
print(
    "  applications under that ReEx id holding ANOTHER OrgId: " +
        strangers.length +
        (strangers.length ? "  (the migration would abort)" : ""),
);

const groups = new Map();
for (const a of [...byOrgId, ...drafts]) {
    const key =
        classify(a.companyRegisteredAddress) +
        " | postcode " +
        (a.companyRegisterAddressPostcode ?? "(none)");
    const entry = groups.get(key) ?? {
        years: new Set(),
        count: 0,
        sample: a.companyRegisteredAddress,
    };
    entry.years.add(a.year);
    entry.count++;
    groups.set(key, entry);
}
print("\napplications by what they hold:");
for (const [key, entry] of groups) {
    print(
        "  " +
            String(entry.count).padStart(3) +
            " x " +
            key +
            "  years " +
            JSON.stringify([...entry.years].sort()),
    );
    if (key.startsWith("OTHER"))
        print("        holds: " + JSON.stringify(entry.sample));
}

print("\ndomain-model organisation(s):");
const orgs = organisations
    .find(
        {
            $or: [
                { organisationNumber: ORG_NUMBER },
                ...(reExIds.length
                    ? [{ reExOrganisationId: { $in: reExIds } }]
                    : []),
            ],
        },
        {
            _id: 1,
            reExOrganisationId: 1,
            organisationNumber: 1,
            formattedRegisteredAddress: 1,
            registeredAddress: 1,
            address: 1,
        },
    )
    .toArray();
print(
    "  found " +
        orgs.length +
        (orgs.length > 1
            ? "  (the migration would abort: expected at most one)"
            : ""),
);
for (const o of orgs) {
    print(
        "  " +
            o._id +
            " ReEx " +
            o.reExOrganisationId +
            " number " +
            o.organisationNumber,
    );
    print(
        "    formattedRegisteredAddress: " +
            classify(o.formattedRegisteredAddress),
    );
    print(
        "    registeredAddress: " + JSON.stringify(o.registeredAddress ?? null),
    );
    print("    address (separate): " + JSON.stringify(o.address ?? null));
}
