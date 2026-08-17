# Candidate implementation: durable mobile notifications

This repository contains a .NET 8 notification API that persists events and delivery work in PostgreSQL before acknowledging callers. It uses per-recipient sequences, database-enforced idempotency, durable leases, priority-reserved worker capacity, and explicit gateway retry classification.

## Architecture

```text
Client --POST /notify--> API/dispatcher --transaction--> PostgreSQL
                                  |          event + device snapshot + deliveries
                                  +--POST /push--> Mock gateway
                                                        |
                                                        v
                                independent callback ingress --> PostgreSQL
```

PostgreSQL is both the system of record and durable queue. In-memory channels only accelerate already-leased database rows.

## Reliability invariants

1. `event_id` is unique and conflicting reuse returns `409`; `(event_id, device_token)` is also unique.
2. Event acceptance, recipient sequencing, active-device snapshotting, and delivery creation share one transaction.
3. Each `(recipient, device token)` is an ordered stream: a later event waits only for an earlier pending delivery to that same token. A slow tablet cannot block the recipient's phone.
4. High priority can bypass other recipients, while reserved capacity prevents a normal backlog from taking every gateway slot.
5. Claims use expiring leases and `FOR UPDATE SKIP LOCKED`; no database transaction spans a gateway request.
6. A `410` invalidates only the matching device registration version and expires already-pending deliveries for that version.

## Run locally

The simplest path starts PostgreSQL, the challenge gateway, the API/dispatcher, and the independent callback-ingress process together:

```bash
docker compose up -d --build --wait
curl http://localhost:9090/health/ready
```

For native API development, start PostgreSQL and the gateway, then run:

```bash
docker compose up -d postgres mock-gateway
ASPNETCORE_URLS=http://localhost:9090 \
  ConnectionStrings__Notifications='Host=localhost;Port=5433;Database=teton_notifications;Username=teton;Password=teton;Maximum Pool Size=300' \
  Gateway__BaseUrl='http://localhost:9000' \
  Gateway__CallbackBaseUrl='http://host.docker.internal:9090' \
  dotnet run --project src/TetonNotifications.Api
```

`host.docker.internal` is required above because the gateway runs inside Compose while the API runs on the host. Compose maps that hostname on Linux as well as Docker Desktop.

Configuration uses normal ASP.NET Core environment variables, including:

```text
ConnectionStrings__Notifications
Gateway__BaseUrl
Gateway__CallbackBaseUrl
Gateway__RequestTimeoutMs
Worker__MaxConcurrency
Worker__ReservedHighPriorityConcurrency
Worker__PollIntervalMs
Worker__LeaseDurationSeconds
Worker__BatchSize
Retry__BaseDelayMs
Retry__MaxDelayMs
Retry__HighPriorityDelayFactor
```

## Tests and challenge harness

```bash
dotnet test

# The public harness does not register devices, so prepare them through the API.
python3 scripts/register-test-devices.py --users 500 --devices-per-user 2
make smoke SERVICE_URL=http://localhost:9090
make baseline SERVICE_URL=http://localhost:9090
make burst SERVICE_URL=http://localhost:9090

# Restart Compose with the adversarial gateway profile before this run.
FAIL_5XX_RATE=0.3 DROP_RATE=0.1 docker compose up -d --force-recreate mock-gateway
python3 scripts/register-test-devices.py --users 500 --devices-per-user 2
make adversarial SERVICE_URL=http://localhost:9090

python3 scripts/crash-recovery-test.py
python3 scripts/full-outage-ambiguity-test.py
python3 scripts/ordering-audit.py --runs 10
python3 scripts/priority-audit.py

# Rate-shaped 10,000-event audit; this resets the Compose database and gateway.
FAIL_5XX_RATE=0.05 DROP_RATE=0.01 TOKEN_EXPIRY_RATE=0.02 \
  LATENCY_MAX_MS=4000 CALLBACK_DELAY_MS=200 \
  python3 scripts/load-audit.py --events 10000 --users 500 --shape challenge \
  --rps 100 --burst-rps 300 --duplicate-every 20 --eventual-timeout 600 --reset-database

# Separate all-at-once saturation/drain analysis.
python3 scripts/load-audit.py --events 10000 --users 500 --shape saturation \
  --duplicate-every 20 --eventual-timeout 600 --reset-database
```

