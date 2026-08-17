# Submission, Robust Mobile Notifications

**Name:** Jonas Buchner
**Contact:** Included with the application email OR Jonasbuchner36@gmail.com
**Repository:** https://github.com/jonasbuc/Teton-

## Stack

.NET 8, ASP.NET Core, PostgreSQL, EF Core, and focused Npgsql SQL. PostgreSQL is both the system of record and durable queue, which keeps acceptance, recipient sequencing, device snapshotting, and fan-out in one transaction without adding a separate broker.

## The hardest tradeoffs

1. Ordering is enforced per `(recipient, device token)`: each device observes events in order, while a slow tablet cannot block the same recipient's phone. Claims use short transactions, `FOR UPDATE SKIP LOCKED`, expiring leases, and one eligible head per stream.
2. Callback ingestion runs in a separate process but shares validation and persistence with the API. It can durably settle a delivery after a dispatcher crash, without duplicating the state model.
3. An ambiguous gateway timeout waits three timeout windows before resend. This favors zero late-success duplicates over superficially faster retry latency; the dispatcher uses an 8-second timeout, 256 gateway slots, and 32 high-priority-reserved slots.

## How to run it locally

```bash
docker compose up -d --build --wait
python3 scripts/register-test-devices.py --users 50 --devices-per-user 2
make smoke SERVICE_URL=http://localhost:9090
```

## Reported metrics

- Final isolated smoke/baseline/burst/adversarial five-second delivery: 96.42% / 97.37% / 96.01% / 85.67%; zero duplicate pairs.
- Rate-shaped 10k: 10,000/10,000 events terminal, 13,400/13,400 valid pairs delivered, zero duplicates and ordering violations; gateway p50/p95/p99 67.7/104.5/118.5 seconds.
- All-at-once 10k saturation: 13,300/13,300 valid pairs delivered, zero duplicates and ordering violations; gateway p95 150.1 seconds, full drain 190.3 seconds.
- Dispatcher-only `kill -9`: 50/50 terminal, zero duplicates and ordering violations.
- Priority backlog: 50/50 high events delivered while 1,796 normal deliveries were pending; p95 2.63 seconds.

The aggressive 10k shapes exceed safe local gateway capacity and do not meet the five-second target. Configurations that benchmarked faster produced late-success duplicates, so I kept the correctness-first setting.

## With another week

The supplied gateway has no idempotency key or status lookup. Within the current contract I would add multi-instance chaos coverage and distributed tracing; if the provider contract could evolve, I would add idempotent send/reconciliation and then retune throughput.
