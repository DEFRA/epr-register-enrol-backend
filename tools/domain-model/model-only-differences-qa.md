# RA-931 Legacy compared with the model: QA checkable in Mongo

The endpoint only reads, so there is no fixture script: the scenarios below use applications already
in the environment. The unit and integration tests (`ModelComparisonServiceTests`,
`ModelComparisonEndpointTests`) build the NoSource and contradicted SeededFromReEx cases, which TEST
has none of.

Endpoint, as the Admin UI's client (signed): `GET /admin/operator-journey/model-comparisons` with
exactly one of `applicationId`, `registrationNumber`, `accreditationNumber` or `organisationNumber`.

Cross-check, read-only and safe in any environment: put the same application ids into
`model-only-differences-check.js` (this folder) and run it in mongosh. For each application and field
the two must agree on:

| Question | Endpoint field | Script line |
|---|---|---|
| Blank on its own legacy document | `modelOnly[].path` listed at all | `Q1 legacy: blank   model: held` |
| Newest in its registration group | order of `groups[].applications` | `registration group rank N of M` |
| Siblings holding the same value | `modelOnly[].siblings[].value` | `Q2 ... hold the same value ... different ... blank` |
| Version that first set a Registration field | `modelOnly[].registrationHistory.firstSet` | `Q3 first set in registration vN ... by <reason>` |
| An Organisation field's source | `modelOnly[].organisationSource` | `model links: ... organisation source=...` |
| Conflicts naming it | `conflicts[]` | `Q4 migration conflicts naming it: N` |

Neither prints a personal value: the endpoint returns `same`/`differs` for personal fields, and the
script prints held/blank and same/differs only. Not yet run against a database at the time of writing.

| # | Scenario | Expect |
|---|---|---|
| 1 | An application TEST's reconciler log lists as model-only, by `applicationId` | 200; its `modelOnly` lists the same fields and reasons as the log line; the script agrees on every question above |
| 2 | The same application's registration, by `registrationNumber` | 200; one group, the application in it, newest first |
| 3 | Its organisation, by `organisationNumber` | 200; every registration group of the organisation |
| 4 | An identifier that matches nothing | 200 with no groups |
| 5 | No identifier, two identifiers, or `orgId=` | 400 `one_identifier_required` or `unknown_parameter` |
| 6 | Any lookup, then search the response for a contact name or email address shown masked in the Admin UI | not present |
