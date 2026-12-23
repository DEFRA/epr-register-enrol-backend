# Read-switch readiness (RA-705, phase 5)

Checks to run before `DomainModel:ReadFromModel` is switched on in an environment. With the flag on, the
accreditation-application routes and the service-client accreditation API serve the domain model:

- an application missing from the model answers 404 (there is no legacy fallback);
- the nation and organisation number shown come from the model's Registration and Organisation.

## Scripts

| Script | Writes? | Use |
|---|---|---|
| `read-switch-readiness-checks.js` | No | Safe in any environment. Run it before switching the flag on |
| `read-switch-readiness-test.js` | Yes: tagged fixtures, removed at the end | Dev, test or local only. Proves each check flags its case and clears once fixed |

Run either with:

```
mongosh "<connection string>/<database>" --file <script>
```

Both scripts are run in CI under Jint against Ephemeral Mongo, by `ReadSwitchReadinessScriptTests`, the same way
`legacy-data-survey.js` is. That makes them known to work, but they still need a run in a real environment.

## Acceptance criteria

| # | Criterion | Check | Expected |
|---|---|---|---|
| 1 | Every legacy accreditation application has a current Application version in the model | A | No rows |
| 2 | Every application whose legacy document holds a nation has it on the model's current Registration | B | `[]` |
| 3 | Every organisation whose legacy applications hold an organisation number has it on the model's Organisation | C | `[]` |
| 4 | Every legacy application carries a waste processing type (the model always serves one) | E | `[]` |
| 5 | Each check catches the case it exists for and clears once it is fixed | fixture test | `ALL PASS (11)` |
| 6 | With dual-write on, opening an application whose nation or number was missing removes it from B and C | B and C, before and after | It drops off |
| 7 | Case Management holds every interim site number the migration changed (RA-872) | F | `pending: 0`, `needsAttention: 0`, `needingAttention: []` |
| 8 | The final resend has run: every renumbering was sent again after `ResendDoneBefore` | F | `oldestDoneAt` later than `ResendDoneBefore`, or `null` |

Check D prints totals for context: legacy applications against current accreditation Application versions. Once the
migration has finished, the two should be equal.

## Interim site numbers in Case Management (RA-872)

The migration renumbers some interim sites (for example `SN-0101` becomes `003`). With `ReadFromModel` on, the
operator and the accreditation summary show the new number, so Case Management must show it too. The migration
records each renumbering in `interimSiteRenumberings`, and a sender in the backend asks Case Management to renumber
its work items every minute. The sender is off until `DomainModel:InterimSiteRenumbering:SendEnabled` is on (it needs
`DualWrite`); management-be must be deployed with `PUT /work-items/interim-site-numbers` first. Work items created after a renumbering was first sent still carry
the old number, so every renumbering is sent once more before the switch:

1. In `cdp-app-config`, with `DomainModel:InterimSiteRenumbering:SendEnabled` already on and the renumberings sent,
   set `DomainModel:InterimSiteRenumbering:ResendDoneBefore` to the current UTC time (for example
   `2027-03-01T09:00:00Z`) and deploy. A time in the future is ignored, with a warning in the log, until it has passed.
2. Wait a few minutes for the sender, then run check F. Expect criteria 7 and 8.
3. Anything under `needingAttention` is a work item Case Management could not renumber (missing, or holding another
   number). Fix it in Case Management by hand, then set the renumbering's `status` back to `Pending` and its `attempts` to `0` so it is sent
   again, or record why it can be left.
4. Readiness (`/health/ready`, check `interim-site-renumbering`) shows Degraded while anything is pending or needs
   attention. It must be Healthy before the flag goes on.

`ResendDoneBefore` can stay set afterwards: each renumbering is resent only once, as it is done again after that time.

## What only the API shows

Which source the JSON comes from can't be seen in Mongo. The automated tests cover it, for both flag states, against
a replica set:

- every route answers the same JSON with the flag off and on, over the same data;
- the golden-JSON files under `EprRegisterEnrolBackend.Test/DomainModel/ReadModel/Golden` are produced by legacy and
  by the model alike, in every status, for exporters and reprocessors.
