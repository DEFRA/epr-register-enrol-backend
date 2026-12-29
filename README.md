# epr-register-enrol-backend

Core delivery C# ASP.NET backend template.

- [Install MongoDB](#install-mongodb)
- [Inspect MongoDB](#inspect-mongodb)
- [Configuration](#configuration)
- [Testing](#testing)
- [Running](#running)
- [Accreditation Applications API](#accreditation-applications-api)
- [Dependabot](#dependabot)
- This is a test

### Docker Compose

A Docker Compose template is in [compose.yml](compose.yml).

A local environment with:

- Localstack for AWS services (S3, SQS)
- Redis
- MongoDB
- This service.
- A commented out frontend example.

```bash
docker compose up --build -d
```

A more extensive setup is available in [github.com/DEFRA/cdp-local-environment](https://github.com/DEFRA/cdp-local-environment)

### Docker image without the unit tests

The [Dockerfile](Dockerfile)'s build stage runs the whole unit test suite, which takes over 15 minutes. To build an
image for an e2e or local fe-tests sandbox run, from code whose tests you have already run, pass the opt-in
`SKIP_TESTS` build arg:

```bash
docker build --build-arg SKIP_TESTS=true -t defradigital/epr-register-enrol-backend:local .
```

It defaults to `false`. CI passes `SKIP_TESTS=true` only for e2e image builds, because the backend commit they build
is tested elsewhere: for this repo's own e2e jobs, by the PR's unit test job (`Run Pull Request Checks`) on the same
commit; for other repos' e2e jobs, which build a sibling backend branch or `main`, by that branch's own PR or by
`main`'s checks. The default build, and so publish, still runs the tests.

### MongoDB

#### MongoDB via Docker

See above.

```
docker compose up -d mongodb
```

The compose `mongodb` service runs as a **single-node replica set** (`rs0`), because the versioned domain
model writes with multi-document transactions, which MongoDB only supports on a replica set. A healthcheck
initiates the set on first start. From the host, connect with `directConnection=true`, because the set
advertises its member as `mongodb:27017`, which only resolves inside the compose network:

```
mongosh "mongodb://127.0.0.1:27017/?directConnection=true"
```

Set `Mongo__DatabaseUri` to `mongodb://127.0.0.1:27017/?directConnection=true` when running the service
outside compose. An existing `mongodb-data` volume keeps its data; the healthcheck initiates the set on top of it.

#### MongoDB locally

Alternatively install MongoDB locally:

- Install [MongoDB](https://www.mongodb.com/docs/manual/tutorial/#installation) on your local machine
- Start MongoDB:

```bash
sudo mongod --dbpath ~/mongodb-cdp
```

#### MongoDB in CDP environments

In CDP environments a MongoDB instance is already set up
and the credentials exposed as enviromment variables.

#### Domain model flags

The domain model (`docs/analysis/register-enrol-domain-model-design.md`) ships in phases, each behind a
`DomainModel:*` flag that is off by default, except `LegacyWrites`, which is on by default and is turned off to make
the cut (phase 6). Phases 0 and 1 are released together, and so are phases 2 and 3:
`DualWriteSeed` and `DualWrite` are switched on at the same time in each environment, though either can be turned off
alone in a rollback. See §6 of the design doc for the release plan.

- `DomainModel__ExpandEnabled=true` (phase 1) builds the empty versioned collections and their indexes at
  startup and adds the `domain-model-schema` check to `/health/ready`. If Mongo is unreachable at startup,
  it retries in the background until the check passes, so readiness recovers on its own. `compose.yml`
  turns it on locally. Turning it off again is the rollback.
- `DomainModel__DualWriteSeed=true` (phase 2, needs `ExpandEnabled`) makes Seed also write the Organisation,
  Registration and overseas sites, and stamp their ids on the application. A failure is logged and counted,
  and the seed still succeeds. Turning it off is the rollback.
- `DomainModel__DualWrite=true` (phase 3, needs `ExpandEnabled`; the service refuses to start without it) makes
  every write path write the legacy application and the domain model in one transaction. A failed model write
  fails the request and rolls the legacy write back. Turning it off is the rollback; the model is then stale until
  it is truncated and the migration re-run.
- `DomainModel__MigrateEnabled=true` (phase 4, needs `DualWrite`; the service refuses to start without it) migrates
  every legacy application not yet in the domain model, one organisation and registration group per transaction, in
  the background at each startup. It skips what dual-write has already migrated and picks up where it stopped. A group
  it can't migrate shows as Degraded on `/health/ready` and is tried again at the next startup.
  The same flag runs five backfills at startup for applications migrated before the model held a field: `createdAt`,
  interim sites' status history (`InterimSiteStatusHistoryBackfill` in the logs), the interim site withdrawal cause
  (`WithdrawalCauseBackfill`, RA-869), organisation numbers (`OrganisationNumberBackfill`: it fills an Organisation's
  missing number from its legacy applications' `orgId`, and logs a conflict for one whose applications disagree or
  whose number another organisation holds), and the interim site renumberings Case Management has to be told about
  (`InterimSiteRenumberingBackfill`, RA-872: one per `InterimSiteRenumbered` conflict recorded before the migration
  recorded them). Where the flag is off, check with check C in `tools/domain-model/read-switch-readiness-checks.js`
  before phase 6.
- `DomainModel__InterimSiteRenumbering__SendEnabled=true` (RA-872, off by default; needs `DualWrite`, and refuses to
  start after the cut) sends the interim site renumberings the migration records to Case Management every minute
  (`PUT /work-items/interim-site-numbers`), and adds the `interim-site-renumbering` readiness check (Degraded while any
  is pending or needs attention). Deploy a management-be with that endpoint first. Off, the renumberings are still
  recorded, and turning it on sends them all. `DomainModel__InterimSiteRenumbering__ResendDoneBefore=<UTC time>` sends
  every renumbering done before that time once more, the last step before phase 5: see
  `tools/domain-model/read-switch-readiness.md`.
- `DomainModel__ReconcileEnabled=true` (phase 4, test environments only, needs `DualWrite`, and `MigrateEnabled` to have
  anything to report) compares every migrated
  application with its legacy document through the read model, at startup and every 6 hours, and logs lines starting
  `DomainModelReconciliation`: counts, field names and application ids, never values. It never runs when the CDP
  environment is `prod`, whatever the flag says.
- `DomainModel__ReadFromModel=true` (phase 5, needs `DualWrite`, `DualWriteSeed` and `ExpandEnabled` outside Development;
  the service refuses to start without them) serves every application read from the domain model instead of the legacy
  document. Turning it off is the rollback.
- `DomainModel__LegacyWrites=false` (phase 6, **the cut**; on by default) stops writing the legacy
  `accreditationApplications` collection: every application write changes the domain model only, and legacy is frozen
  as it stood at the cut. It needs `ReadFromModel`, `DualWrite`, `DualWriteSeed` and `ExpandEnabled` in every
  environment, Development included, and `FeatureFlags__InYearChangesEnabled`, `MigrateEnabled` and `ReconcileEnabled`
  off; the service refuses to start otherwise. **There is no rollback**: writes made after the cut exist only in the
  model, and nothing writes them back to legacy. Turn it off only after the soak and sign-off in
  `tools/domain-model/cut-readiness.md`, and run that runbook's checks first.
- `DomainModel__DiagnosticsEnabled=true` (test environments only) runs the diagnostics below.
- `DomainModel__PreMigrationChecksEnabled=true` (RA-929, off by default; needs nothing else) runs the legacy-data survey
  and the read-only pre-migration checks once at startup, on each running instance, and logs the results (see
  "Pre-migration data checks" below). Set it for one release, **before** `MigrateEnabled` is turned on, and read the
  `DomainModelPreMigration` lines. It only reads: it writes nothing and runs no transaction. Turning it off again is
  the rollback, and nothing needs undoing.

#### Domain model diagnostics (test environments only)

Set `DomainModel__DiagnosticsEnabled=true` to make the service run, once at startup, a **transaction smoke test**
(does this Mongo support multi-document transactions?) and a **read-only survey** of `accreditationApplications`
for the legacy shapes the domain model migration must handle. Each logs one line, `DomainModelDiagnostics
transactions ...` and `DomainModelDiagnostics survey ...`, with counts only and no personal data. It is off by
default and is not meant for production, because the transaction smoke test writes throwaway data. For production,
turn on `DomainModel__PreMigrationChecksEnabled` instead (below): it runs the same read-only survey, never the smoke
test, and adds the checks. The survey is also packaged as `tools/domain-model/legacy-data-survey.js`, which someone
with production access runs with
`mongosh "<connection string>" --quiet --file tools/domain-model/legacy-data-survey.js`; it prints counts only. See
`docs/analysis/register-enrol-domain-model-design.md` (B0, B1).

#### Pre-migration data checks (RA-929)

Nobody can read the production database, so the migration cannot be checked there by hand. Set
`DomainModel__PreMigrationChecksEnabled=true` for one release, **before** `DomainModel__MigrateEnabled` is turned on,
and the service runs the legacy-data survey and a set of read-only checks once at startup and logs the results.
It never writes (it does not run the transaction smoke test), logs counts and application ids only, and never stops
the host.

Search the logs for `DomainModelPreMigration`. Each check logs `count` (how many documents or groups have the problem)
and **every** application id involved, with no cap, so the whole problem is known from one run. The ids are split over
several lines of 350 (about 10 KB, as the logging section below asks) so none is cut off by the log pipeline, and most
checks fit on one: `part=1/3` to `part=3/3`, with `idCount` the total. For example
`DomainModelPreMigration check=A name="registration number used by 2+ registrations" count=1 idCount=2 part=1/1 ids=...`.
A check with findings is logged as a warning, a clean one as information, and one that could not run as an error with
the exception type. The first line is the summary, `DomainModelPreMigration complete checks=N withFindings=N failed=N`,
so the outcome is in the log even if the detail is not; then the survey, then each check. A survey that fails is logged
(`survey failed error=...`) and the checks still run. These lines are at `Information`, which has its own entry in
`appsettings.json` because the default level is `Warning`: a clean run is told by its `complete` line. Each running
instance logs its own copy. Turn the flag off again after the run.

What to do about a result (a draft, to be confirmed with the team). A check with count 0 needs nothing.

| Check | Finds | Why it matters | What to do if it is not zero |
| --- | --- | --- | --- |
| A | A registration number used by two or more registrations | The migration's unique index rejects it: the group fails | Fix the data before migrating: correct one registration's number |
| B | An organisation number used by two or more organisations | The unique index rejects it | Fix the data before migrating: correct the duplicate number |
| C | A registration held under two or more organisations | One registration belongs to one organisation | Fix the data before migrating: decide which organisation owns it |
| D | Two Approved applications for one registration and year | The unique accreditation index rejects it | Fix the data before migrating: withdraw or correct one of them |
| E | A duplicate application reference | The unique index rejects it | Fix the data before migrating: correct the duplicate reference |
| F | A registration with more than 100 applications | Too many to migrate in one transaction: the group fails. With `DualWrite` on, the migration of the group also runs inside every dual-write transaction, so user writes to that registration's applications fail too | Fix the data before turning on `DualWrite` or the migration: the limit (`MaxGroupSize`) is a code constant, so raising it needs a release |
| G | No organisation id or registration id | An application with no registration id migrates as its own group: an Organisation and the Application only, with no Registration, sites or accreditations | Fix the data if the application should belong to a registration; otherwise nothing before migrating |
| H | An `_id` that is not an ObjectId | Skipped by the migration (the ids are not reported) | Accept that it is skipped, or move it to an ObjectId id; find the documents with a query, since the ids are not logged |
| I | A registration with two or more materials | The migration does not fail: the Registration silently takes the newest application's material, and no conflict is recorded | Fix or split the data first if the other material matters |
| J | A value that differs, or is partly blank, between the applications of one organisation or registration | The model stores it once, so it serves a value an application did not have (RA-905) | Nothing blocks the migration. Expect the RA-905 differences, and decide before phase 5 whether serving the shared value is acceptable |
| K | A site with no ORS ID (null or empty) | A null ORS ID is recorded as a conflict; the migrator groups every site with an empty one in a registration as a single ORS | Nothing before migrating: the migration records a conflict to review afterwards |
| L | An Approved application with no accreditation reference | Recorded as a conflict | Nothing before migrating: the migration records a conflict to review afterwards |
| M1, M2 | An interim site number that is not three digits, or one number on two ORSs of a registration | The migration renumbers it (RA-872) | Nothing blocks the migration, which renumbers it and records the renumbering. With `DomainModel__InterimSiteRenumbering__SendEnabled` on, the backend sends it to Case Management (RA-872); check with `tools/domain-model/interim-site-renumbering-check.js` |
| N | An ORS with a withdrawn interim site list | Needs the withdrawal cause backfill (RA-869) | Nothing before migrating if the build includes the RA-869 fix; otherwise release it first |

### Inspect MongoDB

To inspect the Database and Collections locally:

```bash
mongosh
```

You can use the CDP Terminal to access the environments' MongoDB.

### Configuration

Config is loaded via ASP.NET Core's standard configuration providers
(`appsettings.json` → `appsettings.{Environment}.json` → environment
variables). Nested `Section:Key` config binds from the env var form
`SECTION__KEY` (double underscore); the CDP-secrets-tab items instead use a
flat `UPPER_SNAKE_CASE` name — see the comments in
[`EprRegisterEnrolBackend/Program.cs`](EprRegisterEnrolBackend/Program.cs)
for why.

| Variable | Secret? | Local default | Description |
| --- | --- | --- | --- |
| `Mongo__DatabaseUri` | No | `mongodb://127.0.0.1:27017/?directConnection=true` | MongoDB connection string (AWS IAM auth in deployed environments) |
| `Mongo__DatabaseName` | No | `epr` | MongoDB database name |
| `App__BaseUrl` | No | `http://localhost:5000` | This service's own public base URL, used for CDP callback/status URLs |
| `CdpUploader__Url` | No | `http://localhost:7337` | Base URL of the CDP Uploader service |
| `CdpUploader__SamplingPlanBucket` | No | `sampling-plans` | S3 bucket for sampling-plan uploads |
| `CdpUploader__BesEvidenceBucket` | No | `bes-evidence` | S3 bucket for BES-evidence uploads |
| `CdpUploader__GenericFilesBucket` | No | `file-uploads` | S3 bucket for other file uploads |
| `ReExApi__BaseUrl` | No | _(blank)_ | Base URL of the external ReEx accreditation/organisations API |
| `REEX_API_BASIC_AUTH_USERNAME` | **Yes** | _(blank — stub adapter used instead)_ | Basic Auth username for the ReEx API above |
| `REEX_API_BASIC_AUTH_PASSWORD` | **Yes** | _(blank)_ | Basic Auth password for the ReEx API above |
| `ReExApi__UseStub` | No | `false` | When `true` outside Development, every ReEx lookup is answered by the stub adapter (e.g. perf-test) |
| `TestOrganisations__Enabled` | No | `false` | Turns on E2E test organisations and the mgmt-tests caller (see below). The service refuses to start with it `true` when `ENVIRONMENT` is `prod` |
| `Migrations__AccreditationNumberCorrection__Mode` | No | `Off` | RA-785: corrects one accreditation number at startup, from config, so a correction needs no release: a number issued wrongly from bad source data, or one the regulator asks to change. An approved number is otherwise fixed. `Off` does nothing. `DryRun` finds the application holding `OldNumber` and logs it (id, reference, organisation number, registration, status) with what would change, and writes nothing. `Apply` writes it. One application must hold `OldNumber` and none `NewNumber`; if `NewNumber` is held instead by an application that has replaced `OldNumber`, it is already done and nothing is written; anything else aborts with nothing written. The write goes through the dual-write unit of work: the legacy number is replaced, the old one goes onto `PreviousAccreditationNumbers` (a record of it, which the issuer avoids when drawing a new sequence), and the domain model Accreditation takes the new number too. A re-run after `Apply` finds it already done and writes nothing; set `Mode=Off` once it's confirmed, because if the data later moves on (say the new number is issued again) a re-run aborts with an Error at every start. With DualWrite on, the dry run also checks the domain model's Accreditation; with DualWrite off and a model Accreditation present, it aborts. Once the config is valid, every log line starts with the ticket. It logs at `Information` (an override in `appsettings.json`) |
| `Migrations__AccreditationNumberCorrection__Ticket` | When `Mode` is `DryRun` or `Apply` | _(blank)_ | RA-785: the ticket that asked for the correction: a Jira key such as `RA-785`, or an incident such as `INC1234567`. Anything else stops the run |
| `Migrations__AccreditationNumberCorrection__OldNumber` | When `Mode` is `DryRun` or `Apply` | _(blank)_ | RA-785: the wrong number the application holds now, such as `A27ER9999990001PL` |
| `Migrations__AccreditationNumberCorrection__NewNumber` | When `Mode` is `DryRun` or `Apply` | _(blank)_ | RA-785: the number it should hold. Must be a different accreditation number with the same year, agency, process and material as `OldNumber`. If another application of the organisation has replaced it, the run aborts rather than give it out again |
| `Migrations__AccreditationNumberCorrection__SpotCheckConfirmedBy` | No | _(blank)_ | RA-785: whoever reviewed this environment's dry run. Required for `Apply` (without it the run stays a dry run, with an error log). Not logged (it is a person's name); the authorisation is recorded in cdp-app-config's history |
| `Migrations__Ra764OrganisationNameCorrection__Enabled` | No | `false` | RA-764 one-off: renames organisation 500069 from `Encirc Ltd` to `VIDRALA UK & IRELAND LIMITED` on its 2027 applications under both its glass remelt registrations, `R26NR5000690003GR` (NIEA) and `R26ER5002260055GR` (EA), and on its domain model organisation, if there is one, at startup. Any other registration, an accreditation not for its record's registration (`A27NR500069####GR` or `A27ER500226####GR`), another name or a second ReEx organisation id aborts the run before anything is written. Applications are also looked up by those two registrations, so one under them holding another OrgId or ReEx organisation id aborts rather than being missed. The completion line counts the applications per registration, so the spot check can confirm both are covered. On its own it is a dry run that logs each `"old" -> "new"` rename and writes nothing. It logs at `Information` (an override in `appsettings.json`, as the default is `Warning`); search Grafana with `log.logger:"EprRegisterEnrolBackend.AccreditationApplication.Startup.OrganisationNameCorrectionMigration"` |
| `Migrations__Ra764OrganisationNameCorrection__Apply` | No | `false` | RA-764: with `Enabled`, writes the renames. Has no effect (the run stays a dry run, with an error log) until `SpotCheckConfirmedBy` is also set. The legacy applications and the domain organisation are written separately: after a partial run, leave the flag on and re-run until the log shows the domain model organisation renamed - do not turn it off part-way |
| `Migrations__Ra764OrganisationNameCorrection__SpotCheckConfirmedBy` | No | _(blank)_ | RA-764: name of whoever reviewed the dry-run output against the live records. Required for `Apply`; logged with each applied change |
| `Migrations__Ra816RegistrationStatusBackfill__Enabled` | No | `false` | RA-816 one-off: re-reads from ReEx the status of every current registration stored as `Created` (seeded before RA-806). Enabled alone is a dry run: it logs one line per registration and a summary, and writes nothing. Candidates are read once at startup, so run `Apply` again after the phase 4 migration completes, and keep the backfill until then: the migrator creates registrations as `Created`. |
| `Migrations__Ra816RegistrationStatusBackfill__Apply` | No | `false` | RA-816: with `Enabled`, writes a new registration version (`ReExRefresh`) where ReEx disagrees, guarded on the version read. Has no effect (the run stays a dry run, with an error log) until `SpotCheckConfirmedBy` is set. With several instances, expect version-conflict errors and counts split across summaries. Never set it where the stub ReEx is used: it would write a made-up status. |
| `Migrations__Ra816RegistrationStatusBackfill__SpotCheckConfirmedBy` | No | _(blank)_ | RA-816: name of whoever spot-checked this environment's dry run. Required for `Apply`. Not logged (it is a person's name); the authorisation is recorded in cdp-app-config's history. |
| `Migrations__Ra930OffServiceImport__Enabled` | No | `false` | RA-930 one-off: imports the 2027 accreditations approved off service from the data ReEx holds. For each entry it reads ReEx and checks ReEx holds exactly that organisation number, registration number, accreditation number and material, approved (on an approved registration) and valid from 2027. The QA runbook is `tools/domain-model/ra930-off-service-import-qa.md`. Enabled alone is a dry run: it logs what it would import and a summary, and writes nothing. |
| `Migrations__Ra930OffServiceImport__Apply` | No | `false` | RA-930: with `Enabled`, creates each accreditation as an approved 2027 application (ReEx's number, approved from ReEx's validFrom, no charge), the domain model's records through the seed dual writer, and a pre-approved case in Case Management that emails nobody, linked back. Safe to re-run: an imported accreditation is not created again, and a case that failed last time is created. An entry whose number another application holds, or whose registration already has a live 2027 application, is refused. Has no effect (dry run, with an error log) until `SpotCheckConfirmedBy` is set. Several instances may apply at once: the application's `_id` comes from its accreditation number, so only one insert succeeds. Check afterwards with `tools/domain-model/ra930-off-service-import-check.js`. |
| `Migrations__Ra930OffServiceImport__SpotCheckConfirmedBy` | No | _(blank)_ | RA-930: name of whoever spot-checked this environment's dry run. Required for `Apply`. Not logged. |
| `Migrations__Ra930OffServiceImport__Accreditations__<n>__{ReExOrganisationId,OrganisationNumber,RegistrationNumber,AccreditationNumber,Material}` | No | _(none)_ | RA-930: the accreditations to import, one index per accreditation. `ReExOrganisationId` is ReEx's 24-character id for the organisation (our ReEx credentials can't search ReEx by number); `Material` is a material name such as `Plastic`. Public register data and an internal id, not personal data. An incomplete entry is logged and skipped. |
| `Diagnostics__Ra292IsNewSiteAudit` | No | `false` | RA-794: read-only audit of overseas sites whose `isNewSite` may be a wrongly-defaulted `true`. Logs per-bucket counts and application ids at `Information` (an override in `appsettings.json`) and writes nothing. Needs `Diagnostics__Ra292DeployedAt`. See [docs/diagnostics/ra-794-isnewsite-correction.md](docs/diagnostics/ra-794-isnewsite-correction.md) |
| `Diagnostics__Ra292DeployedAt` | When either RA-794 flag is on | _(none)_ | RA-794: when RA-292 was deployed to this environment (ISO 8601, UTC). Only applications created before it are scanned. Missing or unparseable: the audit and correction refuse to run and log an error |
| `Diagnostics__Ra292CorrectIsNewSite` | No | `false` | RA-794: the correction. Sets `isNewSite` to `false` only on sites ReEx proves are carried over. Refuses (error log) without `Diagnostics__Ra292SpotCheckConfirmedBy`; a dry run unless `Diagnostics__Ra292CorrectIsNewSiteApply` is `true`. Run it to completion before management-be's correction |
| `Diagnostics__Ra292SpotCheckConfirmedBy` | With `Diagnostics__Ra292CorrectIsNewSite` | _(none)_ | RA-794: name of whoever spot-checked the audit output against the operator database; logged with each applied correction |
| `Diagnostics__Ra292CorrectIsNewSiteApply` | No | `false` | RA-794: with the correction on, writes the corrections. Otherwise it is a dry run that logs what it would change |
| `CaseWorking__Url` | No | `http://localhost:8085` | Base URL of `epr-register-enrol-management-be` |
| `CaseWorking__UseStub` | No | `false` (Development) | When `true`, submissions to management-be are stubbed instead of sent |
| `FeatureFlags__InYearChangesEnabled` | No | `false` | Maps the in-year changes routes (registration status and change requests); off, they 404. Flip together with the frontend's `IN_YEAR_CHANGES_ENABLED`. Outside Development the service refuses to start with it `true` unless `DomainModel__DualWrite` is `true` too: the routes read the domain model, which on CDP only dual-write fills. A registration only shows once dual-write has written it or `DomainModel__MigrateEnabled` has migrated it. Submitting a change request sends it to management-be at `CaseWorking__Url`, which creates one work item per site (RA-739), so deploy a management-be that registers the in-year change work-item types **before** switching this on: an older one rejects unknown types. If management-be isn't running, submitting reopens the request and returns 503; locally, set `CaseWorking__UseStub` `true` to submit without it. That stubs every call to management-be, application submissions included, and outside Development it fails the readiness check |
| `FeatureFlags__CurrentYearOverride` | No | `0` | For testing only: never set in prod (the service refuses to start). A year, e.g. `2027`, to treat as the current accreditation year: for the registration-only in-year changes view's year, a new in-year change request's year and the accreditation a granted new or updated registered ORS is added to in legacy. Set it wherever the frontend's `CURRENT_YEAR_OVERRIDE` is set, to the same year, so a test environment with only next year's data can test in-year changes and re-accreditation. Dates still follow the real clock. Ignored once the real year reaches it |
| `CASE_MANAGEMENT_API_SHARED_SECRET` | **Yes** | _(blank)_ | HMAC secret this service signs its outbound calls to management-be with — must match management-be's `AUTH_SHARED_SECRET__BACKEND` exactly |
| `CaseManagementAuth__ExpectedClientId` | No | `epr-register-enrol-management-be` | Expected `x-cdp-client-id` on inbound calls from management-be |
| `AUTH_SHARED_SECRET__MANAGEMENT_BE` | **Yes** | _(blank)_ | Verifies inbound calls from management-be — must match management-be's `OPERATOR_BACKEND_SHARED_SECRET` exactly |
| `AUTH_SHARED_SECRET__FRONTEND` | **Yes** | _(blank)_ | Verifies inbound calls from `epr-register-enrol-frontend` — must match frontend's `AUTH_SHARED_SECRET__BACKEND` exactly |
| `AUTH_SHARED_SECRET__MGMT_TESTS` | **Yes** | _(blank)_ | Optional in every environment: set only on non-prod environments running the E2E suite. A second accepted `Authorization: Bearer` on the frontend-authenticated routes, for the `epr-register-enrol-mgmt-tests` E2E suite — must match mgmt-tests' `OPERATOR_BACKEND_SHARED_SECRET`. Ignored (with a startup warning) unless `TestOrganisations__Enabled` is `true`; never set in prod |

The secret-shaped values above (`*_SHARED_SECRET*` and the two
`REEX_API_BASIC_AUTH_*` vars), except `AUTH_SHARED_SECRET__MGMT_TESTS`, which
is only ever set on non-prod environments running the E2E suite, are optional
in Development — the affected
handlers fall back to a stub adapter or header-trust mode when blank — but
required in every other environment. `GET /health/ready` reports any that
are missing by name via `RequiredConfigHealthCheck`.

`compose.yml` sets `REEX_API_BASIC_AUTH_USERNAME`/`REEX_API_BASIC_AUTH_PASSWORD`
to empty strings by default, so `docker compose up` runs against the stub
ReEx adapter; override them (and `ReExApi__BaseUrl`) in `compose.yml` or via
an env file for a real integration test. Example local/testing values:

```bash
CASE_MANAGEMENT_API_SHARED_SECRET=local-dev-case-management-secret-not-real
AUTH_SHARED_SECRET__MANAGEMENT_BE=local-dev-management-be-secret-not-real
AUTH_SHARED_SECRET__FRONTEND=local-dev-frontend-secret-not-real
REEX_API_BASIC_AUTH_USERNAME=local-dev-user
REEX_API_BASIC_AUTH_PASSWORD=local-dev-fake-password
```

#### E2E test organisations

With `TestOrganisations__Enabled=true`, an `organisationId` starting with the
lowercase prefix `e2e-` is a test organisation. Outside Development (where the
stub already answers everything), `TestOrganisationReExApiAdapter` sends every
ReEx lookup for such an organisation to `StubReExApiAdapter`, while every other
organisation still goes to the real ReEx API. For an `e2e-` organisation the stub
returns the name `E2E Organisation <organisationId>`, nation England, a stable
six-digit org number (900000–999999) and GOV.UK Notify's
`simulate-delivered@notifications.service.gov.uk` for every contact email.
`ENVIRONMENT` is the CDP platform environment name, and it is read straight
from the process environment.

### Logging

Every log line goes through Serilog (`Serilog` in `appsettings.json`) and out to stdout as an Elastic Common Schema
(ECS) JSON line, which CDP ships to OpenSearch. What CDP keeps of each line, and how to search it, is in
[docs/monitoring.md](docs/monitoring.md).

#### Burst smoothing

Lines don't go straight to the console. `BurstSmoothingSink`
([`Utils/Logging`](EprRegisterEnrolBackend/Utils/Logging/BurstSmoothingSink.cs)), the `SmoothBursts` entry in
`Serilog:WriteTo`, queues every line and passes it on to the console sink at a steady rate, in order. Logging never
waits for it.

Why: CDP's log shipping looks to drop bursts. What was seen on ext-test, which logs at `Information` (CDP's
`environments/ext-test/defaults.env` in cdp-app-config sets `Serilog__MinimumLevel__Default`, `__Override__Microsoft`
and `__Override__System` to `Information` for every service, over this repo's `Warning`):

- The 0.211.0 containers logged their start-up lines ("Now listening", "Application started", "Seeded 9 test
  accreditations", "seed complete").
- The 0.213.0 container ran the RA-784 backfill, which wrote about 400 lines (554 KB) in under 100 ms. Only its first
  line, `starting`, reached OpenSearch. None of the start-up lines logged in the same second did, although the container
  carried on serving requests and logged 256 request lines afterwards. None of them were in `cdp-broken-logs`, so they
  were lost before indexing.
- After #293 packed and paced the same backfill (50 lines, then a 500 ms pause), its next run on ext-test showed its
  results in OpenSearch.

The path is stdout, then Docker's `awsfirelens` log driver with its default buffer, then CDP's Fluent Bit sidecar (1 MB
chunks, two retries before a chunk is discarded), then OpenSearch, and AWS warns that Docker "might run out of buffer
memory and discard buffer messages". This is the working explanation, not a proven cause: the sidecar logs its drops
to a CloudWatch group we can't see, and nobody has checked CDP's raw copy of the logs in S3. If the lost lines turn out
to be in S3, they were lost after Fluent Bit, and smoothing stdout doesn't help. management-be got 534 lines through in
one second, so it is the burst, not the count, that looks to matter.

The settings are the `Args` of `Serilog:WriteTo:0` (`appsettings.json` sets them explicitly; the code falls back to the
same values). Override one with an environment variable such as `Serilog__WriteTo__0__Args__linesPerSecond`. A value
the sink can't run with (zero, negative, `burst` over `queueCapacity`, a flush timeout of zero or over 20 seconds) stops
the service starting, with an error naming the setting. A `TimeSpan` is read with `TimeSpan.Parse`, so write
`00:00:05`: a bare `5` means 5 days, and is refused.

The defaults are judgements, not measured limits. `burst` 50 is what #293 wrote at a time on ext-test, and got through.
`linesPerSecond` 200 is double #293's rate, to leave room for request logging, and well under the 534 lines a second
management-be got through. The sink counts lines, not bytes, because it can't know a line's size before the console sink
formats it. So a burst of 50 packed lines of about 10 KB is still about 500 KB at once, which is why one-off jobs must
keep their output small too (below).

| Setting | Default | What it does |
| --- | --- | --- |
| `linesPerSecond` | `200` | The most lines written a second, sustained |
| `burst` | `50` | Lines that go out at once after a quiet spell, before the rate applies (a token bucket). At most `queueCapacity` |
| `queueCapacity` | `10000` | Lines waiting to be written. A line that finds the queue full is dropped |
| `shutdownFlushTimeout` | `00:00:05` | How long shutdown waits for the queue to be written. At most `00:00:20`. Shutdown waits for the sink's reader for at most this plus 1 second (see below) |

Nothing is dropped silently while the service is running or stopping normally. Dropped lines are counted, and the next
line written is preceded by one Error line, `Dropped <n> log lines because the log queue was full or closed`. At shutdown, lines still queued after `shutdownFlushTimeout`
are reported, with any refused lines not yet reported, in one final Error line, `Dropped <n> log lines at shutdown: ...`.
Both have `log.logger` `EprRegisterEnrolBackend.Utils.Logging.BurstSmoothingSink`, and are at Error so that lost lines
are noticed: the existing `5xx and Errors` alert reports them. If, after `shutdownFlushTimeout`, the console sink is still stuck
writing a line 1 second after being told to stop (for example stdout has stopped draining), shutdown doesn't wait for
it: the final report goes to stderr through Serilog's `SelfLog` instead, and nothing more is written to the console. So
shutdown never waits for the sink's reader longer than `shutdownFlushTimeout` plus 1 second (6 seconds by default).
Writing the final report and closing the console sink after that aren't timed, the same as with a plain console sink.
The flush runs when the host disposes the logger, after the hosted services have stopped, inside ECS's 30-second stop
timeout. If the console sink itself fails on a line, the line is lost, the failure goes to stderr through Serilog's
`SelfLog`, and logging carries on.

The trade-off: a line is on stdout only once the reader has written it, not when the code logs it. If the process dies
without disposing the logger (an unhandled exception on a background thread, an out-of-memory kill, or ECS killing the
task after its stop timeout), whatever is still queued is lost with no report, and those can be the lines that explain
the crash. The queue is usually close to empty, so this is a few lines at most outside a burst.

The console sink formats each line on the reader, not on the thread that logged it. The ECS formatter would read the
trace and the thread from the thread formatting the line, so the formatter is `CdpEcsTextFormatter`
([`Utils/Logging`](EprRegisterEnrolBackend/Utils/Logging/CdpEcsTextFormatter.cs)). It writes `trace.id` and `span.id`
from what Serilog records on the line when it is logged, and `process.thread.id` and `process.thread.name` from the
thread the sink records then. Everything else is the stock `EcsTextFormatter`.

Development uses the same entry: `appsettings.Development.json` has no `WriteTo` of its own, because .NET merges arrays
by index and one would merge into this entry. So `docker compose` and the end-to-end stacks smooth bursts too.

#### Logging from one-off jobs, migrations and diagnostics

The sink caps the rate, not the number of lines, and a long burst still fills the queue. So a job that logs a lot:

- logs its summary (counts, outcome) first, so the result is in the log even if its detail is not;
- packs detail into fewer lines, several records to a line, keeping each line well under the 16 KB at which the
  container runtime splits a log line (aim for about 10 KB; the RA-784 backfill packs 40 register rows a line);
- never writes hundreds of lines back to back.

### Accreditation Applications API

RA-101 adds an `accreditationApplications` MongoDB collection and a full REST API for managing operator accreditation applications.

#### Collection setup

Create the collection with schema validation and indexes by running:

```js
import { createAccreditationApplicationsCollection } from "./EprRegisterEnrolBackend/Utils/Mongo/Scripts/create-accreditation-applications-collection.js";
await createAccreditationApplicationsCollection(
    "mongodb://localhost:27017",
    "epr",
    "accreditationApplications",
);
```

#### Endpoints

Base path: `api/v1/accreditation-applications/{organisationId}`

| Method   | Path                                                                      | Description                                                                                                                                                                                                                                                                             |
| -------- | ------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `POST`   | `/{organisationId}/{registrationId}/{materialType}/seed`                  | Create a new application, pre-populated via ReEx (RA-928). With an approval held here before that year, from the registration's ReEx accreditation whichever earlier year it is from; 409 when that approval has no accreditation number. With none, from ReEx's accreditation for the year before only (else 404). A live application for the year is returned as is                                                                                                |
| `GET`    | `/{organisationId}/{registrationId}/{materialType}/reaccreditation-offer` | The year the manage page offers to apply for (RA-928): `{ "offer": null, "thisYear": 2027 }` or `{ "offer": { "year": 2028, "action": "Start" \| "Continue" }, "thisYear": 2027 }`; `thisYear` is always present: the backend's `CurrentYear` (override included), so the frontend can warn when its own year differs. This year, then next year. Per year, the live application first, as the seed: `Continue` when it is Saved or Started, not offered when it has any other live status; with no live application, `Start` only when it would seed as a re-accreditation (a numbered approval held here for an earlier year; never a first application). Glass is `Glass`, whatever the recycling process, as the seed. 400 as the seed |
| `GET`    | `/{organisationId}`                                                       | List all applications for an organisation                                                                                                                                                                                                                                               |
| `GET`    | `/{organisationId}/{applicationId}`                                       | Get a single application                                                                                                                                                                                                                                                                |
| `PATCH`  | `/{organisationId}/{applicationId}/prns`                                  | Update the PRNs section                                                                                                                                                                                                                                                                 |
| `PATCH`  | `/{organisationId}/{applicationId}/business-plan`                         | Update the business plan section                                                                                                                                                                                                                                                        |
| `PATCH`  | `/{organisationId}/{applicationId}/sampling-plan`                         | Update the sampling plan section                                                                                                                                                                                                                                                        |
| `POST`   | `/{organisationId}/{applicationId}/files`                                 | Add a file to the sampling plan                                                                                                                                                                                                                                                         |
| `DELETE` | `/{organisationId}/{applicationId}/files/{fileId}`                        | Remove a file from the sampling plan                                                                                                                                                                                                                                                    |
| `POST`   | `/{organisationId}/{applicationId}/submit`                                | Submit the application (requires all sections `Completed`)                                                                                                                                                                                                                              |
| `POST`   | `/case-management/{workItemId}/status`                                    | Push a Case Management service work-item status change onto `ApplicationStatus` (Case Management service caller). 400 when `toStateId` is null or blank. A `toStateId` with no entry in `CaseManagementStatusMapping.StatusPushMap` sets no status and only advances the ordering watermark; it is logged at Error unless it is in `KnownIgnoredStateIds` (`queried`, which management-be pushes for a deadline change on a queried item). RA-884: Case Management's `close-query-for-determination` action (to `awaiting-decision`) on a `Queried` application closes the query for a determination: each queried section is put back to what was last sent (its newest snapshot; a section with no copy is left as it is and logged at Warning) and to the status its content gives it, the queried section keys are cleared, and the application is `AwaitingDecision`, so the approval or rejection that follows is legal and a section edit or resubmit is a 409 (also when management-be refuses a resubmit's resume racing the close). Any other `awaiting-decision` push only sets the status. RA-927: an `approved` push for an application that holds no accreditation number is a 409 with `rule` `AccreditationNumberMissing` (the same answer the dual-write sync gives), writes nothing and is logged at Error                                                                                                                                                                        |
| `GET`    | `/case-management/{organisationId}/{applicationId}/accreditation-summary` | Read-only accreditation summary of an Approved application for the Case Management service's Accreditation summary tab (RA-769): an allow-list of the application, selected overseas sites and their active interim sites, sampling plan and BES files (Case Management service caller) |

#### In-year change requests (RA-492)

Base path: `api/v1/accreditation-changes/{organisationId}/{applicationId}`, where `applicationId` is an **Approved** exporter accreditation application. A change request (`accreditationChangeRequests` collection, `InProgress` → `Submitted`) adds existing registered overseas sites (`selected: false`) to that accreditation; it reuses each site's `siteId` and ORS id and never modifies the approved application, so the sites stay registered until a regulator decision. At most one `InProgress` request of ORS changes (the draft) exists per organisation, registration and material (RA-659), and at most one tonnage band upgrade draft beside it (RA-497, below): registration-only items, such as a new registered ORS, and accreditation items share it, and it holds at most one accreditation's items. The accreditation routes below and the registration routes further down reach the same draft. It may hold several sites. The charge is £328 per site added to the accreditation, with no tonnage fee; every other item is free.

Submit sends the whole request to management-be as one `POST /work-items` (RA-767): `typeId` `add-overseas-site` when it adds any ORS, otherwise `update-overseas-site` or, for a request holding only ORS withdrawals (RA-676), `withdraw-overseas-site`, or, for one holding only new registered ORSs (RA-659), `add-new-overseas-site`, with each of `payload.sites[]` naming its own `typeId`, adds first. `payload.operatorRequestId` is the request id, on every attempt; `chargePence` and `paymentReference` are sent only when the request adds an ORS (RA-682 AC05), and management-be sets the submission's size. management-be creates one work item per site in a single transaction, all or none, and answers `{ submissionReference, workItems: [{ siteId, id, applicationReference, typeId }] }` (RA-739, RA-767). Each site item stores its own `caseManagementReference` and `caseManagementWorkItemId`, matched by `siteId`, and the request stores the shared `submissionReference`, which the API returns on the request for the operator's submitted page (RA-600, RA-659). The API returns `caseManagementReference` on each item, not on the request. A non-2xx response, a body that cannot be read, a missing submission reference or a submitted site without a reference is a failure: the request is reopened and submit returns 503. Unless management-be refused it with a 400, 401, 403, 404 or 409 (or Case Management is not configured), management-be may already hold the submission and replays a resubmit with the sites it first received, so the reopened request's sites are fixed (`sentToCaseManagement`): adding or removing one returns 409 until a resubmit succeeds. management-be owns these references. Each site's is an in-year change reference, `IYC-ORS-<yyyy>-<seq>` (for example `IYC-ORS-2026-0021`), not an application `AP…` reference, and the submission's is `SUB-<yyyy>-<seq>` (for example `SUB-2026-0001`). `<yyyy>` is the accreditation year, which a change request always has, with no fallback (RA-492). The in-year change `<seq>` is four digits for new references (RA-497; five before, and stored references are untouched): it counts per change code per year from `0001`; past `9999` the number wraps to `0001` but management-be's unique index refuses the repeat, so in effect `9999` is a cap (RA-739). The submission `<seq>` counts per year from `0001` and grows past `9999` rather than wrapping. The source of truth for the formats is the "Application reference" section of management-be's [docs/work-items.md](https://github.com/DEFRA/epr-register-enrol-management-be/blob/main/docs/work-items.md). `StubCaseWorkingApiAdapter` (`CaseWorking__UseStub`) mirrors both formats with in-process counters that restart at 1 with the app.

| Method   | Path | Description |
| -------- | ---- | ----------- |
| `GET`    | _(base path)_ | Accreditation header, every site with `accreditationStatus`/`lockedFields`/pending request, the draft, every request, and `pendingOrsIds` |
| `POST`   | `/requests/current/sites` | Add a registered site (`{ "siteId": 1 }`) to the draft, creating it if needed; 409 if the site is accredited or already in a submitted request, the draft's sites are fixed after a failed send, or (RA-659) the registration's draft holds another accreditation's items. RA-682: `"changeType": "update-overseas-site"` changes an accredited ORS instead. RA-676: `"changeType": "withdraw-overseas-site"` withdraws one, with its interim sites, from the accreditation: it holds no answers, evidence or charge (a request of only withdrawals needs no payment reference), 409 if the ORS is not accredited or has another change in the draft or a submitted request, and the item cannot be patched (409) or given BES evidence (422) |
| `PATCH`  | `/requests/current/sites/{siteId}` | Supply missing `country`, `coordinates`, `operationCodes`, `conditionsOfExport`; 400 if a field already has a value on the site (locked) |
| `DELETE` | `/requests/current/sites/{siteId}` | Remove a site: 200 with the draft, or 204 when the draft became empty and was deleted; 404 if the site isn't in the draft; 409 if the draft's sites are fixed after a failed send |
| `POST`   | `/requests/current/bes-evidence/initiate` | Start a CDP upload for BES evidence |
| `POST`   | `/requests/current/sites/{siteId}/bes-evidence/files` | Attach a scanned upload to a site in the draft, an add or (RA-682) an `update-overseas-site` item, which adds the file to the ORS's own on approval; an add takes it whether or not the rule requires it (`besEvidenceOffered`; optional where `besEvidenceRequired` is false), while an update takes it only for an ORS that needs it (each update's `besEvidenceUploadAllowed`) and a withdrawal never does, both 422; 409 once Case Management may hold the item |
| `DELETE` | `/requests/current/sites/{siteId}/bes-evidence/files/{fileId}` | Remove a BES evidence file uploaded on the draft; 422 for a file the ORS already holds on an update item, which can't be removed |
| `POST`   | `/requests/current/submit` | Declaration (`fullName`, `jobTitle`, `paymentReference`); 400 without a payment reference (RA-739), 422 with per-site errors when incomplete, 503 if Case Management fails (the request is reopened), otherwise `Submitted` |
| `POST`   | `api/v1/accreditation-changes/case-management/{workItemId}/status` (full path, not under the base path) | Case Management service caller (RA-495): push a work item's status change onto its change request item. `approved` grants the item in the same unit of work. An add-ORS item accredits its site from the body's `effectiveDate` (`yyyy-MM-dd`, required on an add's `approved`: 400 without it). An `update-overseas-site` item (RA-782): its changed details, interim site changes and new BES files are written onto the already accredited ORS, in legacy and the domain model, whose selection, accreditation date and status stay as they were. Its `validFrom` is the body's `effectiveDate`, the UK date the update was determined (AC6); a push without one, from a management-be that predates it, falls back to the UK date of `occurredAt`. A new interim site's number is minted as the operator's own add mints one, through the guarded write. A `withdraw-overseas-site` item (RA-676) needs the `effectiveDate` the caseworker entered, as an add does (400 without it), which may be in the past or the future: on `approved` the legacy site is no longer selected and holds it as `validTo` (its answers and BES files stay, so the ORS can be added again, with nothing locked, by the normal charged add, whose grant clears `validTo`), its interim sites are withdrawn from that date under this ORS only, and the Accreditation is written in a new version (`ChangeRequestWithdrawalGranted`) without the ORS's entry, all in one transaction. The item holds the date as its own `validTo` (RA-812; served on the change request view), not `validFrom`: the date as entered, stored as a date (00:00 UTC). Every in-year change's `validTo` is inclusive (review BE F8, `ChangeItemValidity`): the ORS is still accredited on that day and not on the day after, and a repeated `approved` naming another date is a 409, as for an add. The ORS stays on the registration, Registered, from the push, whatever the date, and a replay changes nothing. A `rejected` push leaves the ORS as it was. An `update-overseas-site` item of a **registered** ORS (RA-683, `selected: false`) is granted on the registration instead: its changed details are written as a new ORS version, valid from when it is recorded, and onto the unselected site of the current-year Approved accreditation when there is one; the ORS stays Registered and the item keeps the approval date. It returns 409 with nothing written if the registration has no Active ORS of that id, or the accreditation's site is now selected. For the other items, 409 with nothing written if the ORS is no longer accredited, an interim site it changes or removes is gone, or an interim site it adds has no details; 422 if the registration has no interim site numbers left. A `workItemId` no item holds is a 404, checked before the `effectiveDate`. 400 when `toStateId` is null or blank. A `toStateId` with no item status (`awaiting-decision`, `queried`, or one not in the table) changes no status, except RA-884's `close-query-for-determination` action (to `awaiting-decision`) on a `Queried` item: it closes the query for a determination, discarding the response not sent (the item goes back to what Case Management last received; what was sent and has gone from the item since is logged at Warning), and makes the item `DulyMade`, so the approval or rejection that follows is applied and an answer change or resubmit is a 409 (also when management-be refuses a resubmit's resume racing the close). A `duly-make-during-query` push (to `queried`, so the item stays `Queried`) records its payment date as an offline payment, as a `duly-made` push does. A state not in the table and not known-ignored is logged at Error. The same body, auth and ordering guards as the accreditation application's `/case-management/{workItemId}/status` |

##### Tonnage band upgrade (RA-497)

Base path: `api/v1/accreditation-changes/{organisationId}/{applicationId}/tonnage-band-upgrade`, where `applicationId` is a granted (**Approved**) accreditation of **either** operator type (exporter or reprocessor) for the current year (`CurrentYear`) with its registration id; otherwise 409. With `DomainModel:DualWrite` on, an accreditation whose group the domain model holds (migrated) but without its Accreditation (the one the grant writes the band to, found as the grant finds it, read outside any transaction; for example after a recorded migration conflict) is refused too: every route but cancelling the draft is a 409 ("...its record in the domain model is missing."), which the frontend shows as "You cannot upgrade your tonnage band"; a draft can still be cancelled. A group not yet migrated is eligible: the grant's unit of work migrates it first, which builds the Accreditation. Its band is `prns.plannedTonnageBand`; one with none recorded (only seed data or a hand edit: a real application cannot be submitted without it) is taken to be on `UpTo500` throughout: the state, the draft's `fromBand`, the charge, the band sent to Case Management and the grant (`TonnageUpgradeCharges.CurrentBand`, RA-497 AC17). Behind `FeatureFlags:InYearChangesEnabled`, as every route here. A tonnage band upgrade is a change request holding one `tonnageBandUpgrade` item and no sites. It is a draft of its own: the one-draft index (`one_in_progress_request_per_registration_and_kind`) is keyed by organisation, registration, material and change kind (the tonnage item's `changeType`, absent on an ORS request), so a registration has at most one ORS draft and one tonnage draft, which never share a request; the ORS routes never take up the tonnage draft. Startup drops the pre-RA-497 index (`one_in_progress_request_per_registration`) by name. The item stores `fromBand` (the accreditation's band, set again at submit) and `requestedBand`, which must be higher (`UpTo500` < `UpTo5000` < `UpTo10000` < `Over10000`). The charge is the band fee difference (the accreditation fee table) plus the admin fee (`InYearCharges:TonnageUpgradeAdminFeePence`, default £100), shown on the request view's `tonnageBandUpgrade.charge` as `{ bandDifferencePence, adminFeePence, totalPence }` (as stored at submit; today's while a draft) and as the request's `charge.totalPence`. The band is unchanged until the regulator grants the upgrade.

| Method   | Path | Description |
| -------- | ---- | ----------- |
| `GET`    | _(base path)_ | `{ state, requestId, currentBand, currentBandAssumed, higherBands }` (`currentBandAssumed` is `true` only when no band is recorded and `currentBand` is the assumed `UpTo500`, so the pages can warn the operator) for the landing page's "Upgrade tonnage" link: `Draft` (the draft, for its review page), `Unpaid` (submitted and not yet paid for, for its pay page), `Pending` (submitted, paid for or duly made, awaiting a decision, for the change list filtered to tonnage), `TopBand` (nothing in progress and no higher band) or `None`. `requestId` is null for `None` and `TopBand` |
| `GET`    | `/requests/current` | The draft (a change request view); 404 when there is none |
| `POST`   | `/requests/current` | `{ "requestedBand": "UpTo5000" }`: start the draft (201) or resume it with that band (200). 400 (`errors.requestedBand`: "Select a higher tonnage band") without a band or with one that isn't higher; 409 on the top band, while another upgrade of the accreditation awaits a decision (submitted and not granted, refused or withdrawn), or once Case Management may hold the draft |
| `PATCH`  | `/requests/current` | `{ "requestedBand": … }`: change the draft's band; 404 without a draft; 400 and 409 as above |
| `DELETE` | `/requests/current` | Cancel the draft: 204; 404 without one; 409 once Case Management may hold it |
| `POST`   | `/requests/current/submit` | Declaration (`fullName`, `jobTitle`, `email`, `paymentReference`, which is required as the upgrade is always charged): 200 with the submitted request, carrying `submissionReference` and the item's `caseManagementReference`. 404 without a draft; 409 if another upgrade awaits a decision or the requested band is no longer higher; 422 for a request that also holds sites; 503 if Case Management fails, as for ORS: the draft is reopened and a retry is sent with the same `operatorRequestId` |

Submit sends one `POST /work-items` with `typeId` `upgrade-tonnage-band` and management-be's contract for it (its docs/work-items.md, "Tonnage band upgrade"): the ORS payload's top-level fields (`operatorRequestId`, `operatorOrganisationId`, `accreditationApplicationId`, `organisationName`, `registrationId`, `registrationReference`, `accreditationReference`, `material`, `accreditationYear`, `nation`, `wasteProcessingType`, `operatorOrgNumber`, `submittedBy`), `chargePence` (the total), `paymentReference` and `tonnageBand: { fromBand, toBand }`, with no `sites`. management-be answers 201 with the work item itself: its `id`, `payload.submissionReference` (`SUB-<yyyy>-<seq>`) and `payload.applicationReference` (`IYC-TON-<yyyy>-<seq>`), stored as the request's `submissionReference` and the item's `caseManagementReference` and `caseManagementWorkItemId`. A response without both references is a failure. The card and bank payment routes (RA-600) take a tonnage upgrade from either operator type.

Case Management pushes the work item's status to `api/v1/accreditation-changes/case-management/{workItemId}/status` (RA-497 T6), mapped as for an ORS item, which finds the tonnage item by its `caseManagementWorkItemId` (index `by_tonnage_case_management_work_item`). A duly-made push with a `paymentDate` records the bank transfer for the item's charge. management-be sends `approved` only at confirm contact (Granted), with the approval date as `effectiveDate` (without one, the UK date of `occurredAt`, as for an update). The grant, in the same unit of work: the legacy accreditation application's `prns.plannedTonnageBand` becomes the requested band, and with dual-write the domain model's Accreditation takes it in a new version (`TonnageBandChanged`) with `tonnageBandUpdatedAt` set to the approval date; the item is `Approved`, `validFrom` the approval date and `validTo` the accreditation's end (31 December of its year, inclusive: the band holds for the whole of that day), both served on the request view's `tonnageBandUpgrade`. A replay writes nothing; an accreditation already on a higher band is a 409 with nothing written. `rejected` leaves the band as it was, and the operator can ask again. The admin operator-journey API's accreditation rows carry the band and `tonnageBandUpdatedAt` (docs/openapi/admin-api.yaml). The accreditation API's get-one response builds `tonnageBandHistory` from the Accreditation's versions when the model holds it (G3): the old band from the approval, then the new band from the upgrade's approval date; without it (dual-write off, or not in the model) it is the one legacy entry, the current band since the approval.

##### The registration's draft (RA-659)

Base path: `api/v1/accreditation-changes/{organisationId}/registrations/{registrationId}/{materialType}`, for an **Approved** registration the organisation holds (404 for an unknown registration, one the organisation doesn't hold or another material; 409 when the registration isn't Approved). These routes reach the same draft as the accreditation routes above, so an operator with or without an accreditation can add a new registered ORS (`add-new-overseas-site`) to it, or change a registered ORS's details (RA-683, an `update-overseas-site` item that is not selected, belongs to no accreditation and is free). A new ORS belongs to no accreditation, is not selected, is free and has no BES evidence or interim sites. It has a negative `siteId` until submit, which reports its missing details under that id (for example `sites[-1].addressLine1`), and gets its ORS id at submit: 3 digits, one more than the highest the registration has ever had, never reused. A new ORS removed from the draft after a failed submit gave it an ORS id keeps that id used up, so the draft is kept (empty) rather than deleted.

| Method   | Path | Description |
| -------- | ---- | ----------- |
| `GET`    | _(base path)_ | The registration's Active ORSs as sites, and every request of that registration and material, newest first (RA-697) |
| `GET`    | `/requests/current` | The draft, read against its accreditation's ORSs, or the registration's when it holds no accreditation; 404 when there is none |
| `POST`   | `/requests/current/new-sites` | Start a new ORS with its `siteName`, creating the draft if needed: 201 with `{ itemId, request }`; 400 without a name; 409 for a reprocessor registration or when the draft's sites are fixed after a failed send |
| `PATCH`  | `/requests/current/new-sites/{itemId}` | Supply or change the new ORS's address, `country`, `coordinates`, contact and `operationCodes`; only what is sent changes, and a blank optional field is cleared; 400 for an invalid value; 404 if the item isn't a new ORS in the draft; 409 once Case Management may hold it |
| `DELETE` | `/requests/current/new-sites/{itemId}` | Remove a new ORS: 200 with the draft, or 204 when the draft became empty and was deleted; 404 if the item isn't a new ORS in the draft; 409 if the draft's sites are fixed after a failed send |
| `POST`   | `/requests/current/site-updates/{siteId}` | Start changing a registered ORS's details (RA-683), creating the draft if needed: 201 with the draft, or 200 when the update is already in it; 404 for an unknown ORS; 409 for a reprocessor registration, a withdrawn ORS, one held by a submitted request or another change in the draft, or when the draft's sites are fixed after a failed send |
| `PATCH`  | `/requests/current/site-updates/{siteId}` | Change `siteName`, the address, `country`, `coordinates`, contact and `operationCodes`; only what is sent changes, and a blank optional field is cleared; 200 with the draft; 400 for an invalid value; 404 if the draft holds no update of the ORS; 409 once Case Management may hold it |
| `DELETE` | `/requests/current/site-updates/{siteId}` | Take the update out: 200 with the draft, or 204 when the draft became empty and was deleted; 404 if the draft holds no update of the ORS; 409 if the draft's sites are fixed after a failed send |
| `POST`   | `/requests/current/submit` | As the accreditation route's submit. A draft holding no accreditation is sent with the registration as the applicant and, as nothing in it is charged, needs no payment reference; 404 when there is no draft; 422 with per-site errors when incomplete, or when the registration has no ORS ids left |

#### Seed request body

`registrationId` and `materialType` are route segments (see [Endpoints](#endpoints) above), not body fields:

```json
{ "year": 2025 }
```

Valid `materialType` route values: `Steel`, `Wood`, `Aluminium`, `Fibre`, `Glass`, `Paper`, `Plastic`

#### Application lifecycle

`Saved` → `Started` (on first section edit) → `Submitted` (on submit) → `Approved` or `Rejected` (`Queried` may occur after submission)

Each section tracks its own status: `NotStarted` → `InProgress` → `Completed` (`Submitted`/`Queried` reserved for future use)

#### External adapters

`IReExApiAdapter` and `ICaseWorkingApiAdapter` are wired to stub implementations locally. They log calls but do not make real HTTP requests. Replace with live implementations when integrating with ReEx and CaseWorking services.

Swagger UI is available at `/swagger` when running locally.

##### ReEx API (epr-backend) integration

`HttpReExApiAdapter` (`EprRegisterEnrolBackend/AccreditationApplication/Adapters/HttpReExApiAdapter.cs`) is the live implementation of `IReExApiAdapter`, used to seed a new accreditation application from an organisation's prior-year ReEx data (`POST /{organisationId}/{registrationId}/{materialType}/seed`, see [Endpoints](#endpoints) above). It calls two [epr-backend](https://github.com/DEFRA/epr-backend) endpoints, both via `ReExClient` (`EprRegisterEnrolBackend/ReEx/ReExClient.cs`):

| Method | Path | Called for | epr-backend source |
| --- | --- | --- | --- |
| `GET` | `/v1/organisations/{organisationId}` | Every seed: the full organisation record, resolved to the matching registration and its linked accreditation | [`src/routes/v1/organisations/get-by-id.js`](https://github.com/DEFRA/epr-backend/blob/main/src/routes/v1/organisations/get-by-id.js) |
| `GET` | `/v1/organisations/{organisationId}/registrations/{registrationId}/accreditations/{accreditationId}/overseas-sites` | Exporter registrations only, to populate `OverseasSites` on the seeded application | [`src/overseas-sites/routes/accreditation-list.js`](https://github.com/DEFRA/epr-backend/blob/main/src/overseas-sites/routes/accreditation-list.js) |

Seeding sequence (`HttpReExApiAdapter.GetAccreditationAsync`, or `GetAccreditationBeforeAsync` for a re-accreditation):

1. Fetch the organisation, locate the registration matching the requested `registrationId`, and derive whether it's a reprocessor or exporter registration.
2. Resolve the company's registered-office address (see the `ROA` comments in the adapter for the address/postcode fallback rules) and the registration's Regulator Nation, derived from that registration's own `SubmittedToRegulator` via `RegulatorNationMapper` (see the `RA-526` comments in the adapter and on `ReExAccreditationDto.Nation`) — unrecognised or missing regulator codes default to England.
3. Locate the accreditation linked to that registration and confirm its `validFrom` year is the requested year (`GetAccreditationBeforeAsync`: any year before the requested one). The returned `Year` is that `validFrom` year.
4. For exporter registrations only, call the overseas-sites endpoint and map the result onto the seeded application. A 404 means ReEx holds no sites: the seed goes on with none and logs a warning (RA-928). Any other failure fails the seed (502 or 503). The RA-794 IsNewSite scanner, which makes the same `GetAccreditationAsync` call, passes `OverseasSitesNotFound.Fail`, so for it a 404 fails the lookup.
5. Map PRN issuance, business-plan, and contact-detail fields from the fetched organisation, together with the resolved address and Nation, into the returned `ReExAccreditationDto`.

`IReExApiAdapter.GetLinkedDefraOrganisationAsync` and `GetOrganisationNumberAsync` reuse the same organisation `GET` above; no other epr-backend endpoint is called.

`AccreditationApplicationEndpoints.Seed` then copies this `ReExAccreditationDto` field-for-field into the persisted `AccreditationApplicationModel`.

The full epr-backend API surface — including both endpoints above — is documented in its swagger definition, published as a static snapshot at [DEFRA/epr-re-ex-service: `docs/architecture/api-definitions/internal-api.yaml`](https://github.com/DEFRA/epr-re-ex-service/blob/main/docs/architecture/api-definitions/internal-api.yaml) (epr-backend itself serves the live version at `/swagger` when run locally; there's no swagger file checked into the epr-backend repo itself). Both endpoints above are documented there with full response schemas (`OrganisationResponse` and `AccreditationOverseasSitesResponse`).

### Service client APIs

Other services read this backend's data through two read-only APIs, both signed with a client id
and HMAC-SHA256 (`ServiceClientAuthenticationHandler`). Each client is configured as
`ServiceClients__Clients__N__Name` and `ServiceClients__Clients__N__ClientId` (non-secret config),
with its secret in CDP secrets as `AUTH_SHARED_SECRET__{NAME}` (and `AUTH_SHARED_SECRET__{NAME}_NEXT`
while it is rotated). A client with no secret is rejected. Both APIs share the per-client request
limit (`ServiceClients__RateLimitPermitsPerMinute`, 429), the database query time limit
(`ServiceClients__QueryTimeoutSeconds`, 503), the access log, and RFC 9457 problem errors.

| API | Paths | Who may call it | Contract |
| --- | --- | --- | --- |
| Accreditation API | `/v1/...` | Any configured service client (ReEx) | [`docs/openapi/registration-accreditation-api.v2.yaml`](docs/openapi/registration-accreditation-api.v2.yaml), [onboarding guide](docs/reex-api-onboarding.md). Before changing it, read [Changing the Accreditation API safely](docs/api-change-guide.md) |
| Admin API (RA-740) | `/admin/...` | Only the client named `admin` (`epr-register-enrol-admin`, secret `AUTH_SHARED_SECRET__ADMIN`); any other client gets 403 | [`docs/openapi/admin-api.yaml`](docs/openapi/admin-api.yaml) |

The Admin API is for the delivery team's support tool. `GET /admin/accreditation-applications`
searches every application in the Legacy `accreditationApplications` collection (any status, any
year), by `q` across the accreditation number, registration number, organisation number and
organisation name, and by `status` and `year`, most recently updated first. Each item is the
stored application, including personal and commercially sensitive data, so neither may be logged
by the caller.

For the Admin UI's case management search (RA-751), `GET /admin/accreditation-application-statuses`
gives the status of the Legacy application linked to each of up to 50 Case Management work items
(by `workItemId`, matched against the stored `caseManagementWorkItemId`), listing a work item with
no linked application as not found. `GET /admin/case-management-status-mapping` serves the table
the Case Management push receivers apply, which maps each pushed work item state to the
application status it sets.

The Operator journey search (RA-753) sits beside the Legacy search and reads the domain-model
collections, current versions only: `GET /admin/operator-journey/accreditations`,
`/applications`, `/registrations`, `/organisations` and `/overseas-sites`, plus
`/overseas-site-countries` for the country filter's choices. `/applications` lists every application
type (RA-824), narrowed by the repeatable `applicationType` filter; its `year` filter is the
accreditation year, so it is taken only with `applicationType=Accreditation` alone (`400
year_needs_accreditation_only` otherwise), and each row carries its `applicationType`. Each takes the same `q`,
`searchFields`, `pageNumber` and `limit` as the Legacy search, and its own repeatable filters. Each
row is a summary with the record's organisation, looked up in `organisations`; it holds no contact
details or addresses. The record types share one pipeline (`AdminApi/OperatorJourney`), so another
type is one more `OperatorJourneyRecordType` subclass.

For the Admin UI's Linked records panels (RA-755), the searches also take exact id filters that find
the records linking back to one: `registrationId`, `applicationId` and `overseasSiteId` on
`/accreditations`; `registrationId`, `reExOrganisationId` and `caseManagementWorkItemId` on
`/applications`; `organisationId` on `/registrations`; `registrationId`,
`proposedByApplicationId` (the site's own proposer) and `interimSiteProposedByApplicationId` (any of its
interim sites' proposers) on `/overseas-sites`; and `reExOrganisationId` on `/organisations`. Like the other filters they are
repeatable (OR), combine with `q` and each other (AND), and match current versions only. An id nothing
links to is an empty page. A malformed value is `400 invalid_<name>` (for example
`invalid_registration_id`), and every refused filter value is logged at Warning with only its length.

The migration's conflicts (RA-823) are one more record type: `GET
/admin/operator-journey/migration-conflicts` searches `migrationConflicts`, every conflict when there
is no `q` or `kind`, most recently recorded first. `q` is an ID matched whole, never in part: the
conflict's `id`, `reExRegistrationId`, `registrationId`, `applicationId` (an application the conflict
lists or kept the values of) or `orsId`. `reExRegistrationId` and `orsId` match case included; the
three ObjectIds match 24 hex characters in either case. `kind` is repeatable (OR), with the `MigrationConflictKind`
names; any other value is `400 invalid_kind`. Each row is the conflict's kind, its ids, ORS id and site
number, the number of applications concerned (those listed plus the one kept, each once) and when it
was recorded. A ReEx registration id is sent as stored, which is blank when the Legacy application held
none. Conflicts are not versioned: `/{id}` reads one as stored, and `/{id}/versions` is `404
not_versioned`.

The Operator journey record page (RA-754) adds two reads under each record type. For the four
versioned types, `GET /admin/operator-journey/{type}/{entityId}/versions` lists every version of a
record, newest first, with the version number, `validFrom`, `validTo`, `status`, whether it is
current, and why and by whom it changed (`lastChange`), plus the total. `GET
/admin/operator-journey/{type}/{id}` reads one stored document by its Mongo `_id` (a version's `id`
from that list, or an organisation's `id`), as the raw document in relaxed extended JSON, like the
Legacy read. Organisations are not versioned: their `/versions` is `404 not_versioned`. A record that
does not exist is `404 record_not_found`, and a malformed id is `400 invalid_id`, both kept apart from
a failure; a stored version the list can't be built from is `500 invalid_stored_record`, logged at
Error.

### Testing

Tests run a full `WebApplication` backed by [Ephemeral MongoDB](https://github.com/asimmon/ephemeral-mongo). Endpoint tests use no mocks — they read and write an in-memory database. The one accepted exception is a query timeout, which Ephemeral MongoDB can't produce on demand: the `503 query_timeout` tests fake it by throwing `MongoExecutionTimeoutException`. The Operator journey search tests use an NSubstitute `IMongoDbClientFactory`/`IMongoCollection`; the Legacy admin tests (`AdminApiEndpointTests`) use a hand-written `ILegacyApplicationSearch`.

Rather than a host per test, a slow endpoint test class can share one app per class (an `IClassFixture`) and put
the database back to what startup left before each test with `TestSupport/DatabaseSnapshot`; tests that drive the
persistence classes straight against Mongo can share one database per class with `TestSupport/SharedTestDatabase`.

```bash
dotnet test
```

The `AccreditationApplication` test suite covers:

- Endpoint integration (seed, CRUD, submit, approve, reject)
- Section status computation
- FluentValidation validators (PRNs, business plan, seed, submit)
- `ApplicationReferenceService`

### Running

Run CDP-Deployments application:

```bash
dotnet run --project EprRegisterEnrolBackend --launch-profile Development
```

### SonarCloud

Example SonarCloud configuration are available in the GitHub Action workflows.

### Dependabot

We have added an example dependabot configuration file to the repository. You can enable it by renaming
the [.github/example.dependabot.yml](.github/example.dependabot.yml) to `.github/dependabot.yml`

### About the licence

The Open Government Licence (OGL) was developed by the Controller of Her Majesty's Stationery Office (HMSO) to enable
information providers in the public sector to license the use and re-use of their information under a common open
licence.

It is designed to encourage use and re-use of information freely and flexibly, with only a few conditions.
