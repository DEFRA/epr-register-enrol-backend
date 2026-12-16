# Accreditation API: onboarding guide for service clients

A read-only API for services (first consumer: ReEx) that need accreditation data held by the
Operator Backend. Paths live under `/v1`. **The API is provisional**: the spec is still a draft, and
the API may change after ReEx has tried it. The data behind it will also move to a new data model,
which we do not intend to change what the API returns. See the
[versioning and deprecation policy](#versioning-and-deprecation) below.

## Base URLs

| Environment | Base URL |
| --- | --- |
| dev | `https://epr-register-enrol-backend.dev.cdp-int.defra.cloud` |
| test | `https://epr-register-enrol-backend.test.cdp-int.defra.cloud` |
| ext-test | `https://epr-register-enrol-backend.ext-test.cdp-int.defra.cloud` |
| perf-test | `https://epr-register-enrol-backend.perf-test.cdp-int.defra.cloud` |
| prod | `https://epr-register-enrol-backend.prod.cdp-int.defra.cloud` |

## Credentials

Each consumer gets its own **client id** and **secret** per environment. To get them for a new
consumer, ask the Reg-Acc team (see Contact). ReEx's client id is
`epr-ReEx-Client` (case-sensitive, the same in every environment). Secrets are created and
rotated in CDP secrets. Never send a secret over Slack or email. To rotate, we add a `_NEXT`
secret; both work until you have switched, then the old one is removed.

## Signing a request

Send these headers on every request (all are `GET`, except the ORS ID correction below):

| Header | Value |
| --- | --- |
| `x-cdp-client-id` | your client id |
| `x-cdp-auth-timestamp` | current UTC time, `yyyy-MM-ddTHH:mm:ssZ`; must be within 5 minutes of our clock |
| `x-cdp-auth-nonce` | a new random value per request (e.g. 16 random bytes, base64); a nonce can be used once |
| `x-cdp-auth-signature` | base64 of `HMAC-SHA256(secret, payload)` |

The payload is these lines joined by a newline (`\n`), with no trailing newline. The two empty
lines are the user id and user name, which service clients leave empty:

```
v3
{clientId}
(empty)
(empty)
{timestamp}
{nonce}
```

### Worked example (not a real credential)

| | |
| --- | --- |
| client id | `example-client` |
| secret | `example-secret-do-not-use` |
| timestamp | `2027-01-15T10:30:00Z` |
| nonce | `bm9uY2UtZXhhbXBsZS0wMDAx` |
| signature | `mJPc+QOEbTNBzB60Pj2NjSOy8bOYmvoCjCwPQS2CSTk=` |

Shell:

```bash
printf 'v3\n%s\n\n\n%s\n%s' "$CLIENT_ID" "$TS" "$NONCE" | openssl dgst -sha256 -hmac "$SECRET" -binary | base64
```

Node:

```js
import { createHmac } from 'node:crypto'
const payload = ['v3', clientId, '', '', timestamp, nonce].join('\n')
const signature = createHmac('sha256', secret).update(payload).digest('base64')
```

## Retrying a request

Sign every attempt afresh, with a new timestamp and a new nonce. Sending the same signed request
twice is refused as `reused_nonce`.

- Retry a `GET` that fails with a network error, a timeout or a `5xx`, with a growing delay (for
  example 1, 2 then 4 seconds) and a limit of a few attempts.
- Do not retry a `400` or a `404`: the same request gets the same answer.
- On `expired_timestamp`, correct your clock, then sign a new request.
- On a `429` (`rate_limited`), wait for the number of seconds in `Retry-After`, then sign a new
  request. On a `503` (`query_timeout`), retry after a short delay, with a narrower search if you can.
- Keep your call rate sensible, and avoid tight polling loops: each client has a request limit (see
  Endpoints).

## Endpoints

The accreditation routes require a granted (approved) accreditation for the organisation,
registration and year. Accreditations for 2027 onwards are served.

| Route | Returns |
| --- | --- |
| `GET /v1/accreditations?year=2027&organisationNumber=500027&registrationNumber=R27ER5000270036PL&pageNumber=1&limit=20` | a page of accreditations across all organisations (limit max 500, default 20). An exporter's item carries its `overseasSites`, as getting one accreditation does; a reprocessor's has none. `year`, `organisationNumber`, `registrationNumber` and `status` (`approved`, `suspended`, `cancelled` or `withdrawn`) are optional filters that combine with AND. A filter that matches nothing is an empty page, not a 404. Results are ordered by accreditation number |
| `GET /v1/organisations/{organisationNumber}/registrations/{registrationNumber}/accreditations/{year}` | the complete accreditation: status and tonnage band history, signatories and, for an exporter, every accredited overseas site with its interim sites and status history (ordered by `orsId`, not paged). A reprocessor has no `overseasSites` |
| `…/accreditations/{year}/overseas-sites?pageNumber=1&limit=20` | a page of the accredited overseas sites, each with its interim sites (limit max 100) |
| `…/accreditations/{year}/overseas-sites/{orsId}` | one accredited overseas site (`orsId` is three digits, e.g. `001`) |
| `GET /v1/organisations/{organisationNumber}/registrations/{registrationNumber}` | every application for the registration from 2027 on, whatever its status, with every overseas site on it. Needs no granted accreditation |

Notes: the shapes follow the v2 draft spec (`docs/openapi/registration-accreditation-api.v2.yaml`).
`tonnageBand` is the operator's planned band. Signatories are returned only when getting one
accreditation, never in search. Search items carry `statusHistory`, `statusTimeline` and, for exporters, `overseasSites`, but not the
accreditation's tonnage band history. BES evidence is not served. The
[Response reference](#response-reference) and [Common questions](#common-questions) below give the fields and rules, including which overseas
sites and interim sites are returned.

### Reading every record (`/v2` fetch)

If you read everything, rather than page through results for a person, use this route. `/v1` is
unchanged, so switch when you are ready.

| Route | Returns |
| --- | --- |
| `GET /v2/accreditations/fetch?page[size]=500` | every accreditation, in batches. The records are the same as `/v1` search items |

```json
{
  "data": [{ "accreditationNumber": "A27EX9900010002PA", "accreditationYear": 2027 }],
  "links": {
    "self": "/v2/accreditations/fetch?page[size]=500",
    "next": "/v2/accreditations/fetch?page[size]=500&page[after]=<cursor>"
  },
  "meta": { "page": { "size": 500 } }
}
```

- The record in this example is shortened.
- Request the first batch, then request `links.next` as given until it is `null`. Sign each request
  as usual. A batch can hold fewer records than you asked for, even none, so only a `null` `next` means the end.
- `page[size]` is 1 to 500, default 20. A larger value is a `400`.
- It takes `filter[accreditationYear]`, `filter[organisationNumber]`,
  `filter[registrationNumber]` and `filter[latestStatus.status]` (comma-separated, matches any).
  They combine with AND. `next` carries them for you.
- Records come in a fixed order. There is no sort and there are no totals.
- Any other query parameter, including the `/v1` names such as `year` and `limit`, is a `400`.
- The cursor is opaque. If a request is answered `invalid_cursor`, start again from the first batch. It is signed with your secret, so it
  also stops working once the secret that signed it is withdrawn.
- Each record is returned at most once. A walk is not a snapshot: an accreditation granted while you
  are walking may only appear in your next walk.

## Correcting ORS IDs (RA-867)

One write is open to your client: correcting a registration's ORS IDs once regulators have approved
the corrections, from your Admin UI. The full contract is in `docs/openapi/admin-api.yaml`
(`alignRegistrationOrsIds`).

```
PUT /admin/registrations/{registrationNumber}/overseas-sites/ors-ids[?dryRun=true]
{ "requestId": "<a new UUID per submission>", "reason": "Admin data correction",
  "pairs": [ { "from": "007", "to": "003" }, { "from": "005", "to": null } ] }
```

- **Sign it for the user.** Send `x-cdp-user-id` (and `x-cdp-user-name`) for the Re/Ex admin user, and
  put them in the payload in place of the two empty lines. A request with no user is `401`
  `user_required`.
- **A pair names an ORS by the ID it holds now** and applies to every year. A blank `to` gives it a
  new ID. Use `dryRun=true` first to see the result; nothing is written or sent.
- **Withdrawn and rejected applications do not count.** They cannot make an ID `ambiguous_ors_id`, and
  the answer leaves them out. A pair cannot name an ORS that only they hold: the answer is `409`
  `stale_ors_id`. An ID that only they hold is still taken, so giving it to another ORS is `409`
  `ors_id_taken`.
- **All or nothing.** Every problem comes back in one `errors` array and nothing changes. A `502`
  `case_management_update_failed` also changed nothing.
- **Closed change requests follow their ORS.** A granted, refused or withdrawn in-year change request
  holding a corrected ID gets the new ID too, as its Case Management work item does; a new ORS still in
  flight is pending and is neither changed nor sent.
- **Resend with the same `requestId`** after a timeout, a network error, a `502` or a `409`
  `concurrent_change`, signing it afresh. A request already applied answers with its original result
  and `changed: false`; the same `requestId` with a different body is `422` `request_id_reused`.

## Response reference

Lists are wrapped in a page: `pageNumber`, `limit`, `totalItems` and `items`. Fields with no value
are left out. The order of fields is not significant. **Ignore fields you do not know.**

### Accreditation (search items, and the base of the detail response)

Search items also carry `statusHistory`, `statusTimeline` and, for an exporter, `overseasSites`: see the table below.

| Field | Meaning |
| --- | --- |
| `organisationNumber` | the numeric organisation number |
| `registrationNumber` | the registration's number, for example `R26EX9900010002PA` |
| `accreditationNumber` | for example `A27EX9900010002PA` |
| `accreditationYear` | the scheme year, 2027 or later |
| `material` | `Steel`, `Wood`, `Aluminium`, `Fibre`, `Glass`, `Paper` or `Plastic` |
| `glassRecyclingProcess` | glass only: `glass_re_melt` or `glass_other` |
| `wasteProcessingType` | `reprocessor` or `exporter` |
| `latestStatus` | the latest entry of `statusHistory`, in the same shape (`status`, `effectiveFromDate`, `effectiveToDate`, `recordedAt`). It can be in the future: see below |
| `tonnageBand` | `up_to_500`, `up_to_5000`, `up_to_10000` or `over_10000` |
| `statusHistory` | every status change, oldest first: `status`, `effectiveFromDate`, `effectiveToDate`, `recordedAt`. The same as in the detail response |
| `statusTimeline` | the status history as periods that don't overlap, so each date has one status: `status`, `effectiveFromDate`, `effectiveToDate` (`null` on the last only). Use it for the status on a date. The same as in the detail response |
| `overseasSites` | **exporters only**: the accredited overseas sites, in the same shape and order (by `orsId`) as getting one accreditation. `[]` when none are selected; left out for a reprocessor |

### Accreditation detail: extra fields

| Field | Meaning |
| --- | --- |
| `tonnageBandHistory` | the band over time, oldest first: `tonnageBand`, `recordedAt` (when the band took effect). The first entry is the band the accreditation was approved on, recorded at the approval; an in-year tonnage band upgrade adds the new band, recorded at the upgrade's approval date (00:00 UTC on that UK date). The last entry is the current `tonnageBand` |
| `signatories` | the PRN signatories: `fullName`, `email` |
| `overseasSites` | **exporters only**: the accredited overseas sites, ordered by `orsId` (see below) |

An overseas site has `siteId`, `orsId`, `siteName`, `formattedAddress`, `address`, `contact`,
`operationCodes`, `isEu`, `isOecd`, `latestStatus`, `statusHistory`, `statusTimeline` and `interimSites`. An
interim site has `siteId`, `siteNumber`, `siteName`, `address`, `contact`, `operationCodes`,
`createdAt`, `latestStatus`, `statusHistory` and `statusTimeline`.

An interim site's status is `approved` from when its overseas site was approved, and `withdrawn` from
when it was withdrawn. Withdrawn interim sites are always returned: read `latestStatus` to tell
them from current ones. A withdrawn interim site that is restored is the same interim site, so its
history reads approved, withdrawn, approved. A new interim site added in place of a withdrawn one is a
separate interim site, with its own history. The dates follow the rules in "Status and dates" below.

`siteId` identifies a site within its accreditation. It is unique there, across overseas and interim
sites, and is never reused after a site is removed. It is not unique across accreditations, so
identify a site by organisation, registration, year and `siteId` together. It is not a database id.

**Personal data.** `signatories` hold a person's name and email, and every `contact` a name, email
and phone number. Treat them as personal data.

### Registration

| Field | Meaning |
| --- | --- |
| `organisationNumber` | the numeric organisation number |
| `registrationNumber` | the registration's number |
| `applications` | every application for the registration from 2027 on, whatever its status, ordered by year. A year can hold more than one application, such as a rejected one and its resubmission |
| `applications[].year` | the scheme year the application is for |
| `applications[].applicationReference` | the application's case reference, present once the application is submitted. It tells apart two applications in the same year |
| `applications[].applicationStatus` | for example `Saved`, `Submitted`, `Approved` or `Rejected` |
| `applications[].createdAt` | when the application was started, as a UTC time. Starting an application copies the operator's previous accreditation from ReEx, overseas sites included, so this is also when its overseas sites were copied |
| `applications[].accreditationNumber` | present once the application holds one |
| `applications[].overseasSites` | every overseas site on the application, selected or not, ordered by `orsId` with unnumbered sites first. Empty for a reprocessor. Not paged |
| `applications[].overseasSites[].orsId` | always present, and `null` until one is issued |
| `applications[].overseasSites[].selected` | whether the site is selected on the application. On an application not yet approved, a selected site is not yet accredited |

A site on a registration also has `siteId`, `siteName`, `formattedAddress`, `address` and
`coordinates`. `siteId` identifies the site within its application.

### Status and dates

- `latestStatus` is the latest entry of the record's `statusHistory`: the latest
  `effectiveFromDate`, and the later `recordedAt` where two share one. It is the same entry as in the
  history, so its dates always match. Today every accreditation has the one status `approved`. The
  API is built to carry `suspended`, `cancelled` and `withdrawn`, which will appear when case
  management can send them. Overseas sites use the same list of statuses. **Handle a status value
  you do not know.** The same goes for `tonnageBand`.
- `latestStatus` can be in the future. A 2027 accreditation approved in November 2026 has a
  `latestStatus` of `approved` with an `effectiveFromDate` of `2027-01-01`: it has been granted, but
  the status does not apply until that date. **Use the effective dates to tell whether it is in
  effect today.** For the status on a given day, use `statusTimeline` (see "Was this accreditation
  approved on date X?").
- `effectiveFromDate` is the first day a status applies, and `effectiveToDate` the last. Both are UK
  calendar dates (`yyyy-MM-dd`, Europe/London). `effectiveFromDate` is the later of 1 January of the
  accreditation year and the UK date the change was recorded, so a status recorded before the year
  starts with the year, and one recorded during the year starts on the day it was recorded. The
  exception is an accreditation the regulator approved with a valid from date: its `approved` entry
  starts on that date (never before 1 January of the year), which can be earlier than `recordedAt`, and
  no later entry starts before it. It may be
  in the future. `effectiveToDate` is the day before the next entry's `effectiveFromDate`, and is
  `null` on the latest entry. Where two entries have the same `effectiveFromDate`, the one with the
  later `recordedAt` takes precedence, and the earlier one ends on that same date
  (`effectiveToDate` equals `effectiveFromDate`). If they also share a `recordedAt` (an interim site
  withdrawn before its overseas site was approved has both entries at the approval), the entry later
  in the array takes precedence. `recordedAt` and `createdAt` are UTC times.
- Until effective-dated history is recorded, each history has one `approved` entry. For an
  accreditation approved before that, its date is when case management last changed it, or the last
  edit, so treat an older approval date as approximate.

### Example: an exporter's accreditation

`GET /v1/organisations/990001/registrations/R26EX9900010002PA/accreditations/2027`, shown
grouped for reading:

```json
{
  "organisationNumber": 990001,
  "registrationNumber": "R26EX9900010002PA",
  "accreditationNumber": "A27EX9900010002PA",
  "accreditationYear": 2027,
  "material": "Paper",
  "wasteProcessingType": "exporter",
  "latestStatus": { "status": "approved", "effectiveFromDate": "2027-01-01", "effectiveToDate": null, "recordedAt": "2026-10-01T00:00:00Z" },
  "tonnageBand": "up_to_5000",
  "statusHistory": [
    { "status": "approved", "effectiveFromDate": "2027-01-01", "effectiveToDate": null, "recordedAt": "2026-10-01T00:00:00Z" }
  ],
  "statusTimeline": [
    { "status": "approved", "effectiveFromDate": "2027-01-01", "effectiveToDate": null }
  ],
  "tonnageBandHistory": [
    { "tonnageBand": "up_to_5000", "recordedAt": "2026-10-01T00:00:00Z" }
  ],
  "signatories": [
    { "fullName": "Test Data Authoriser", "email": "test.authoriser@example.com" }
  ],
  "overseasSites": [
    {
      "siteId": 99000101,
      "orsId": "001",
      "siteName": "Test Data Overseas Site 001",
      "formattedAddress": "1 Hafenstrasse, Hamburg, Germany",
      "address": { "line1": "1 Hafenstrasse", "town": "Hamburg", "country": "Germany" },
      "contact": {
        "fullName": "Test Data Site Contact",
        "email": "test.site@example.com",
        "phone": "+49 40 000000"
      },
      "operationCodes": ["R3"],
      "isEu": true,
      "isOecd": true,
      "latestStatus": { "status": "approved", "effectiveFromDate": "2027-01-01", "effectiveToDate": null, "recordedAt": "2026-10-01T00:00:00Z" },
      "statusHistory": [
        { "status": "approved", "effectiveFromDate": "2027-01-01", "effectiveToDate": null, "recordedAt": "2026-10-01T00:00:00Z" }
      ],
      "statusTimeline": [
        { "status": "approved", "effectiveFromDate": "2027-01-01", "effectiveToDate": null }
      ],
      "interimSites": [
        {
          "siteId": 990001011,
          "siteNumber": "TD-990001-001-1",
          "siteName": "Test Data Interim Site 001-1",
          "address": {
            "line1": "1 Tussenstraat",
            "town": "Rotterdam",
            "country": "Netherlands",
            "postcode": "3011 AA"
          },
          "contact": {
            "fullName": "Test Data Interim Contact",
            "email": "test.interim@example.com",
            "phone": "+31 10 000 0000"
          },
          "operationCodes": ["R12"],
          "createdAt": "2026-10-01T00:00:00Z",
          "latestStatus": { "status": "approved", "effectiveFromDate": "2027-01-01", "effectiveToDate": null, "recordedAt": "2026-10-01T00:00:00Z" },
          "statusHistory": [
            { "status": "approved", "effectiveFromDate": "2027-01-01", "effectiveToDate": null, "recordedAt": "2026-10-01T00:00:00Z" }
          ],
          "statusTimeline": [
            { "status": "approved", "effectiveFromDate": "2027-01-01", "effectiveToDate": null }
          ]
        }
      ]
    }
  ]
}
```

A reprocessor's detail is the same without `overseasSites`
(`GET /v1/organisations/990003/registrations/R26ER9900030000PL/accreditations/2027`).

## Common questions

### Was this accreditation approved on date X?

1. Take the accreditation from a search result, or fetch it (the detail route above). Both have its
   `statusTimeline`.
2. Read `statusTimeline`. Its periods don't overlap, and are ordered by `effectiveFromDate`.
3. The answer is the `status` of the period where `effectiveFromDate` is on or before X and
   `effectiveToDate` is `null` or on or after X.
4. If X is before the first period, there is no status on X: treat `null` as "not yet effective on
   X". `latestStatus` is still set: it is the latest, not necessarily the one in effect on X.

```js
// timeline: the accreditation's statusTimeline. date: 'yyyy-MM-dd', a UK calendar date.
// ISO dates compare correctly as strings. Returns null if the date is before the first period.
function statusOn(timeline, date) {
  const period = timeline.find(
    (p) => p.effectiveFromDate <= date && (p.effectiveToDate === null || date <= p.effectiveToDate)
  )
  return period ? period.status : null
}
```

For the exporter above, whose timeline is one `approved` period effective from `2027-01-01`:
`statusOn(timeline, '2027-03-01')` is `approved`, and `statusOn(timeline, '2026-12-31')` is `null`.
To compare an instant (a UTC time), convert it to the UK calendar date first.

### What accreditations does an organisation hold?

`GET /v1/accreditations?organisationNumber=990006` returns one item per accreditation, here two
for one registration:

```json
{
  "pageNumber": 1,
  "limit": 20,
  "totalItems": 2,
  "items": [
    {
      "organisationNumber": 990006,
      "registrationNumber": "R26ER9900060000AL",
      "accreditationNumber": "A27ER9900060000AL",
      "accreditationYear": 2027,
      "material": "Aluminium",
      "wasteProcessingType": "reprocessor",
      "latestStatus": { "status": "approved", "effectiveFromDate": "2027-01-01", "effectiveToDate": null, "recordedAt": "2026-10-01T00:00:00Z" },
      "tonnageBand": "up_to_5000",
      "statusHistory": [
        { "status": "approved", "effectiveFromDate": "2027-01-01", "effectiveToDate": null, "recordedAt": "2026-10-01T00:00:00Z" }
      ],
      "statusTimeline": [
        { "status": "approved", "effectiveFromDate": "2027-01-01", "effectiveToDate": null }
      ]
    },
    {
      "organisationNumber": 990006,
      "registrationNumber": "R26ER9900060000AL",
      "accreditationNumber": "A28ER9900060000AL",
      "accreditationYear": 2028,
      "material": "Aluminium",
      "wasteProcessingType": "reprocessor",
      "latestStatus": { "status": "approved", "effectiveFromDate": "2028-01-01", "effectiveToDate": null, "recordedAt": "2026-10-01T00:00:00Z" },
      "tonnageBand": "up_to_5000",
      "statusHistory": [
        { "status": "approved", "effectiveFromDate": "2028-01-01", "effectiveToDate": null, "recordedAt": "2026-10-01T00:00:00Z" }
      ],
      "statusTimeline": [
        { "status": "approved", "effectiveFromDate": "2028-01-01", "effectiveToDate": null }
      ]
    }
  ]
}
```

Add `year=2028` to narrow it, or `registrationNumber=R26ER9900060000AL` to see one registration
across years. The filters combine. An organisation, registration or year with nothing in the data
gives an **empty page** (`totalItems: 0`), not a `404`. A `404` comes only from the detail and site
routes.

### How do I read every accreditation?

Use [`/v2` fetch](#reading-every-record-v2-fetch). On `/v1`, request pages with `pageNumber=1,2,3…` and `limit=500`, the largest allowed, until you have
`totalItems` items. Results are ordered by accreditation number, so the order is stable between pages.
A page of 500 can be several megabytes and takes longer than a small one, so allow for that in your
timeout. If a request is answered `503` (`query_timeout`), use a smaller `limit`.

### Which overseas sites are accredited for a registration?

For an exporter, `overseasSites` on each search item and in the detail response lists them. Use the site routes to page
them or to fetch one by `orsId`. Only sites included in the accreditation are returned: a site the
organisation registered but did not accredit is a `404`. Withdrawn interim sites are included: see
their `latestStatus`.

For the sites on applications not yet granted, with their ORS ids, get the registration.

### Is a registration or accreditation I cannot find really missing?

A `404` with the code `accreditation_not_found` means there is no **granted** accreditation for
that organisation, registration and year. That covers an accreditation that is still an
application, one approved before 2027, and one that does not exist. The test data has an example of
each.

Only accreditation years from 2027 are served. A search for an earlier year (`year=2026`) is an
empty page, even if one was granted, and getting one for an earlier year is a `404`
(`accreditation_not_found`). Only `approved` accreditations are served today, so a search with
`status=suspended`, `status=cancelled` or `status=withdrawn` is valid and finds none.

**Limits.** Each client may make 600 requests a minute; past that, a request is answered `429`
(`rate_limited`) with a `Retry-After` in seconds. A query the database stops for taking too long is
answered `503` (`query_timeout`). Searching by `organisationNumber` is fast; a search across all
organisations takes longer as the data grows, so narrow it when you can.

## Errors

Errors are `application/problem+json` with `status`, `detail`, a stable `code` and a `traceId`
(quote it when asking for support).

| Status | `code` | Meaning |
| --- | --- | --- |
| 401 | `missing_header` | a required header is missing |
| 401 | `unknown_client` | client id not recognised |
| 401 | `invalid_timestamp` | timestamp not in the required format |
| 401 | `expired_timestamp` | timestamp more than 5 minutes from our clock |
| 401 | `invalid_signature` | wrong secret, or payload signed differently |
| 401 | `reused_nonce` | this nonce was already used |
| 403 | `forbidden` | the client is known but not allowed to make this request |
| 404 | `accreditation_not_found` | no granted accreditation for that organisation, registration and year |
| 404 | `overseas_site_not_found` | no such overseas site on the accreditation |
| 404 | `registration_not_found` | no application from 2027 on for that organisation and registration |
| 404 | `not_found` | no such route |
| 400 | `invalid_organisation_number`, `invalid_registration_number`, `invalid_year`, `invalid_ors_id`, `invalid_paging`, `invalid_status` | bad input |
| 405 | `method_not_allowed` | any method other than GET (the ORS ID alignment, under `/admin`, takes PUT) |
| 400 | `invalid_request_id`, `reason_required`, `reason_too_long`, `pairs_required`, `from_required`, `invalid_ors_id` | bad input to the ORS ID alignment (`errors[]` shape, below) |
| 401 | `user_required` | the ORS ID alignment needs `x-cdp-user-id` |
| 409 | `stale_ors_id`, `ambiguous_ors_id`, `duplicate_ors_id`, `ors_id_taken`, `concurrent_change`, `registration_ambiguous`, `registration_id_missing`, `model_out_of_step` | the ORS ID alignment cannot be applied: nothing changed |
| 422 | `duplicate_from`, `request_id_reused`, `ors_id_capacity_exceeded` | the ORS ID alignment was refused: nothing changed |
| 502 | `case_management_update_failed` | Case Management could not be updated, so nothing changed: send the same request again |
| 503 | `alignment_unavailable` | ORS IDs cannot be corrected at the moment |
| 400 | `unknown_parameter`, `repeated_parameter`, `sort_not_supported`, `invalid_cursor` | `/v2` fetch only: see [Reading every record](#reading-every-record-v2-fetch) |
| 429 | `rate_limited` | too many requests: wait for the `Retry-After` seconds |
| 503 | `query_timeout` | the database stopped a query for taking too long: retry, with a narrower search if you can |

The ORS ID alignment's own errors (the rows marked above) come as `errors[]`, a list of
`{ code, detail, orsIds }` under one `title`, so every problem is returned at once; a signing failure on
that route is the single-`code` problem above. An unknown route (404 `not_found`) or a method the route
does not take (405: anything but GET, or PUT on the ORS ID alignment) is answered before authentication, because it reveals nothing beyond the published API. Every route that returns
data checks the signature first.

401 troubleshooting: check clock skew first, then that the payload has exactly two empty lines
and no trailing newline, then that you use the secret for this client and environment.

## Versioning and deprecation

The version is in the path. The `/v2` fetch route is served alongside `/v1`, which is unchanged.

**Provisional for now.** The spec is a draft (`0.2.0-draft`). Until ReEx has consumed the API and
we have settled its shape with them, we may make breaking changes to `/v1`, including to the fields
and routes in this guide. We will tell you about any such change before it is released, in the
places listed under "How you will hear about changes" below. When the shape is settled, this
section will say so, and the rules below will apply.

**Changes we can make to `/v1` at any time, without a new version:**

- new fields in a response
- new optional query parameters
- new routes
- new values of `status` and `tonnageBand`
- fixing a response that did not match this guide

This is why your client must ignore fields it does not know and handle values it does not know.

**Breaking changes**, once the shape is settled, are not made in `/v1`. These are removing or renaming a field, changing its
type or meaning, removing a route, and rejecting input that was accepted before. They arrive as a
new version, served alongside the old one. We do not switch a version off without telling you
first, and the notice period is agreed with each consumer.

**How you will hear about changes:** the "What's new" section below, and the Slack channel in
Contact. Contact the Reg-Acc team if a change would be a problem for you.

## What's new

- `PUT /admin/registrations/{registrationNumber}/overseas-sites/ors-ids` corrects a registration's ORS
  IDs for a Re/Ex admin user (RA-867). It is the one write open to your client. See "Correcting ORS IDs".
- A new `/v2` fetch route for reading every accreditation by cursor, with JSON:API-style `filter` and `page` parameters. See
  [Reading every record](#reading-every-record-v2-fetch). `/v1` is unchanged.
- Each application on `GET /v1/organisations/{organisationNumber}/registrations/{registrationNumber}`
  now has `createdAt`, the UTC time the application was started. That is when its overseas sites
  were copied from ReEx. If your client rejects fields it does not know, allow `createdAt` on a
  registration's applications.
- Each item in `GET /v1/accreditations` now has the accreditation's `statusHistory`, the same as
  getting that accreditation, so you no longer need a call per accreditation for its status changes.
  If your client rejects fields it does not know, allow `statusHistory` on search items.
- An overseas reprocessing site can now be withdrawn from an accreditation, from an effective date the
  caseworker enters. After that it is no longer in the accreditation's `overseasSites` (search items,
  the accreditation and the overseas sites route), and its interim sites are withdrawn. **Breaking for
  clients that** assume a site, once listed, stays listed: remove or end-date it when it stops appearing.
- Each item in `GET /v1/accreditations` now has the accreditation's `statusTimeline`, the same as
  getting that accreditation, so you can find its status on a date without a call per accreditation.
  If your client rejects fields it does not know, allow `statusTimeline` on search items.
- `GET /v1/accreditations` now takes a `limit` of up to 500 (it was 100), so reading every
  accreditation needs fewer requests. The default is still 20, and the overseas sites route still
  takes up to 100.
- Every `statusHistory` (accreditation, overseas site and interim site) now has a `statusTimeline`
  beside it: the history as periods that don't overlap, so each date has exactly one status, and where
  entries start on the same date the one recorded later wins. Use it for the status on a date. If your
  client rejects fields it does not know, allow `statusTimeline`. `statusHistory` and `latestStatus`
  are unchanged.
- `GET /v1/organisations/{organisationNumber}/registrations/{registrationNumber}` returns every
  application for a registration from 2027 on, whatever its status, with its case reference and
  every overseas site on it, its `orsId` and whether it is `selected`. It needs no granted
  accreditation. A registration with no application from 2027 on is a `404` with
  `registration_not_found`.
- Each interim site has `statusHistory` and `latestStatus`, in the same shape as an accreditation's
  and an overseas site's. It is `approved` from when its overseas site was approved and `withdrawn`
  from when it was withdrawn. Withdrawn interim sites are always returned, so `removedAt` and the
  `includeWithdrawn` query parameter are removed (a request that still sends `includeWithdrawn` is
  answered as if it did not, and is no longer a `400`). **Breaking for clients that read `removedAt`
  or send `includeWithdrawn`.**
- `status` (a string) on an accreditation, in search results, and on each overseas site is replaced
  by `latestStatus`: the latest entry of that record's `statusHistory`, in the same shape
  (`status`, `effectiveFromDate`, `effectiveToDate`, `recordedAt`). It always matches the history,
  and it can be in the future, so use its effective dates to tell whether it is in effect.
  **Breaking for clients that read `status`.**
- Each `statusHistory` entry now has `effectiveFromDate` and `effectiveToDate` (replacing
  `effectiveDate`), so you can see the period a status applies. `effectiveFromDate` is the later
  of 1 January of the accreditation year and the UK date the change was recorded;
  `effectiveToDate` is the day before the next entry starts, and `null` on the latest. Where two
  entries start on the same date, the one recorded later takes precedence. `withdrawn` is a new
  status value, and an overseas site's `validFrom` is removed. **Breaking for clients that read
  `effectiveDate` or `validFrom`.**
- `GET /v1/accreditations` can be filtered by `status`. Only `approved` is served today, so
  `suspended`, `cancelled` and `withdrawn` return an empty page until they can be sent. Results are in a stable
  order (accreditation number), and the search is indexed.
- A request limit for each client (`429`, `rate_limited`, with `Retry-After`) and a time limit on
  queries (`503`, `query_timeout`).
- Every error from `/v1`, including an unknown route (`404`, `not_found`) and a method other than
  GET (`405`, `method_not_allowed`; the ORS ID alignment takes PUT), is `application/problem+json` with a `code` and a `traceId`.
- A search for a year before 2027 is an empty page, and getting one is a `404`. This is now
  documented.

- `GET /v1/accreditations` can be filtered by `organisationNumber` and `registrationNumber` as well
  as `year`. The filters combine with AND.
- Getting an accreditation now returns the complete accreditation: an exporter's accredited
  overseas sites, with their interim sites and status history, are in the same response under
  `overseasSites`, so one request is enough. The separate overseas-site routes are unchanged.
- Each exporter item in `GET /v1/accreditations` now carries `overseasSites`, the same sites, order
  and fields (with interim sites and status histories) as getting one accreditation. An exporter with
  no selected sites has `[]`; a reprocessor item has no `overseasSites`. Paging through search once
  therefore gives every accreditation with its sites, with no extra call per accreditation. Pages
  can be larger, so use a smaller `limit` if you hit `503` (`query_timeout`).
- A record that cannot be addressed by its organisation, registration and accreditation numbers is
  left out of the response and logged by us, so one bad record does not fail a page.

Existing calls keep working. If your client rejects fields it does not know, allow `overseasSites`
on the accreditation and on search items.

## Test data

The same nine fixed records exist in dev, test and ext-test. They are test data, owned by us,
and are put back to this state whenever the service starts. Do not rely on them in prod.

| Organisation | Registration | Accreditation | Year | What it is |
| --- | --- | --- | --- | --- |
| `990001` | `R26EX9900010002PA` | `A27EX9900010002PA` | 2027 | exporter, paper, 1 overseas site (`001`) with 1 interim site |
| `990002` | `R26EX9900020002FB` | `A27EX9900020002FB` | 2027 | exporter, fibre, 10 overseas sites (`001` to `010`) each with 2 interim sites |
| `990003` | `R26ER9900030000PL` | `A27ER9900030000PL` | 2027 | reprocessor, plastic |
| `990004` | `R26ER9900040000ST` | `A27ER9900040000ST` | 2027 | reprocessor, steel (the metal example) |
| `990005` | `R26EX9900050002WD` | `A27EX9900050002WD` | 2027 | exporter, wood, 3 registered overseas sites of which only `001` and `002` are accredited, and a withdrawn interim site on `001`. `003` is a 404 on the accreditation routes, and getting the registration shows it with `selected` false |
| `990006` | `R26ER9900060000AL` | `A27ER9900060000AL` and `A28ER9900060000AL` | 2027 and 2028 | reprocessor, aluminium, one registration accredited in two years. Search by `registrationNumber` or `organisationNumber` returns both |
| `990007` | `R26ER9900070000PL` | none | 2027 | an application that was submitted but never granted. The accreditation routes do not serve it: a lookup is a 404 and a search finds nothing. Getting the registration returns the application as `Submitted` |
| `990008` | `R26ER9900080000ST` | `A26ER9900080000ST` | 2026 | approved, but before 2027, so no route serves it: a lookup and getting the registration are both a 404 |

For example: `GET /v1/organisations/990002/registrations/R26EX9900020002FB/accreditations/2027/overseas-sites`.

For a `404` example, use any registration number that does not exist, for example
`NO-SUCH-REGISTRATION`.

## Contact

The Reg-Acc team owns this API. Ask them for access (a client id and secret), for help, and to report
a problem. The Slack channel for questions from API clients is **#ws1-ws2-ws3-joint-project**.

When you report a problem, include the `traceId` from the error response, the environment, the
request path and the time of the request (UTC).

## Consumer tests

`consumer-tests/` calls a deployed environment from outside the service using your own
credentials; see its README.
