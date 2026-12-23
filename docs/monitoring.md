# Monitoring

Two areas are monitored from this service's logs: the accreditation API for service clients
([RA-651](#what-the-service-logs), most of this page) and card payments through GOV.UK Pay
([RA-844](#card-payments-ra-844), at the end). What CDP keeps from a log line, and how to build
dashboards and alerts in CDP, apply to both.

RA-651. How to see, per consumer, how the accreditation API for service clients (ReEx and others)
is behaving, and what to alert on. Production is watched through logs and Grafana alerts, so
everything here comes from log lines. Nothing is exported as a metric.

Dashboards and alert rules are created in Grafana, not in this repo. This page is the definition to
build them from.

## What CDP keeps from a log line

CDP does not index every field the service logs. It keeps a fixed, trimmed set of ECS fields
(see the CDP "Logging" guide); anything else, including our own structured values such as
`ClientName`, is **dropped** before it reaches OpenSearch. The values we log as `labels.*` and
`metadata.*` therefore **cannot be queried**. Only the fields below can, plus the rendered
`message` text, which is always indexed.

Checked against a real export of the access log from dev (the fields in the first column are what
is actually there).

| Field | Holds | Notes |
| --- | --- | --- |
| `log.logger` | the logger name | filter by it to pick an event |
| `log.level` | the level, in lower case | `info` is confirmed in dev; check the exact value for warnings and errors in Explore (probably `warn` and `error`) |
| `message` | the rendered log line | searchable as text |
| `user.id` | the client id, for example `epr-ReEx-Client` | **the way to split by consumer** |
| `http.response.status_code` | the response status, a number | reliable on the access log line only |
| `http.request.method`, `url.path` | the request | `url.path` contains the organisation and registration numbers |
| `event.duration` | the time taken, in **nanoseconds**, a number | on the access log line once RA-651 is deployed (see below) |
| `service.version`, `trace.id`, `span.id`, `container_name` | the build and the trace | |

Not available, so do not build on them: `labels.*`, `metadata.*`, `ClientName`, `Route`, a duration
or status field of our own. The client name is also partly masked in the message text.

## What the service logs

| Event | `log.logger` | Level | What to filter on |
| --- | --- | --- | --- |
| One line per authenticated service client request | `EprRegisterEnrolBackend.ServiceClientAccess` | info | `user.id`, `http.response.status_code`, `event.duration`; message `Service client request: clientId=... route=... status=200 durationMs=4` |
| A request refused at authentication | `EprRegisterEnrolBackend.Auth.ServiceClientAuthenticationHandler` | warning | message starts `Service client auth failed:` and carries the code and the claimed `clientId=`. It has **no** `user.id` (the caller is not authenticated) and its status field is not reliable |
| A record dropped from a response | `EprRegisterEnrolBackend.AccreditationApi` | warning | message starts `Dropped a malformed accreditation from the response:` with the application id and the reason |
| The unservable-records check found records | `EprRegisterEnrolBackend.AccreditationApi.UnservableAccreditationCheckService` | **error** | message `Approved accreditations the accreditation API cannot serve: noOrganisationNumber=N noRegistrationNumber=N noAccreditationNumber=N fromYear=2027` |
| The check found nothing | same | info | message `Every approved accreditation from 2027 can be served...` |
| The check itself failed (for example the database was unreachable) | same | warning | message starts `Checking for approved accreditations the accreditation API cannot serve failed`. This is **not** a data problem, and the next run retries, so keep it out of the "cannot serve" alert; it shares the logger and the words "cannot serve" with the error line |
| A CDP Uploader scan callback for a `fileUploadId` with no pending-upload record | `EprRegisterEnrolBackend.CdpUploader.Services.PendingUploadService` | **error** | message starts `Upload <fileUploadId> completion rejected: no pending upload record`. The record expired (24 hours after the upload started) or the call was not a real CDP callback; nothing is stored and the callback gets a 404. CDP Uploader retries a non-2xx callback, so one expired upload can log this repeatedly; the existing `5xx and Errors` alert reports it |
| Case Management pushed "approved" for an application that holds no accreditation number (RA-927) | `AccreditationApplicationEndpoints` | **error** | message starts `StatusChangedFromCaseManagement: approved push refused, rule AccreditationNumberMissing` and carries `workItemId=`, `applicationId=` and `correlationId=`. Nothing is written and Case Management gets a 409 with `rule` `AccreditationNumberMissing`. At error, not warning, because Case Management numbers an application before approving it, so the two services disagree and it needs investigating; the existing `5xx and Errors` alert reports it |
| Log lines dropped because the log queue was full or closed (see the README's Logging section) | `EprRegisterEnrolBackend.Utils.Logging.BurstSmoothingSink` | **error** | message starts `Dropped` and gives the count; at error so the existing `5xx and Errors` alert reports it. Counts and dashboards built from log lines undercount by that many |

Auth failure codes: `missing_header`, `invalid_signature`, `expired_timestamp`, `reused_nonce` and
the others in `docs/reex-api-onboarding.md`. They appear in the message text.

A request refused at authentication has no access log line (the access log runs after
authentication), so auth failures and requests are counted from different events.

### Latency: `event.duration`

The access log line writes the time taken as a property named `ElapsedMilliseconds`. The ECS log
formatter turns exactly that name into `event.duration`, in nanoseconds, which is a field CDP
keeps. Any other name would be dropped. A test (`AccessLogEcsMappingTests`) pins the name, so
renaming it fails a build instead of silently emptying a latency panel.

Lines logged before this change is deployed have the duration only inside the message text
(`durationMs=4`), so they cannot be charted. The latency panels fill in from the first request
after the deploy. In Grafana set the unit to nanoseconds (or convert: 2 seconds is 2,000,000,000).

## The check for records the API cannot serve

A granted application with no organisation, registration or accreditation number is left out of
every response by the query, with no line per request, so a consumer would just never see it. The
`UnservableAccreditationCheckService` counts them, by reason, 30 seconds after start-up and then
once a day, and logs the counts only, never anything about an application.

- Any finding is logged at **error**, so the existing `5xx and Errors` alert reports it with no new
  rule. A repeat of the same finding each day is intended: the data is still wrong.
- The counts are in the message text. An application missing two numbers is counted under both.
- It runs on every instance, so expect one Error line per instance per run.
- If the count cannot run (for example the database is unreachable) it logs a **warning**, not the
  error, so that does not read as a data problem. A setting out of range is replaced by its default
  with a warning, and never stops the host.
- Settings, under `AccreditationApiMonitoring` (the defaults are in `appsettings.json`; to switch the
  check off set the environment variable `AccreditationApiMonitoring__Enabled=false`): `Enabled` (default `true`), `InitialDelay`
  (default 30 seconds) and `Interval` (default 1 day). A failure to count is a warning, not an
  error, and the next run retries.
- A clean environment has no start-up error (see RA-733).

To act on an alert: the counts say how many and why. Find the applications in Mongo (approved,
year from 2027, missing the named reference) and fix the data, or tell the owner of the process that
produced them.

## Building it in CDP

Follows the CDP monitoring guide
(`portal.cdp-int.defra.cloud/documentation/how-to/monitoring.md`). Everything is built once, in the
**dev** Grafana, and promoted to the other environments from the Portal.

- **Dashboards.** In the playground folder `Playground/epr-register-enrol-backend-monitoring`, choose
  New, then New Dashboard, then Add visualization, and pick the OpenSearch datasource. Name it
  `epr-register-enrol-backend (custom)`: a dashboard that does not follow the `service-name (custom)`
  convention is not promoted to the other environments, and the name must be no longer than 255
  characters. Promote it with the Promote button in the Portal, under the service's Diagnostics tab.
- **Alerts.** In `metrics.dev.cdp-int.defra.cloud/alerting/list`, choose New alert rule and the
  OpenSearch datasource. Save it in the same playground folder with the evaluation group
  `epr-register-enrol-backend-advanced-alerts`, which the platform relies on. Promote one alert at a
  time from the Diagnostics tab. Do not rename an alert while promoting it, as that creates a
  duplicate. Once promoted it lives under `CDP_Tenants/epr-register-enrol-backend`.
- **Timing.** An alert has an evaluation interval (set by the group), a pending period (how long a
  breach must last before it fires) and a keep-firing period (how long it stays active after
  recovery). Use the pending period for the "for 5 minutes" conditions below.
- **Query language: Lucene.** OpenSearch defaults to DQL, but Grafana uses **Lucene**, so switch the
  query to Lucene by clicking the DQL link on the right of the query bar. A query copied from
  OpenSearch Dashboards will not work as it is.

Queries in Lucene, using only fields CDP keeps. Check them in Explore first.

| Use | Lucene |
| --- | --- |
| Access log lines | `log.logger:"EprRegisterEnrolBackend.ServiceClientAccess"` |
| Server errors | `log.logger:"EprRegisterEnrolBackend.ServiceClientAccess" AND http.response.status_code:[500 TO 599]` |
| Client errors | `log.logger:"EprRegisterEnrolBackend.ServiceClientAccess" AND http.response.status_code:[400 TO 499]` |
| One consumer | add `AND user.id:"epr-ReEx-Client"` |
| Auth failures | `log.logger:"EprRegisterEnrolBackend.Auth.ServiceClientAuthenticationHandler" AND message:"Service client auth failed"` |
| One auth failure code | add `AND message:"invalid_signature"` (or `expired_timestamp`, `reused_nonce`, `missing_header`) |
| Auth failures for one client | add `AND message:"epr-ReEx-Client"` |
| A record dropped from a response | `log.logger:"EprRegisterEnrolBackend.AccreditationApi" AND message:"Dropped a malformed accreditation"` |
| Records the API cannot serve | `log.logger:"EprRegisterEnrolBackend.AccreditationApi.UnservableAccreditationCheckService" AND message:"noOrganisationNumber"` (the counts are only in the error line, so this does not match the failure warning; add `AND log.level:error` once you have confirmed the exact value) |
| The check failed to run | `log.logger:"EprRegisterEnrolBackend.AccreditationApi.UnservableAccreditationCheckService" AND message:"Checking for approved accreditations"` |
| Dropped log lines | `log.logger:"EprRegisterEnrolBackend.Utils.Logging.BurstSmoothingSink"` |

## Dashboard: one row per consumer

Split every request panel by `user.id`.

| Panel | Query | Metric and grouping |
| --- | --- | --- |
| Request rate | access log lines | Count, group by Terms `user.id`, then Date histogram |
| Server errors | server errors | Count, same grouping |
| Client errors | client errors | Count, group by Terms `http.response.status_code`. 404 and 400 are normal for a consumer's mistakes, so keep them apart from 5xx |
| Latency | access log lines | Percentiles (50, 95, 99) of `event.duration`, group by Terms `user.id`, then Date histogram. Unit nanoseconds. Fills in after the deploy |
| Auth failures | auth failures | Count, then Date histogram; add a second panel per code if useful |
| Unservable records | the check's lines | Logs visualisation, to read the counts in the message |
| Dropped from a response | dropped record lines | Logs visualisation, to read the reason |

## Alerts

Built the same way as the existing ones: named `epr-register-enrol-backend - <what>`, in the
`Playground/epr-register-enrol-backend-monitoring` folder. They go to the team Slack channels:
`#epr-register-enrol-team-alerts-non-prod` for dev, test and the other non-production environments,
and `#epr-register-enrol-team-alerts-prod` for production. The existing rules use a sum over a
window against a threshold, and fire at 1.

| Alert | Fires when | Notes |
| --- | --- | --- |
| `5xx and Errors` (exists) | any 5xx or any error-level line | Also reports **records the API cannot serve**, since that check logs at error. Also reports a **CDP Uploader callback for an expired or unknown upload** (logged at error, answered 404). It repeats while CDP retries the 404, every SQS visibility timeout for up to a week. Also reports **dropped log lines** (`Dropped <n> log lines ...`, logged at error by the burst smoothing sink) |
| `Auth failures` (new) | more than 10 auth failure lines in 5 minutes | Filter by `message:"epr-ReEx-Client"` for one consumer. A burst usually means a wrong secret or a clock that is out |
| `Slow requests` (new) | p95 of `event.duration` above 2,000,000,000 (2 seconds) for 5 minutes, per `user.id` | Only works after the deploy. Add a count condition (at least 20 requests) so a quiet period does not trigger it |
| `Dropped records` (new, optional) | any dropped record line in 5 minutes | Rarely fires, because the query already leaves most such records out. The daily check is the main signal |

The thresholds (10 failures, 2 seconds, 20 requests) are proposals to confirm, not measured
values. Tune them after a week of real traffic.

## Where the lines are enabled

The access log line is enabled by an override in `appsettings.json`
(`EprRegisterEnrolBackend.ServiceClientAccess: Information`), because the default log level is
Warning. The check's heartbeat has its own override in the same place. Without them the lines would
not be written.

## Card payments (RA-844)

What we watch about card payments through GOV.UK Pay, which service it comes from, and the
dashboard panels and alerts built on it. As with the rest of this page, everything comes from log
lines and is matched on the message text, because CDP drops our structured fields.

### Where each signal comes from

The `Payments` namespace is logged at Information in every environment (an override in
`appsettings.json`, pinned by `PaymentLoggingConfigurationTests`). Before RA-844 the Information
lines (a card success, a bank transfer) were only written in dev and test, which set the default
level to Debug.

Logger names below are short for `EprRegisterEnrolBackend.Payments.<name>`.

| What | Service | Logger | Level | Message contains |
| --- | --- | --- | --- | --- |
| A card payment succeeded | backend | `PaymentLifecycle` | info | `succeeded in GOV.UK Pay` and `on attempt N` |
| A card payment was declined, cancelled, expired or failed | backend | `PaymentLifecycle` | warn | `ended Declined`, `ended CancelledByUser`, `ended CancelledByService`, `ended Expired`, `ended Error`, then GOV.UK Pay's code and message. A payment that couldn't be started, or never reached GOV.UK Pay, also ends `ended Error`, with no code. `ended CancelledByService` is one cancelled outside this service (in GOV.UK Pay's admin tool, say) |
| An unfinished card payment was cancelled so the operator could start a new one (RA-920) | backend | `PaymentLifecycle` | info | `cancelled to start a new payment`. Not a failure: the operator left GOV.UK Pay without finishing and chose Pay by card again, so it isn't `ended` and the failure alerts don't count it |
| An unfinished card payment was cancelled because the operator chose bank transfer (RA-920) | backend | `PaymentLifecycle` | info | `cancelled as the operator chose bank transfer`. Not a failure: opening the bank details page cancels any unfinished card payment for the request, so it isn't `ended` and the failure alerts don't count it |
| GOV.UK Pay took the money but it wasn't applied (refund needed; `5xx and Errors` alert only) | backend | `PaymentLifecycle` | **error** | `it needs a refund` |
| Case Management refused a card payment notice | backend | `PaymentLifecycle` | **error** | `needs marking as paid by hand` |
| GOV.UK Pay couldn't be asked how a payment ended | backend | `PaymentLifecycle` | warn | `could not be reached to check payment`, `answered HTTP` |
| GOV.UK Pay couldn't cancel an unfinished payment so a new one could start, or before the bank details are shown (RA-920; the operator is told the earlier payment can't be confirmed) | backend | `PaymentLifecycle` | warn | `could not be reached to cancel payment`, `answered HTTP N cancelling payment`. GOV.UK Pay's documented refusals, 400 `P0501` (the card is being authorised) and 409 `P0502` (it has already finished), aren't logged as a failure: the payment is read again and the operator asked to wait, or told how it ended. A 400 or 409 with any other code is read again too, but logs `answered HTTP <status> <code> cancelling payment <id>; reading how it stands`, which the `Card payment checks failing` query matches (`answered HTTP`) |
| GOV.UK Pay's key is missing for the service a payment was made with, so it couldn't be cancelled (RA-920; rare, as card payment isn't offered without a key) | backend | `PaymentLifecycle` | **error** | `is not configured, so payment` and `could not be cancelled` |
| A card payment couldn't be started | backend | `PaymentEndpoints` | **error** | `could not be reached to create payment`, `refused payment`, `was not saved` |
| A regulator's GOV.UK Pay key is missing | backend | start-up (each instance) | warn | `card payments are not offered`. `PaymentEndpoints` also logs `is not set` if a payment is attempted, which is rare as card payment isn't offered |
| A regulator's card payments are turned off (RA-891, `GovPay__CardPaymentsEnabled__{service}` false) | backend | start-up (each instance) | warn | `card payments are turned off`. Expected, so no alert: in prod NRW is off until it goes live. `PaymentEndpoints` logs the same words if a payment is attempted, which is rare as card payment isn't offered |
| The follow-up of open card payments failed | backend | `OpenPaymentFollowUpService` | **error** | `Following up open card payments failed` |
| The follow-up ran (every run, every instance, every 5 minutes, even when it found nothing) | backend | `OpenPaymentFollowUpService` | info | `Followed up N card payments; GOV.UK Pay could not be asked about N` |
| The follow-up picked up a payment | backend | `OpenPaymentFollowUpService` | info | `Card payment follow-up picked up payment`, then `open in GOV.UK Pay`, `never given a GOV.UK Pay id` or `Case Management not told` |
| A bank transfer was recorded | backend | `OfflinePaymentRecorder` | info | `recorded for duly made work item` |
| Case Management recorded a card payment on a work item | management-be | (match on the container) | info | `recorded on work item` |
| Case Management gave up recording a card payment | management-be | (match on the container) | **error** | `abandoned after repeated conflicts` |

A card payment is one per submission and covers every charged application in it; a bank transfer
is recorded one per application. Compare their trends, not their totals.

Every outcome line names the payment id and the submission reference, and no personal data. To
find the payments behind a count, run the same query in Explore as a Logs query.

### Dashboard

A **Card payments (RA-844)** row on `epr-register-enrol-backend (applications)` (playground copy in
`Playground/epr-register-enrol-backend-monitoring`). Each query starts with
`container_name:"epr-register-enrol-backend" AND log.logger:"EprRegisterEnrolBackend.Payments.<logger>"`.

| Panel | Series (message contains) | Shape |
| --- | --- | --- |
| Card payment attempts by outcome | Succeeded `"succeeded in GOV.UK Pay"`; Declined `"ended Declined"`; Cancelled `"ended CancelledByUser" OR "ended CancelledByService" OR "cancelled to start a new payment" OR "cancelled as the operator chose bank transfer"`; Expired `"ended Expired"`; Error `"ended Error"` | Stacked bars, Count, legend total. The stack is every finished attempt except the rare money taken but not applied |
| Attempts needed per successful payment | Success line with `"on attempt 1"`, `"on attempt 2"`, neither | Bar gauge, sum over the time range |
| Payments received by method | Card: the success line. Bank transfer: `OfflinePaymentRecorder` and `"recorded for duly made work item"` | Bars, not stacked |
| Card payment follow-up | Runs: `OpenPaymentFollowUpService` and `"Followed up"`. Picked up, one series each: `"picked up payment" AND "open in GOV.UK Pay"`, `"picked up payment" AND "never given a GOV.UK Pay id"`, `"picked up payment" AND "Case Management not told"` | Count. Runs is a line (about 12 an hour per instance), the picked-up series are stacked bars |
| To mark paid by hand in Case Management | `PL AND "needs marking as paid by hand"` | Stat, sum over the range; amber from 1 |
| GOV.UK Pay problems | One series each: cannot start, cannot check (including `could not be checked`, `could not be cancelled` and `could not be reached to cancel payment`), follow-up failed, key missing (the alert queries below) | Stacked bars |

The follow-up picks up a card payment the operator left open for five minutes, one whose call to
GOV.UK Pay never got an id, or a paid one whose work items Case Management hasn't been told about.
Several instances run it, so the same payment can be picked up by more than one in a run.

Every panel follows the dashboard's time range, so the bars and the totals in the legend, stats and
bar gauges cover the same period. Each query's date histogram uses an `auto` interval with the panel's
Min interval at 1h, so a bar is an hour on a short range and wider on a long one. Bars are aligned to
start at their timestamp (Bar alignment: after), so a bucket's bar covers the period it counts. A
fixed `1d` interval with a short range draws the first day's bar before the left edge.

An attempt still open in GOV.UK Pay is counted only when it ends (on the operator's return, or by
the five-minute follow-up).

### Alerts

Named `epr-register-enrol-backend - <what>`, in the playground folder and the
`epr-register-enrol-backend-advanced-alerts` group, sent to the team channels as above. Put the
first sentence in the alert's Summary and the rest in its Description, so the Slack message says
what happened and what to do. `PL` is
`container_name:"epr-register-enrol-backend" AND log.logger:"EprRegisterEnrolBackend.Payments.PaymentLifecycle"`.

| Alert | Query | Fires when | Summary and description |
| --- | --- | --- | --- |
| `Card payment refused by Case Management - mark paid by hand` | `PL AND "needs marking as paid by hand"` | 1 in 5 minutes | A work item was paid by card but Case Management refused the notice, and it won't be sent again. Find the work item in Explore and mark it as paid in Case Management. |
| `Card payments cannot start` | `log.logger:"EprRegisterEnrolBackend.Payments.PaymentEndpoints" AND ("could not be reached to create payment" OR "refused payment" OR "was not saved")` | 1 in 5 minutes | Operators can't start a card payment; bank transfer still works. Check the GOV.UK Pay status page, the CDP proxy and Mongo. |
| `Card payment key missing` | `container_name:"epr-register-enrol-backend" AND ("card payments are not offered" OR (log.logger:"EprRegisterEnrolBackend.Payments.PaymentEndpoints" AND "is not set"))` | 1 in 5 minutes | An instance started without a regulator's GOV.UK Pay key, so that regulator's operators aren't offered card payment and its payments can't be checked. Set the CDP secret the line names. Logged at start-up, so it fires on a deploy or restart; expected in an environment where an agency isn't set up yet. |
| `Card payment failed` | `PL AND "ended"` | 1 or more in the last 5 minutes, evaluated every minute, no pending period | A card payment ended without being paid: declined, cancelled, expired or an error, including one that couldn't be started or never reached GOV.UK Pay. No money was taken. Find the outcome, GOV.UK Pay's code, the payment id and the submission reference with this query in Explore. (Not fired by a payment the service cancelled so the operator could start a new one, or pay by bank transfer instead: those log `cancelled to start a new payment` or `cancelled as the operator chose bank transfer`, not `ended`.) |
| `Card payment checks failing` | `(PL AND ("could not be reached to check payment" OR "could not be reached to cancel payment" OR "answered HTTP" OR "could not be checked" OR "could not be cancelled")) OR (container_name:"epr-register-enrol-backend" AND log.logger:"EprRegisterEnrolBackend.Payments.OpenPaymentFollowUpService" AND "Following up open card payments failed")` | 5 in 15 minutes | We can't find out how card payments ended, so Case Management isn't told, or can't cancel an unfinished one, so its operator can't start a new payment. Retried every five minutes. Check GOV.UK Pay and the proxy. |
| `Card payment follow-up not running` | `container_name:"epr-register-enrol-backend" AND log.logger:"EprRegisterEnrolBackend.Payments.OpenPaymentFollowUpService" AND "Followed up"` | fewer than 1 in the last 15 minutes; set **No data** to Alerting, as a stopped job logs nothing | The background job that records card payments operators didn't come back from hasn't finished a run for 15 minutes (it runs every 5). The run line is written when a batch finishes, so a run slowed down by GOV.UK Pay also trips it. Payments may be paid in GOV.UK Pay but unrecorded, and Case Management not told. Check the backend is running and look for `Following up open card payments failed` or `is turned off`. |
| `Card payments failing with no successes` | A: `PL AND "succeeded in GOV.UK Pay"`; B: `PL AND "ended"` | A is 0 and B is 3 or more over 2 hours (a math expression). A must read 0, not No data, when nothing succeeded: keep the date histogram's Min doc count at 0 and set A's Reduce to Replace non-numeric with 0, then check it in the playground over a period with failures and no successes | Operators are trying to pay by card and none are succeeding. (B doesn't count payments the service cancelled so the operator could start a new one or pay by bank transfer: they log `cancelled to start a new payment` or `cancelled as the operator chose bank transfer`.) |

Every failed card payment alerts (RA-844 AC01). `Card payment failed` fires on the first failure in
its 5-minute window and stays firing while more failures arrive, without a Slack message for each
one. It resolves, with a resolved message in Slack, once a whole window passes with no failure. If
it is still firing at the notification policy's repeat interval, Slack is told again. Most of these
failures are operators changing their mind or mistyping a card, so expect it to be noisy at first.
`Card payments failing with no successes` is the one to act on quickly: it means nobody can pay.

Money taken but not applied (`it needs a refund`) has no alert of its own: it only happens when an
operator pays twice (a bank transfer recorded while their card payment was open) or GOV.UK Pay
takes a different amount, and it is logged at error, so the existing `5xx and Errors` alert reports
it. The other error-level lines (Case Management refusal, cannot start, follow-up failed) also reach
that alert; their specific alerts say what to do.

Thresholds are a starting point, to tune once there is real traffic.

### Not from this service

- **Frontend, GA4:** which outcome page an operator saw, from GA4's standard page views (only for
  operators who accept analytics cookies). Every outcome renders at `/payment/return/<token>`, so
  filter to that path and break down by page title: "Your payment was successful", "has been
  declined", "has been cancelled" (expired too), "has failed", "could not be applied to this
  application" or "We cannot confirm your payment right now". The Welsh titles count separately,
  and a reworded title needs the report changing.
