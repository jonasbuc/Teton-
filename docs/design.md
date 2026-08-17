# Notification service design

## Invariants

- One logical event exists for each `event_id`; a SHA-256 fingerprint distinguishes a duplicate from conflicting immutable data.
- A unique database constraint permits at most one delivery for an `(event_id, device_token)` pair.
- Recipient sequences increase through an atomic PostgreSQL upsert. Sequence gaps are harmless; reordering is not.
- A delivery is eligible only when it has the lowest pending recipient sequence for its `(recipient, device token)` stream. The database evaluates this rule on every claim, so it survives restarts.
- Active devices are snapshotted with row-share locks in the event-acceptance transaction. Registration, removal, and 410 invalidation therefore serialize with the snapshot; later changes do not rewrite an accepted event's audience.
- Transient gateway outcomes remain durable pending work. Process memory is never the sole record of an event, retry, outcome, or owner.

## State model

```text
pending --2xx--------------------> accepted --callback--> confirmed
   |
   +--410------------------------> expired
   |
   +--permanent request error----> rejected
   |
   +--429/5xx/network/timeout----> pending at next_attempt_at
```

A lease is not a delivery state. It is temporary ownership expressed by `lease_owner` and `leased_until`. `accepted`, `confirmed`, `expired`, and `rejected` cross that device stream's ordering barrier. Waiting for confirmation would let a lost callback block every later notification to the token, so gateway acceptance—not handset receipt—is the dispatch boundary.

Events are `pending`, `completed`, `completed_no_devices`, or `completed_with_errors`. Event rows are locked while terminal device results are persisted so two devices completing concurrently cannot leave stale aggregate state.

## Acceptance and concurrency

`POST /notify` starts a short transaction and takes a transaction-scoped PostgreSQL advisory lock derived from `event_id`. It then checks for an existing fingerprint, atomically assigns the recipient sequence, snapshots active devices under `FOR SHARE`, and inserts the event plus one delivery per device. Concurrent copies of one event serialize without producing expected unique-constraint errors; the primary key remains the final integrity authority. Matching copies return `202`, while conflicting immutable payloads return `409`.

The scheduler derives one head row per `(recipient, device token)` stream, then joins due deliveries only for those heads and claims them using `FOR UPDATE SKIP LOCKED`. This allows `B/phone` after `A/phone` is terminal even if `A/tablet` is retrying, while `B/tablet` still waits. One row per independent stream also prevents a deep backlog for one stream from monopolizing a claim pass. The transaction commits before HTTP begins. Results are persisted only when lease owner and attempt number still match, preventing a stale worker from overwriting reclaimed work.

Normal work can hold only the shared portion of the bounded gateway slots. Reserved workers read high-priority work only; shared workers prefer high and otherwise process normal work. Multiple devices for the same event can run concurrently, while another recipient is never globally blocked.

## Retries, expiry, and crashes

Rate limits honor either form of `Retry-After`. Other transient responses use capped exponential equal jitter; high-priority delay is multiplied by a configurable factor. An ambiguous timeout waits three request-timeout windows before retrying so a late gateway acceptance/callback can settle before another external send. With the measured 8-second timeout, resend begins around 32 seconds after the original send, beyond observed normal/queued tails but still preserving recovery from a true drop. This grace is separate from ordinary transient backoff. There is no retry-count cutoff.

Device registrations have monotonically increasing versions. Deliveries snapshot the version. A `410` locks the device, deactivates it only when that version is still current, and expires pending deliveries for the same token/version. An identical active registration is a no-op; an explicit re-registration after invalidation is authoritative and advances the version, so it wins over a delayed response from an older delivery.

Version-wide expiry also closes any other in-progress audit attempt for an affected delivery as `CancelledByTokenExpiry`; only the attempt that actually received the response is recorded as `TokenExpired`. A late worker result cannot rewrite the terminal delivery because both attempt outcome and lease ownership are checked.

Claims create attempt audit rows. Reclaiming an expired lease marks its prior in-progress attempt as lease-expired before creating the next attempt. Startup validation requires the lease to exceed the HTTP timeout by at least five seconds, preventing concurrent reclamation while a gateway call is still active. SIGTERM stops new claims and cancels bounded work; `kill -9` relies solely on lease expiry.

Callbacks use the same validation and persistence service as the API but run in an independent Compose process. A dispatcher crash therefore leaves a confirmation writer alive; a callback atomically confirms the delivery and closes any in-progress attempt before an expired lease can be reclaimed. The API endpoint remains a compatible fallback, not a second business-logic implementation.

The remaining irreducible ambiguity is a simultaneous outage of every confirmation writer after external acceptance but before local persistence. Without gateway idempotency or status lookup, retrying can duplicate an external side effect while not retrying can lose it. The service chooses at-least-once recovery and makes that whole-system limitation visible.

## Operations

Migrations run before the API starts, protected by a PostgreSQL advisory lock. Readiness requires database connectivity and no pending migrations; gateway downtime does not stop durable acceptance. Gateway-call metrics count every completed external request, even when a callback wins the state-transition race; transition counters only count committed database changes. Queue-wait metrics avoid event, user, and token labels. Logs omit notification content and hash device tokens; successful attempts are Debug-level while failures and retries remain Information-level.
