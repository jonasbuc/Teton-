#!/usr/bin/env python3
"""Hard-kill the service during active work and verify recovery via its public API."""

import json
import subprocess
import time
from urllib.error import URLError
from urllib.request import Request, urlopen


SERVICE_URL = "http://localhost:9090"
TERMINAL = {"completed", "completed_no_devices", "completed_with_errors"}


def request(method: str, path: str, payload: dict | None = None) -> tuple[int, dict]:
    data = json.dumps(payload).encode() if payload is not None else None
    call = Request(
        SERVICE_URL + path,
        data=data,
        method=method,
        headers={"Content-Type": "application/json"},
    )
    with urlopen(call, timeout=10) as response:
        body = response.read()
        return response.status, json.loads(body) if body else {}


def wait_ready(timeout: int = 90) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            status, _ = request("GET", "/health/ready")
            if status == 200:
                return
        except (URLError, ConnectionError):
            pass
        time.sleep(1)
    raise RuntimeError("service did not become ready")


def main() -> None:
    subprocess.run(
        ["docker", "compose", "up", "-d", "--build", "postgres", "mock-gateway", "notification-service"],
        check=True,
    )
    wait_ready()
    event_ids = []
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
    subprocess.run(["docker", "compose", "up", "-d", "notification-service"], check=True)
    wait_ready()

    pending = set(event_ids)
    deadline = time.monotonic() + 90
    while pending and time.monotonic() < deadline:
        for event_id in list(pending):
            _, event = request("GET", f"/events/{event_id}")
            if event["status"] in TERMINAL:
                pending.remove(event_id)
        time.sleep(0.5)

    if pending:
        raise RuntimeError(f"events did not recover: {sorted(pending)}")
    print(f"all {len(event_ids)} events reached terminal state after kill -9 and restart")


if __name__ == "__main__":
    main()
