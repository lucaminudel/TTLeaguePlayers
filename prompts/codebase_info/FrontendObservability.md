# Frontend observability

## Scope and rule

Frontend observability for the fauilures of frontend calls to fetch TT365 pages (transport or parsing and direct third-party calls) are currently loggend via an dedicated log backend endpoint.

Frontend telemetry, currently consisting in logging errors on the browser consolle, is for **runtime errors occurring while calling this application's backend API**.
Successful calls, expected pending responses, retry attempts, expected client errors and caller
cancellations are not telemetry events. Other frontend runtime errors and issues, including rendering,
local storage,
 
Backend logging follows [Backend Logging And Exception Guidelines](BackendLoggingAndExceptionGuidelines.md).


## Current `/frontend-events` reporting

The frontend currently sends TT365 diagnostics to `POST /frontend-events`. General application-backend
API telemetry is separate: it is written to the browser console, not sent to this endpoint. The current
endpoint reporting therefore differs from the intended scope above.

| Diagnostic | Trigger | Backend log |
| --- | --- | --- |
| TT365 page-fetch failure | A `PageFetcherError` after three fetch attempts. Causes include HTTP errors, network or fetch errors, response-reading or decompression errors, and a response body containing `service unavailable`. Individual attempts are not submitted. | `ERROR`, `FRONTEND_API_CALL_ERROR` |
| TT365 parsing failure without usable cache | A fetched response cannot be parsed and the cache wrapper has no usable cached result. | `ERROR`, `FRONTEND_API_CALL_ERROR` |
| TT365 parsing failure with usable cache | Parsing fails during a background refresh while usable stale data is available. | `WARN`, `FRONTEND_API_CALL_IRREGULAR` |

Parsing diagnostics have the event name `TT365 parsing failed` and are submitted by the cache
wrapper's refresh-error callback. A parsing exception from a processor used without that wrapper is
not submitted by this path. The covered operations are `getTeamFixtures`, `getTeamIds`,
`getTeamPlayers` and `getClubTeams`.

Diagnostics include the operation, timestamp, source and exception details. Fetch failures include
request details and, when available, response status, headers and body. Parsing failures include the
operation parameters and fetched response body. The backend writes structured logs containing these
details and Lambda request and function information. Queued deliveries are marked `deferred: true`.

### Delivery and queue

Each event is sent immediately and, if delivery fails, is saved to the browser's `localStorage` queue
when possible. A submission also triggers a drain of the existing queue; opening the main menu while
authenticated triggers another drain. The queue retains up to 20 events for 14 days, and drain starts
have a five-second cooldown. Successful deliveries and permanent 4xx responses other than 401, 403 and
429 remove queued events. A 401 or 403 stops that drain; 429 and other transient failures remain queued.
Delivery and storage are best effort, so an event can be lost if it cannot be stored or expires before
delivery.

## Browser-console logging

The generic `apiFetch` telemetry writes `[API Telemetry]` messages to `console.log`, including for
`POST /frontend-events` delivery itself. It logs successful calls, final HTTP errors, retry attempts,
token-refresh attempts and terminal network or timeout errors. Entries contain the endpoint, method,
status when available, elapsed time, attempt and error when applicable.

The Strategy policy logs qualifying terminal runtime failures to the same console telemetry path:
failures without a status, invalid JSON with status 200, and HTTP status 500 or above. It does not log
success, expected pending responses, client errors or caller cancellation through that policy. The
cache utility also writes console warnings for failed background refreshes, cache parsing problems
and failures to save cached data. These console messages are not `/frontend-events` diagnostics.

## Backend API call coverage

“Covered” below means the code uses the runtime-error-only Strategy browser-console telemetry path; it does not imply
a hosted test or that every failure after an API response is reported. A browser cache hit makes no
backend call and therefore produces no API-call telemetry.

| Calls | Current coverage |
| --- | --- |
| `GET /strategy/team-comparisons` and `GET /strategy/table-projections` | **Covered:** the Strategy `apiFetch` policy emits one event on terminal runtime failure, with endpoint, status when available, elapsed time, attempt and error. Expected pending, retries, client errors, cancellation and success emit no event. Response validation in `strategyApi.ts` occurs after `apiFetch` and is not reported by this policy. |

## Technical debt — calls to align with the rule

Runtimne errors following these calls are not currently logged via the backend observability endpoint:

- Calls to Backend API
- Calls to AWS Cognito
- Calls to Config
  
### Backend API call errors

These calls use the generic `apiFetch` path, which currently emits telemetry for successes, retries,
authentication recovery and client errors as well as errors. They are instrumented, but **do not yet
comply** with the runtime-error-only rule:

- Clubs: `GET /clubs` and `GET /clubs/{location}`; `GET`, `PUT`, `DELETE` on
  `/clubs/{location}/{club}`; `GET` on `/clubs/{location}/{club}/tournaments`; and `GET`, `PUT`,
  `DELETE` on `/clubs/{location}/{club}/tournaments/{tournament}`.
- Invites: `GET`, `PATCH /invites/{id}`; `POST /invites`; and `POST` to
  `/invites/registrations/club-teams` and `/invites/registrations/team-players`.
- Kudos: `POST` and `GET /kudos`; `GET /kudos/standings`; and `POST /kudos/clubstandings`.
- Strategy: `GET /strategy/team-comparisons`, `GET /strategy/table-projections`.
