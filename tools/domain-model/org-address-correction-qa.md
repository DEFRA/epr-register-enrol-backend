# RA-883 organisation address correction: QA scenarios checkable in Mongo

Exim Routes UK Ltd (organisation 500038) has a new registered office. `OrganisationAddressCorrectionMigration` corrects it
on the organisation's legacy applications (every year) and on its domain-model organisation. The management-be
migration corrects case management's own copy: see its repo's `docs`/PR for those steps.

Run `org-address-correction-qa.js` (this folder) with `mode="seed"` on a **local or test database that does not hold the
real organisation 500038** (the migration is hard-coded to that number), start the backend with the settings below, then
run `mode="check"`. Reseed between scenarios. Never against prod: the script also refuses unless the shell is connected to a local host (localhost, 127.0.0.1, `mongodb`, `host.docker.internal`), or you name the exact non-prod database with `--eval 'var allowDatabase="<name>"'`. Not yet run against a database at the time of writing:
`mongosh` was not available where it was written.

Settings (env vars or config), all off by default:

- dry run: `Migrations__Ra883OrganisationAddressCorrection__Enabled=true`
- apply: also `__Apply=true` and `__SpotCheckConfirmedBy=<your name>`

| # | Scenario | Setup | Expect (backend log) | Expect (check script / Mongo) |
|---|---|---|---|---|
| 1 | Disabled | seed, start with no settings | no RA-883 log lines at all | check: `ALL PASS (UNCHANGED ...)` |
| 2 | Dry run | seed, `Enabled` only | one `DRY RUN ... "old" -> "new"` line per application (3) and one for the domain organisation; `Mode=DRY RUN` | nothing changed, versions still 0 |
| 3 | Apply without a name | seed, `Enabled` and `Apply`, no `SpotCheckConfirmedBy` | an error saying it is running as a DRY RUN | nothing changed |
| 4 | Apply | seed, all three settings | `APPLIED` lines naming the reviewer, 4 in all | every application and the domain organisation hold the new address and postcode; the 500039 decoys keep the old; statuses and references as seeded |
| 5 | Re-run | scenario 4, restart | `already holds ... skipped` lines, no `APPLIED` | nothing changes |
| 6 | Third address | seed, then set one application's `companyRegisteredAddress` to anything else, start with all settings | `aborted: nothing has been written` and an error quoting that address | nothing changes anywhere, including the other applications |
| 7 | Another organisation under the same ReEx id | seed, then set a draft's `orgId` to 500099 | an abort naming 500099 | nothing changes |
| 8 | Old address in the domain organisation's separate `address` | seed, then set `organisations.address` to `{ line1: "71-75 Shelton Street" }` | an abort mentioning Address | nothing changes |

Read-only, safe in prod: `org-address-correction-check.js` (this folder) prints what organisation 500038 holds now,
grouped as old, new, none or other. Run it before the dry run, to compare with its log, and after the apply, to confirm.

The new address is the one Companies House shows for company 15479784: 40 Ada Lewis House, 1 Dalmeny Avenue, London,
England, N7 0LD. The stored string leaves the country out, as the old one did.