Re-register test devices before each scenario because gateway `410` responses intentionally deactivate tokens.
An explicit registration is authoritative: it reactivates an invalidated token, updates its owner/platform, and advances its registration version. Repeating an identical active registration is a database no-op.

## Observability

- `GET /events/{eventId}` — event sequence plus sanitized per-device and per-attempt diagnostics
- `GET /health/live` — process liveness
- `GET /health/ready` — PostgreSQL and migration readiness
- `GET /metrics` — Prometheus text metrics

Queue and gateway timing metrics separate acceptance-to-first-attempt, claim-to-gateway-start,
retry waiting, gateway request duration, gateway acceptance, and confirmation latency. They do
not use event, user, or device-token labels.

The worker lease is validated at startup to be at least five seconds longer than the configured gateway timeout, preventing a row from becoming reclaimable while its original HTTP request is still active.

Logs contain correlation identifiers, outcomes, lease/attempt data, and hashed token references. Notification contents and raw device tokens are not logged.

## Known tradeoff

Delivery confirmation is part of the correctness protocol, so Compose keeps callback ingestion outside the crash-prone dispatcher process. A dispatcher-only `kill -9` can therefore be recovered without resending an already confirmed push. The supplied `/push` contract has no idempotency key or delivery-status lookup. If every confirmation writer is down while that gateway accepts a request, perfect exactly-once recovery is therefore impossible without a future gateway contract change. The service preserves at-least-once recovery and documents that whole-system boundary rather than hiding it.

Implementation details and state transitions are in [`docs/design.md`](docs/design.md).

---

## Original challenge brief (retained unchanged)

# Teton Challenge, Robust Mobile Notifications

> **No prior experience required. The solution is the signal.**
> Every submission gets feedback within 7 days. → `info@teton.ai`

---

At Teton we run AI in care homes that watches for things that matter, a resident getting out of bed, a fall, a change in breathing. When something happens, a nurse's phone has to know. Quickly. Once.

The phone ringing is the moment we earn trust. Drop the notification and we miss the fall. Send it twice and we cry wolf. Send it late and we may as well not have sent it.

**This challenge is about building the part of our system that does that, and making it actually robust, not just "works on a good day".**

## The problem

Build a notification service. It accepts an incoming `notify(event)` request and is responsible for delivering that event to one or more user devices via a (mocked) push gateway that behaves like the real ones do, APNs, FCM, web push.

Sounds easy. Until the gateway returns 429. Or the token expired three weeks ago and nobody told you. Or your worker died holding the message in memory. Or the upstream service retried because it didn't see your ack, and now the nurse's phone has rung twice for the same fall at 3am.

## What you build

A service (any language, any stack) that exposes:

```
POST /notify
{
  "event_id": "evt_abc123",
  "recipient_user_id": "user_42",
  "title": "Fall detected, Room 14",
  "body": "Mrs. Hansen, please check immediately",
  "priority": "high",       // high | normal
  "occurred_at": "2026-05-23T18:53:49Z"
}
```

A user has 1..N device tokens. You can manage them however you like:

```
POST   /devices    {user_id, token, platform}
DELETE /devices/{token}
```

We provide a **mock gateway** (HTTP server in this repo, single binary or Docker) that simulates real-world push behavior:

- Random 5xx responses (~5%)
- 429 rate limits with `Retry-After`
- Random tail latency (p99 several seconds)
- Token expiry → returns `410 Gone`; your job is to invalidate
- Occasional outright drops (no response within 30s)
- Per-device delivery confirmation via a callback you register

## What "robust" means here

The bar, these are not nice-to-haves:

