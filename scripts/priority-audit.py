#!/usr/bin/env python3
"""Prove that eligible high-priority streams bypass an unrelated normal backlog."""

import collections
import concurrent.futures
import datetime as dt
import json
import math
import os
import subprocess
import time
import uuid
from urllib.request import Request, urlopen


SERVICE_URL = "http://localhost:9090"
GATEWAY_URL = "http://localhost:9000"
TERMINAL = {"completed", "completed_no_devices", "completed_with_errors"}


def request(base_url: str, method: str, path: str, payload: dict | None = None) -> tuple[int, dict]:
    body = json.dumps(payload).encode() if payload is not None else None
    call = Request(
        base_url + path,
        data=body,
        method=method,
        headers={"Content-Type": "application/json"},
    )
    with urlopen(call, timeout=15) as response:
        data = response.read()
        return response.status, json.loads(data) if data else {}


def wait_ready() -> None:
    deadline = time.monotonic() + 90
    while time.monotonic() < deadline:
        try:
            if request(SERVICE_URL, "GET", "/health/ready")[0] == 200:
                return
        except OSError:
            pass
        time.sleep(1)
    raise RuntimeError("notification service did not become ready")


def percentile(values: list[float], fraction: float) -> float:
    ordered = sorted(values)
    return ordered[min(len(ordered) - 1, math.ceil(len(ordered) * fraction) - 1)]


def main() -> None:
    environment = os.environ.copy()
    environment.update({
        "FAIL_5XX_RATE": "0",
        "DROP_RATE": "0",
        "TOKEN_EXPIRY_RATE": "0",
        "LATENCY_MAX_MS": "2000",
        "CALLBACK_DELAY_MS": "50",
        "GATEWAY_TIMEOUT_MS": "8000",
        "WORKER_MAX_CONCURRENCY": "256",
        "WORKER_HIGH_RESERVED": "32",
    })
    subprocess.run(
        ["docker", "compose", "stop", "notification-service", "callback-ingress"],
        check=True,
    )
    subprocess.run(
        ["docker", "compose", "up", "-d", "--force-recreate", "mock-gateway"],
        check=True,
        env=environment,
    )
    subprocess.run(
        [
            "docker", "compose", "exec", "-T", "postgres", "psql",
            "-v", "ON_ERROR_STOP=1", "-U", "teton", "-d", "teton_notifications",
            "-c",
            "TRUNCATE TABLE delivery_attempts, deliveries, notification_events, devices, user_streams RESTART IDENTITY CASCADE",
        ],
        check=True,
    )
    subprocess.run(
        ["docker", "compose", "up", "-d", "callback-ingress", "notification-service"],
        check=True,
        env=environment,
    )
    wait_ready()
    request(GATEWAY_URL, "POST", "/_reset")

    run_id = uuid.uuid4().hex[:8]
    normal_users = [f"priority_{run_id}_normal_{number:03d}" for number in range(400)]
    high_users = [f"priority_{run_id}_high_{number:03d}" for number in range(50)]

    def register(user_id: str) -> None:
        status, _ = request(SERVICE_URL, "POST", "/devices", {
            "user_id": user_id,
            "token": f"token_{user_id}",
            "platform": "ios",
        })
        if status // 100 != 2:
            raise RuntimeError(f"registration returned HTTP {status}")

    with concurrent.futures.ThreadPoolExecutor(max_workers=64) as executor:
        list(executor.map(register, normal_users + high_users))

    occurred_at = dt.datetime.now(dt.timezone.utc).isoformat().replace("+00:00", "Z")

    def notify(event_id: str, user_id: str, priority: str) -> tuple[str, float]:
        status, _ = request(SERVICE_URL, "POST", "/notify", {
            "event_id": event_id,
            "recipient_user_id": user_id,
            "title": "Priority audit",
            "body": "Backlog bypass verification",
            "priority": priority,
            "occurred_at": occurred_at,
        })
        if status // 100 != 2:
            raise RuntimeError(f"notify returned HTTP {status}")
        return event_id, time.time()

    normal_work = [
        (f"priority_{run_id}_normal_event_{number:04d}", normal_users[number % len(normal_users)])
        for number in range(2000)
    ]
    with concurrent.futures.ThreadPoolExecutor(max_workers=256) as executor:
        list(executor.map(lambda item: notify(item[0], item[1], "normal"), normal_work))

    metrics = urlopen(SERVICE_URL + "/metrics", timeout=15).read().decode()
    pending = next(
        int(float(line.split()[1]))
        for line in metrics.splitlines()
        if line.startswith("deliveries_pending ")
    )
    if pending == 0:
        raise RuntimeError("normal backlog drained before high-priority injection")

    high_work = [
        (f"priority_{run_id}_high_event_{number:03d}", user_id)
        for number, user_id in enumerate(high_users)
    ]
    with concurrent.futures.ThreadPoolExecutor(max_workers=50) as executor:
        high_returned = dict(executor.map(lambda item: notify(item[0], item[1], "high"), high_work))

    diagnostics = {}
    deadline = time.monotonic() + 60
    while len(diagnostics) < len(high_work) and time.monotonic() < deadline:
        for event_id in high_returned.keys() - diagnostics.keys():
            _, event = request(SERVICE_URL, "GET", f"/events/{event_id}")
            if event["status"] in TERMINAL:
                diagnostics[event_id] = event
        time.sleep(0.2)
    if len(diagnostics) != len(high_work):
        raise RuntimeError("high-priority events did not become terminal")

    latencies = []
    for event_id, event in diagnostics.items():
        device = event["devices"][0]
        completed = device.get("confirmed_at") or device.get("accepted_by_gateway_at")
        if completed is None:
            raise RuntimeError(f"high-priority event {event_id} has no successful delivery time")
        timestamp = dt.datetime.fromisoformat(completed.replace("Z", "+00:00")).timestamp()
        latencies.append(max(0, timestamp - high_returned[event_id]))

    _, stats = request(GATEWAY_URL, "GET", "/_stats")
    high_ids = set(high_returned)
    successes = collections.Counter(
        (attempt["event_id"], attempt["token"])
        for attempt in stats["attempts"]
        if attempt.get("event_id") in high_ids and attempt["status"] == 202
    )
    duplicates = sum(count - 1 for count in successes.values() if count > 1)
    if len(successes) != len(high_work) or duplicates:
        raise RuntimeError(
            f"high-priority external results were incomplete or duplicated: pairs={len(successes)} duplicates={duplicates}"
        )

    print(
        f"priority backlog audit: normal_pending_at_injection={pending} high={len(high_work)}/{len(high_work)} "
        f"p50={percentile(latencies, 0.50) * 1000:.0f}ms "
        f"p95={percentile(latencies, 0.95) * 1000:.0f}ms "
        f"p99={percentile(latencies, 0.99) * 1000:.0f}ms duplicates=0"
    )


if __name__ == "__main__":
    main()
