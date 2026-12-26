# RA-872 interim site renumbering: QA checkable in Mongo

The domain model migration renumbers interim sites whose number is not three digits (`SN-0101` becomes `003`). Case
Management held the legacy number, so after phase 5 the two apps showed different numbers. Now:

1. The migration records each renumbering in `interimSiteRenumberings` (status `Pending`), in the same transaction as
   the renumbering. A startup backfill records the ones made before this change from their `InterimSiteRenumbered`
   conflicts.
2. A sender in the backend (off until `DomainModel:InterimSiteRenumbering:SendEnabled` is on; it needs
   `DomainModel:DualWrite`) asks Case Management to renumber its work items every
   minute (`PUT /work-items/interim-site-numbers`) and marks each renumbering `Done`, `NeedsAttention` (Case Management
   could not settle a work item, or still not reached after 50 attempts) or leaves it `Pending` (Case Management not
   reached; sent again, least recently tried first).
3. Before phase 5, `DomainModel:InterimSiteRenumbering:ResendDoneBefore` sends every renumbering once more, for work
   items created after it was first sent. See `read-switch-readiness.md`, criteria 7 and 8.

## Scripts

| Script | Where | Writes? | Use |
|---|---|---|---|
| `interim-site-renumbering-check.js` | backend database | No | Safe anywhere (`find` and `countDocuments` only). A: renumberings by status and those needing attention. B: conflicts with no renumbering. C: renumberings the model's ORS does not hold |
| `interim-site-renumbering-qa.js` | backend database | Yes: tagged `QA-RA872`, removed at the end | Dev, test or local only, on a database the backend has started on (for the indexes). Proves A, B and C flag their case and clear, and that the unique index refuses a duplicate |
| `docs/diagnostics/ra872-interim-site-numbers.js` (management-be) | Case Management database | No (guarded) | Safe anywhere. A: work items still holding an interim site number that is not three digits. B: work items with an `interim-site-numbers-renumbered` audit entry |

```
mongosh "<connection string>/<backend database>" --file interim-site-renumbering-check.js
mongosh "<connection string>/epr-register-case-management" docs/diagnostics/ra872-interim-site-numbers.js
```

The two backend scripts run in CI under Jint against Ephemeral Mongo (`InterimSiteRenumberingScriptTests`), and the
read-only one is checked against documents the backend itself writes. The Case Management script is tested with
Node stand-ins (`node --test docs/diagnostics/*.test.cjs`). **None has yet been run with mongosh against a real
environment.**

## Acceptance criteria

| # | Criterion | Check | Expected |
|---|---|---|---|
| 1 | Each check flags its case and clears once fixed; the unique index refuses a second renumbering of one interim site | `interim-site-renumbering-qa.js` | `ALL PASS (8)` |
| 2 | Every renumbering the migration recorded as a conflict is queued for Case Management (after the backend has started once, so the backfill has run) | backend check B | `unrecorded: 0` |
| 3 | Every queued renumbering matches the model: its ORS holds the new number, renumbered from the old one | backend check C | `notHeld: 0` |
| 4 | Case Management has been told about every renumbering | backend check A | `pending: 0`, `needsAttention: 0` |
| 5 | No work item still holds a legacy interim site number (with `InterimSiteRenumbering:IncludeClosed` on, the default) | Case Management check A | `total: 0` |
| 6 | The work items renumbered carry the audit entry | Case Management check B, and the work item's audit log in the UI | `renumbered` at least the number of work items changed; entry "Interim site numbers renumbered", by "Domain model migration" |

## Scenarios (local, all repos on this branch, `DomainModel__InterimSiteRenumbering__SendEnabled=true` on the backend)

With `SendEnabled` off, scenario 1's renumbering stays `Pending` (backend A), nothing is sent, and readiness has no
`interim-site-renumbering` check: that is the state every environment starts in on deploy.

| # | Scenario | Steps | Expect |
|---|---|---|---|
| 1 | Aysha's retest | An add-ORS request for an ORS with interim site `SN-0101`, queried. Turn the migration on (it renumbers `SN-0101`). Wait a minute. Phase 5 on; the operator renames the interim site and resubmits; the regulator approves and confirms contact | After the migration: backend A shows one `Done`; the work item shows `003` with the audit entry. After the grant: Case Management still `003`; the model's ORS holds the renamed site on `003` (RA-933) |
| 2 | Case Management down | Stop management-be, run the migration, wait two minutes | Backend A: `pending: 1`, `lastError` says Case Management could not be reached; `/health/ready` shows `interim-site-renumbering` Degraded. Start management-be: within a minute `Done`, readiness Healthy |
| 3 | A work item holding another number | Edit a work item's interim site number to `999` in Case Management's database before the migration | Backend A: `needsAttention: 1`, `lastError` names the work item with `conflict`. Nothing else on that work item changes |
| 4 | Resend | With scenario 1 done, submit a new application holding `SN-0101` (its work item gets the legacy number). Set `ResendDoneBefore` to now and restart | Within a minute the new work item shows `003`; backend A `Done`, its `doneAt` after `ResendDoneBefore` |
| 5 | Closed items kept | Set `InterimSiteRenumbering__IncludeClosed=false` on management-be; run scenario 1 with the work item approved | The approved work item keeps `SN-0101` (outcome `skipped-closed`); backend A still `Done`; Case Management check A lists it |