1. **Every event is delivered at least once** to every valid device within **5 seconds p95** of `notify` returning 2xx, even with the gateway misbehaving as above.
2. **No event is delivered twice** to the same device, even if `/notify` is retried by an upstream caller with the same `event_id`.
3. **Per-recipient ordering is preserved.** If event A arrives before event B for the same user, A is delivered first to all of that user's devices.
4. **Expired tokens are detected and removed**, automatically, without dropping the event.
5. **Worker crashes don't drop in-flight events.** If you kill -9 the process mid-delivery, every event still gets delivered after restart.
6. **High-priority events bypass low-priority queue depth.** A fall notification can't sit behind 10,000 marketing pings.
7. **You have observability**, you can answer "what happened to event_id X?" in under 30 seconds, with no live debugging.

## What we evaluate

We will run our own grading harness against your service. It:

- Submits **10,000 events** across **500 simulated users**, each with 1-3 devices, at variable rates including bursts.
- Configures the mock gateway to fail at the rates above plus an adversarial mode with 30% gateway failure.
- Retries some `notify` calls with the same `event_id` (testing your dedup).
- Hard-kills your service mid-run and brings it back up.
- Measures:
  - **Delivery rate** (must be 100% modulo permanently-expired tokens)
  - **Duplicate rate** (must be 0)
  - **Ordering violations per user** (must be 0)
  - **Latency** p50, p95, p99 from `notify` to delivery
  - **Recovery behavior** after crash

We will also **read your code**. A solution that passes the harness but is unreadable, or relies on a single magic library that does it all for you, scores lower than a clean, well-reasoned solution that's a few percentage points worse on a metric.

## Scoring (out of 100)

| Category | Points |
|---|---|
| Correctness (no drops, no dupes, ordering) | 35 |
| Robustness under failure (gateway flakiness, crash recovery) | 25 |
| Latency under load | 15 |
| Code quality and design clarity | 15 |
| Observability (logs, metrics, traceability) | 10 |

**Pass bar:** 75. Below that, we won't reply with a yes, but we'll always reply.

## What's in this repo

```
.
├── README.md          - this file
├── SUBMISSION.md      - fill this in with your submission
├── Makefile           - convenience targets (see `make help`)
├── mock_gateway/      - the push gateway simulator (read its README)
├── load_harness/      - submits N events to your /notify endpoint
├── eval/              - scenario runner + scorecard
└── example_solution/  - a deliberately-bad stub service so you can see
                         the API contract end-to-end. Replace with yours.
```

## Quickstart

Python 3.10+. No pip dependencies.

```bash
# Terminal 1: start the gateway
make gateway

# Terminal 2: start the example stub service (replace with your own later)
make example

# Terminal 3: run the smoke scenario
make smoke
```

The smoke run takes ~20 seconds and prints a scorecard. The example stub will score badly on delivery rate and duplicates — that's the point. Beat it.

Bigger scenarios: `make baseline`, `make burst`, `make adversarial`. For adversarial, restart the gateway with the high-failure profile first:

```bash
FAIL_5XX_RATE=0.3 DROP_RATE=0.1 make gateway
```

Point eval at your own service with `make smoke SERVICE_URL=http://localhost:9090`.

## What we are explicitly **not** looking for

- A 50-page architecture document.
- A clever framework choice. Use what you know.
- A UI. There is no UI.
- Marketing-grade README in your submission. Just a few sentences on the choices that mattered.

## What to send us

Email **info@teton.ai** with subject **`Solution: Robust mobile notifications`** and:

1. A link to your fork (public) or a tarball.
2. A short writeup, under 400 words, covering:
   - Stack choice and why.
   - The two or three hardest tradeoffs you made.
   - What you would do next if you had another week.
3. Instructions to run your service against `mock_gateway/`.
4. Your **CV** (attached), plus **LinkedIn** and **GitHub** links so we can put the work in context.

**We reply with feedback within 7 days, every submission, no exceptions.** If your work hits the bar, the next step is a conversation with engineers.

## Notes

- Time: most strong candidates spend 8–20 hours on this. Spend more if you want; spend less if you can.
- Stack: any language. Any database. Any queue. Hosted infra is allowed; we'll run it locally too, so document the local path.
- LLMs: use them as you normally would. We don't care how you get there, we care that you understand every line you ship and the choices behind it.

Good luck.

The Teton engineering team
