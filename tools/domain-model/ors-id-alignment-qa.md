# RA-867 ORS ID alignment: QA scenarios checkable in Mongo

Run `ors-id-alignment-qa.js` (this folder) with `mode="seed"`, call the endpoint as Re/Ex's client
(`epr-ReEx-Client`, signed, with `x-cdp-user-id`), then run `mode="check"`. Reseed between scenarios.
Never against prod. Not yet run against a database at the time of writing.

Endpoint: `PUT /admin/registrations/R27QA0000008670PL/overseas-sites/ors-ids[?dryRun=true]`
Body: `{"requestId":"<new uuid>","reason":"QA","pairs":[...]}`

| # | Scenario | Pairs | Expect (HTTP) | Expect (check script / Mongo) |
|---|---|---|---|---|
| 1 | Renumber | `007→003` | 200, `changed: true`, outcome `corrected`, years 2026 and 2027 | Faro is 003 in both years and in 2027's undo copy; model has three current ORSs, one with `lastChange.reason: "OrsIdCorrected"`, from 007 to 003; ALL PASS |
| 2 | Swap | `001→002`, `002→001` | 200 | Lisbon 002, Porto 001 in both years; ALL PASS; model still three ORSs |
| 3 | Generate | `001→` (to null) | 200, outcome `generated`, to `008` | Lisbon 008 in both years |
| 4 | Resend | repeat scenario 1 with the **same** requestId and body | 200, `changed: false`, same pairs | nothing changes; one record in `orsIdAlignments` |
| 5 | Same id, new body | scenario 1's requestId with `002→004`, or the same body for another registration | 422 `request_id_reused` | nothing changes |
| 6 | Dry run | `007→003` with `?dryRun=true` | 200, `dryRun: true` | nothing changes; no `orsIdAlignments` record; no model records if none before |
| 7 | Errors, all at once | `009→003`, `001→000`, `002→007` | 400, `errors` holds `invalid_ors_id`, `stale_ors_id` (and no partial change) | nothing changes |
| 8 | Taken | `001→002` alone | 409 `ors_id_taken` naming 002 | nothing changes |
| 9 | Case Management down | scenario 1, with a work item id set on an application and management-be stopped | 502 `case_management_update_failed` | nothing changes in legacy or the model; resend once management-be is up gives 200 |

Also: a request without `x-cdp-user-id` is 401 `user_required`; the admin client is 403; with
`DomainModel__DualWrite=false` a real run is 503 `alignment_unavailable` (dry run still works).

Read-only, safe in prod: `ors-id-alignment-check.js` (this folder) lists
registrations with missing, malformed or same-year-duplicated ORS IDs (what the alignment cannot fix
or will warn about).
