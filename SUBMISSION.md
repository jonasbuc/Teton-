# Submission, Robust Mobile Notifications

**Your name:** Jonas Buchner
**Email:** not provided — add manually before submission
**Link to your fork or solution:** https://github.com/jonasbuc/Teton-

---

## Stack

.NET 8, ASP.NET Core, PostgreSQL, EF Core, and focused Npgsql SQL. PostgreSQL is the durable system of record and work queue for fan-out, ordering, retries, and crash recovery.

## The hardest tradeoffs

1. A non-idempotent gateway can accept before the worker records the response. The database prevents duplicate fan-out and concurrent sends, but at-least-once recovery cannot remove this timeout/crash ambiguity.
2. Recipient sequences enforce ordering while users and devices within an event remain parallel. Gateway acceptance crosses the barrier; waiting for a possibly lost callback would block the stream.
3. Timeouts retry after another timeout window. Leases outlive the HTTP timeout so workers cannot send concurrently.

## How to run it locally

```bash
docker compose up --build
python3 scripts/register-test-devices.py --users 500 --devices-per-user 2
make smoke SERVICE_URL=http://localhost:9090
```

## Reported metrics

- Smoke: 200 unique events, 210 HTTP submissions; five-second delivery 305/313 (97.44%), 0 duplicates; `/notify` p50/p95/p99 6/9/179 ms.
- Baseline: 2,000 unique events, 2,098 submissions; five-second delivery 3,361/3,456 (97.25%), 0 duplicates; `/notify` 5/9/101 ms.
- Burst: 3,000 unique events, 3,180 submissions; five-second delivery 1,591/1,644 (96.78%), 0 duplicates; `/notify` 6/69/468 ms.
- Adversarial (30% 5xx, 10% drop): 3,000 unique events, 3,156 submissions; five-second delivery 2,065/2,264 (91.21%), 0 duplicates; `/notify` 5/10/101 ms.
- 10k audit (500 users, 1–3 devices, standard profile): all 10,000 unique events and 10,500 submissions were accepted; all 13,400 pairs on tokens that remained valid reached gateway acceptance, with 0 pending. Only 218/13,400 (1.63%) completed within five seconds; gateway-acceptance p50/p95/p99 was 84.4/134.4/138.5 s. Seven duplicate 202 accepts and one external ordering violation occurred.
- Hard-kill audit: all 50 events recovered to terminal state, but ten event/device pairs received two gateway 202 accepts.

Deterministic dispatcher tests pass for single- and multi-device recipient ordering and priority isolation. The measured duplicate and latency requirements are not yet met.

## With another week

I would add a gateway-supported idempotency key and reconciliation API, then repeat multi-instance chaos and production-shaped load tests. I would also evaluate per-device ordering semantics with Teton before changing the safer whole-recipient acceptance barrier.
