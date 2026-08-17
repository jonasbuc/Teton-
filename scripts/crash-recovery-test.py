#!/usr/bin/env python3
"""Hard-kill the service during active work and verify durable, duplicate-free recovery."""

import collections
import argparse
import json
import os
import subprocess
import time
from urllib.error import URLError
from urllib.request import Request, urlopen


SERVICE_URL = "http://localhost:9090"
CALLBACK_URL = "http://localhost:9091"
GATEWAY_URL = "http://localhost:9000"
TERMINAL = {"completed", "completed_no_devices", "completed_with_errors"}


def request(
    method: str,
    path: str,
    payload: dict | None = None,
    base_url: str = SERVICE_URL,
) -> tuple[int, dict]:
    data = json.dumps(payload).encode() if payload is not None else None
    call = Request(
        base_url + path,
        data=data,
        method=method,
        headers={"Content-Type": "application/json"},
    )
    with urlopen(call, timeout=10) as response:
        body = response.read()
        return response.status, json.loads(body) if body else {}


def wait_ready(base_url: str = SERVICE_URL, timeout: int = 90) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            status, _ = request("GET", "/health/ready", base_url=base_url)
            if status == 200:
                return
        except (URLError, ConnectionError):
            pass
        time.sleep(1)
    raise RuntimeError("service did not become ready")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--full-outage",
        action="store_true",
        help="also stop callback ingress and report, rather than reject, external ambiguity",
    )
    args = parser.parse_args()
    compose_environment = os.environ.copy()
    compose_environment.update({
        "FAIL_5XX_RATE": "0",
        "DROP_RATE": "0",
        "TOKEN_EXPIRY_RATE": "0",
        "LATENCY_MAX_MS": "1000",
        "CALLBACK_DELAY_MS": "200",
    })
    subprocess.run(
        [
            "docker", "compose", "up", "-d", "--build",
            "postgres", "mock-gateway", "callback-ingress", "notification-service",
        ],
        check=True,
        env=compose_environment,
    )
    wait_ready()
    wait_ready(CALLBACK_URL)
    request("POST", "/_reset", base_url=GATEWAY_URL)
    event_ids = []
    expected_pairs = set()
    event_sequence = {}
    for user in range(1, 11):
        user_id = f"crash_user_{user:02d}"
        request("POST", "/devices", {
            "user_id": user_id,
            "token": f"crash_token_{user:02d}",
            "platform": "ios",
        })
        for event in range(5):
            event_id = f"crash_{int(time.time())}_{user:02d}_{event:02d}"
            event_ids.append(event_id)
            expected_pairs.add((event_id, f"crash_token_{user:02d}"))
            event_sequence[event_id] = event
            request("POST", "/notify", {
                "event_id": event_id,
                "recipient_user_id": user_id,
                "title": "Crash recovery test",
                "body": "Durable notification test",
                "priority": "high" if event == 4 else "normal",
                "occurred_at": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
            })

    time.sleep(0.2)
    subprocess.run(["docker", "compose", "kill", "-s", "KILL", "notification-service"], check=True)
    if args.full_outage:
        subprocess.run(["docker", "compose", "kill", "-s", "KILL", "callback-ingress"], check=True)
        # Keep every confirmation writer unavailable while already-scheduled callbacks fire.
        time.sleep(1.5)
    else:
        wait_ready(CALLBACK_URL)
    restart_services = ["docker", "compose", "up", "-d", "notification-service"]
    if args.full_outage:
        restart_services.append("callback-ingress")
    subprocess.run(
        restart_services,
        check=True,
        env=compose_environment,
    )
    wait_ready()
    wait_ready(CALLBACK_URL)

    pending = set(event_ids)
    diagnostics = {}
    deadline = time.monotonic() + 90
    while pending and time.monotonic() < deadline:
        for event_id in list(pending):
            _, event = request("GET", f"/events/{event_id}")
            if event["status"] in TERMINAL:
                pending.remove(event_id)
                diagnostics[event_id] = event
        time.sleep(0.5)

    if pending:
        raise RuntimeError(f"events did not recover: {sorted(pending)}")

    _, gateway_stats = request("GET", "/_stats", base_url=GATEWAY_URL)
    relevant_attempts = [
        attempt for attempt in gateway_stats["attempts"]
        if attempt.get("event_id") in diagnostics
    ]
    successful_counts = collections.Counter(
        (attempt["event_id"], attempt["token"])
        for attempt in relevant_attempts
        if attempt["status"] == 202
    )
    duplicate_successes = {
        pair: count for pair, count in successful_counts.items() if count > 1
    }
    inappropriate = []
    for event_id, token in expected_pairs:
        device = diagnostics[event_id]["devices"][0]
        if (event_id, token) in successful_counts:
            if device["status"] not in {"accepted", "confirmed"}:
                inappropriate.append((event_id, token, device["status"]))
        elif device["status"] != "expired":
            inappropriate.append((event_id, token, device["status"]))
    if inappropriate:
        raise RuntimeError(f"unexpected terminal delivery states: {inappropriate}")

    accepted_by_token: dict[str, list[tuple[int, float]]] = collections.defaultdict(list)
    for attempt in relevant_attempts:
        if attempt["status"] == 202:
            accepted_by_token[attempt["token"]].append(
                (event_sequence[attempt["event_id"]], attempt["received_at"])
            )
    ordering_violations = 0
    for accepted in accepted_by_token.values():
        by_sequence = sorted(accepted)
        ordering_violations += sum(
            current[1] < previous[1]
            for previous, current in zip(by_sequence, by_sequence[1:])
        )
    if ordering_violations and not args.full_outage:
        raise RuntimeError(f"gateway ordering violations after crash: {ordering_violations}")

    if duplicate_successes and not args.full_outage:
        raise RuntimeError(f"duplicate gateway accepts after crash: {duplicate_successes}")

    print(
        f"{'whole-system' if args.full_outage else 'dispatcher-only'} kill -9 recovery: "
        f"{len(event_ids)}/{len(event_ids)} terminal, "
        f"{len(successful_counts)} unique successful pairs, "
        f"{sum(count - 1 for count in successful_counts.values() if count > 1)} duplicate accepts, "
        f"{ordering_violations} ordering violations"
    )


if __name__ == "__main__":
    main()
