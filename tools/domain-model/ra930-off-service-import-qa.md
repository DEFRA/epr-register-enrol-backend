# RA-930 off-service import: QA scenarios checkable in Mongo

`OffServiceAccreditationImportMigration` imports each configured 2027 accreditation approved off service from the data
ReEx holds: an approved application, the domain model's records (through the seed dual writer) and a pre-approved case
in case management, which emails nobody. management-be records the case through
`POST /work-items/re-accreditation/off-service-imports`: see its repo's `docs/work-items.md`.

**No seed script.** The other migrations' `-qa.js` seed our Mongo, because their input is already there. This one's input
is ReEx: the fixture is a test organisation in a **non-production ReEx**, with an approved registration and an approved
2027 accreditation (for an exporter, approved overseas sites too), set up as the ticket's "Steps to test" say. Never run
it where the stub ReEx adapter answers. Use test data only, never in prod.

The verdict comes from `ra930-off-service-import-check.js` (this folder), read-only and safe in any environment: per
accreditation number it prints `PASS` (one approved 2027 application, approved from a date, linked to its case, no
payment), `NONE` (nothing holds it) or `FAIL` with the reasons. In management-be, `docs/diagnostics/ra930-off-service-imports.js`
lists the imported cases and flags any that is not approved, lacks its number or date, was emailed, or shares its number.
Neither had been run against a database when this was written: `mongosh` was not available where it was written.

Settings (env vars or config), all off by default. One entry per accreditation, at index `<n>`:

- `Migrations__Ra930OffServiceImport__Accreditations__<n>__ReExOrganisationId` (ReEx's 24-character id),
  `__OrganisationNumber`, `__RegistrationNumber`, `__AccreditationNumber`, `__Material` (e.g. `Plastic`)
- dry run: `Migrations__Ra930OffServiceImport__Enabled=true`
- apply: also `__Apply=true` and `__SpotCheckConfirmedBy=<who reviewed the dry run>`

Logs are under `RA-930`, one line per entry and a summary line (`entries=... imported=... case-created=... already-imported=...
mismatched=... conflict=... write-failed=... case-failed=...`).

| # | Scenario | Setup | Expect (backend log) | Expect (check scripts / Mongo) |
|---|---|---|---|---|
| 1 | Disabled | the entry, no `Enabled` | no RA-930 log lines | backend check: `NONE` |
| 2 | Dry run | `Enabled` only | `DRY RUN ... would import`, then `would-import=1` | `NONE`; no case in management-be |
| 3 | Apply without a name | `Enabled` and `Apply`, no `SpotCheckConfirmedBy` | an error saying it is a dry run | `NONE` |
| 4 | Apply | all three settings | `APPLY ... importing`, then `... imported`, `imported=1` | backend check: `PASS`; the application's `_id` is the same on every environment for that number; management-be diagnostic: one import, no problems; no email in Notify |
| 5 | Re-run | scenario 4, restart | `already imported`, `already-imported=1` | unchanged: still `PASS`, one case |
| 6 | Case Management down | stop management-be, apply | `the case could not be created, re-run to create it`, `case-failed=1` | backend check: `FAIL: no case linked` |
| 7 | Case created on re-run | scenario 6, start management-be, restart the backend | `case created`, `case-created=1` | `PASS`, one case |
| 8 | Wrong number in config | change `AccreditationNumber` to one ReEx doesn't hold for the registration | `ReEx disagrees: accreditation number ...`, `mismatched=1` | `NONE` for both numbers |
| 9 | Wrong material in config | change `Material` | `ReEx disagrees: material ...`, `mismatched=1` | `NONE` |
| 10 | Not approved in ReEx | the accreditation, or its registration, not approved in ReEx | `ReEx disagrees: accreditation status ...` or `registration status ...` | `NONE` |
| 10a | No regulator in ReEx | the registration's `submittedToRegulator` missing or not one we recognise | `ReEx disagrees: no regulator nation ...` (never imported as England) | `NONE` |
| 11 | Operator already started 2027 | the operator starts a 2027 application for the registration first, then apply | `already held here ... live-2027-application=<id>`, `conflict=1` | the operator's application untouched; no import |

Several instances may apply at once: the application's `_id` comes from its accreditation number, so only one insert
succeeds, and the others count it as already imported.
