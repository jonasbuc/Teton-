# Submission, Robust Mobile Notifications

**Your name:** Jonas Buchner
**Email:** _add before emailing_
**Link to your fork or solution:** https://github.com/jonasbuc/Teton-

---

## Stack

.NET 8, ASP.NET Core, PostgreSQL, EF Core, and focused Npgsql SQL. PostgreSQL is both the durable system of record and work queue, which keeps acceptance, device fan-out, ordering, retries, and crash recovery visible in one transactional model.

## The hardest tradeoffs

1. Exactly-once external delivery is impossible when a non-idempotent gateway accepts a request and the worker dies before recording the response. I prevent duplicate fan-out and concurrent sends, then favor at-least-once recovery for the remaining ambiguous timeout/crash window.
2. Per-user ordering is enforced by recipient sequences and the database claim query, while users and devices within the same event remain parallel. Gateway acceptance crosses the barrier; waiting forever for a possibly lost callback would block the recipient stream.
3. A short timeout improves latency but increases ambiguity if the gateway accepts late. Timeouts retry conservatively only after another full timeout window, and leases are required to outlive the HTTP timeout so two workers cannot send concurrently.

## How to run it locally

```bash
docker compose up --build
python3 scripts/register-test-devices.py --users 500 --devices-per-user 2
make smoke SERVICE_URL=http://localhost:9090
```

## Reported metrics

- Clean 2,000-event/two-device baseline: 2,106/2,106 submissions accepted; evaluator-window delivery 97.42%, duplicates 0%; durable completion reached 3,498 confirmed, 159 expired, 1 accepted, 0 pending. `/notify` p50/p95/p99 was 6/74/307 ms; confirmed end-to-end was 3.78/14.03/20.33 s.
- Clean 3,000-event burst: 3,145/3,145 submissions accepted; evaluator-window delivery 95.74%, duplicates 0%; the durable queue later reached 2,535 confirmed, 369 expired, 0 pending.
- Adversarial 30% 5xx + 10% drop: 3,164/3,164 submissions accepted; evaluator-window delivery 91.21%, duplicates 0%; durable completion reached 2,298 confirmed, 402 expired, 0 pending.
- Adversarial `/notify` latency p50/p95/p99: 6/10/63 ms. Confirmed end-to-end latency: 16.9/57.7/77.0 s. The public evaluator's five-second cutoff therefore understates eventual delivery under this profile.
- The public evaluator does not emit ordering counts; the PostgreSQL integration ordering test passes. Hard-kill recovery reached a terminal state for all 50/50 events after restart.

## With another week

I would add a gateway-supported idempotency key and reconciliation API, then run multi-instance chaos tests that pause the database at every external-call boundary. I would also tune concurrency/backoff from longer production-shaped workloads and export traces to the deployment's existing OpenTelemetry collector.
