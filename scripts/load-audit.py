#!/usr/bin/env python3
"""Run a 10k-scale black-box audit using only public APIs plus gateway test statistics."""

import argparse
import collections
import concurrent.futures
import datetime as dt
import json
import math
import subprocess
import time
import uuid
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen


TERMINAL_EVENTS = {"completed", "completed_no_devices", "completed_with_errors"}


def request(
    base_url: str,
    method: str,
    path: str,
    payload: dict | None = None,
    timeout: float = 15,
) -> tuple[int, dict, float]:
    data = json.dumps(payload).encode() if payload is not None else None
    call = Request(
        base_url.rstrip("/") + path,
        data=data,
        method=method,
        headers={"Content-Type": "application/json"},
    )
    started = time.monotonic()
    try:
        with urlopen(call, timeout=timeout) as response:
            body = response.read()
            return response.status, json.loads(body) if body else {}, time.monotonic() - started
    except HTTPError as error:
        return error.code, {}, time.monotonic() - started
    except (URLError, OSError):
        return 0, {}, time.monotonic() - started


def percentile(values: list[float], percentile_value: float) -> float | None:
    if not values:
        return None
    ordered = sorted(values)
    index = min(len(ordered) - 1, math.ceil(len(ordered) * percentile_value) - 1)
    return ordered[index]


def format_percentiles(values: list[float]) -> str:
    if not values:
        return "n/a"
    return "p50={:.0f}ms p95={:.0f}ms p99={:.0f}ms".format(
        percentile(values, 0.50) * 1000,
        percentile(values, 0.95) * 1000,
        percentile(values, 0.99) * 1000,
    )


def parse_timestamp(value: str | None) -> float | None:
    if not value:
        return None
    return dt.datetime.fromisoformat(value.replace("Z", "+00:00")).timestamp()


def metric_value(metrics: str, name: str) -> int:
    for line in metrics.splitlines():
        if line.startswith(name + " "):
            return int(float(line.split()[1]))
    raise RuntimeError(f"metric {name} was not present")


def metric_average(metrics: str, name: str) -> float | None:
    values = {}
    for suffix in ("count", "sum"):
        metric_name = f"{name}_{suffix}"
        for line in metrics.splitlines():
            if line.startswith(metric_name + " "):
                values[suffix] = float(line.split()[1])
                break
    if values.get("count", 0) == 0:
        return None
    return values["sum"] / values["count"]


def format_average(seconds: float | None) -> str:
    return "n/a" if seconds is None else f"{seconds * 1000:.0f}ms average"


def wait_ready(service_url: str, timeout: float = 90) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        status, _, _ = request(service_url, "GET", "/health/ready", timeout=3)
        if status == 200:
            return
        time.sleep(1)
    raise RuntimeError("notification service did not become ready")


def clean_database() -> None:
    subprocess.run(
        ["docker", "compose", "stop", "notification-service", "callback-ingress"],
        check=True,
    )
    # /_reset clears recorded state but cannot terminate gateway handler threads
    # that are still simulating a 31-second dropped request from a previous run.
    # Recreate the developer gateway so benchmark trials are independent.
    subprocess.run(
        ["docker", "compose", "up", "-d", "--force-recreate", "mock-gateway"],
        check=True,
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
    )


def submission_offset(number: int, args: argparse.Namespace) -> float:
    if args.shape == "saturation":
        return 0
    if args.shape == "steady":
        return number / args.rps

    steady_events = args.rps * args.steady_seconds
    burst_events = args.burst_rps * args.burst_seconds
    events_per_cycle = steady_events + burst_events
    cycle, remainder = divmod(number, events_per_cycle)
    offset = cycle * (args.steady_seconds + args.burst_seconds)
    if remainder < steady_events:
        return offset + remainder / args.rps
    return offset + args.steady_seconds + (remainder - steady_events) / args.burst_rps


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--service-url", default="http://localhost:9090")
    parser.add_argument("--gateway-url", default="http://localhost:9000")
    parser.add_argument("--events", type=int, default=10_000)
    parser.add_argument("--users", type=int, default=500)
    parser.add_argument("--rps", type=int, default=300)
    parser.add_argument("--shape", choices=("steady", "challenge", "saturation"), default="steady")
    parser.add_argument("--burst-rps", type=int, default=300)
    parser.add_argument("--steady-seconds", type=int, default=5)
    parser.add_argument("--burst-seconds", type=int, default=1)
    parser.add_argument("--duplicate-every", type=int, default=20)
    parser.add_argument("--workers", type=int, default=256)
    parser.add_argument("--eventual-timeout", type=int, default=240)
    parser.add_argument("--measurement-window", type=float, default=5)
    parser.add_argument("--reset-database", action="store_true")
    args = parser.parse_args()
    if min(
        args.events,
        args.users,
        args.rps,
        args.burst_rps,
        args.steady_seconds,
        args.burst_seconds,
        args.measurement_window,
    ) < 1:
        parser.error("events, users, rates, and shape durations must be positive")

    if args.reset_database:
        clean_database()
    wait_ready(args.service_url)
    status, _, _ = request(args.gateway_url, "POST", "/_reset")
    if status != 200:
        raise RuntimeError(f"gateway reset returned HTTP {status}")

    run_id = uuid.uuid4().hex[:10]
    users: dict[str, list[str]] = {}
    registrations = []
    for user_number in range(1, args.users + 1):
        user_id = f"audit_{run_id}_user_{user_number:04d}"
        device_count = 1 + ((user_number - 1) % 3)
        tokens = [f"audit_{run_id}_token_{user_number:04d}_{device}" for device in range(1, device_count + 1)]
        users[user_id] = tokens
        for device, token in enumerate(tokens):
            registrations.append((user_id, token, ("ios", "android", "web")[device]))

    def register(registration: tuple[str, str, str]) -> None:
        user_id, token, platform = registration
        response, _, _ = request(
            args.service_url,
            "POST",
            "/devices",
            {"user_id": user_id, "token": token, "platform": platform},
        )
        if response // 100 != 2:
            raise RuntimeError(f"device registration returned HTTP {response}")

    with concurrent.futures.ThreadPoolExecutor(max_workers=64) as executor:
        list(executor.map(register, registrations))

    user_ids = list(users)
    events = []
    expected_pairs = set()
    event_metadata = {}
    user_sequence = collections.Counter()
    occurred_at = dt.datetime.now(dt.timezone.utc).isoformat().replace("+00:00", "Z")
    for number in range(args.events):
        user_id = user_ids[number % len(user_ids)]
        user_sequence[user_id] += 1
        event_id = f"audit_{run_id}_event_{number:05d}"
        event = {
            "event_id": event_id,
            "recipient_user_id": user_id,
            "title": "Load audit",
            "body": "Durable notification load audit",
            "priority": "high" if number % 20 == 19 else "normal",
            "occurred_at": occurred_at,
        }
        events.append(event)
        event_metadata[event_id] = (
            user_id,
            user_sequence[user_id],
            users[user_id],
            event["priority"],
        )
        expected_pairs.update((event_id, token) for token in users[user_id])

    def submit(event: dict) -> tuple[str, int, float, float]:
        response, _, latency = request(args.service_url, "POST", "/notify", event)
        return event["event_id"], response, latency, time.time()

    futures = []
    submission_started = time.monotonic()
    with concurrent.futures.ThreadPoolExecutor(max_workers=args.workers) as executor:
        for number, event in enumerate(events):
            target = submission_started + submission_offset(number, args)
            remaining = target - time.monotonic()
            if remaining > 0:
                time.sleep(remaining)
            futures.append(executor.submit(submit, event))
            if args.duplicate_every > 0 and number % args.duplicate_every == 0:
                futures.append(executor.submit(submit, event))
        submissions = [future.result() for future in futures]
    submission_elapsed = time.monotonic() - submission_started

    notify_returned_at: dict[str, float] = {}
    notify_latencies = []
    accepted_submissions = 0
    rejected_submissions = 0
    errored_submissions = 0
    accepted_event_ids = set()
    for event_id, response, latency, returned_at in submissions:
        notify_latencies.append(latency)
        if 200 <= response < 300:
            accepted_submissions += 1
            accepted_event_ids.add(event_id)
            notify_returned_at[event_id] = min(returned_at, notify_returned_at.get(event_id, returned_at))
        elif response == 0:
            errored_submissions += 1
        else:
            rejected_submissions += 1

    time.sleep(args.measurement_window)
    with urlopen(args.service_url.rstrip("/") + "/metrics", timeout=15) as response:
        metrics_after_window = response.read().decode()
    pending_after_window = metric_value(metrics_after_window, "deliveries_pending")

    drain_started = time.monotonic()
    deadline = drain_started + args.eventual_timeout
    while time.monotonic() < deadline:
        with urlopen(args.service_url.rstrip("/") + "/metrics", timeout=15) as response:
            metrics = response.read().decode()
        if metric_value(metrics, "deliveries_pending") == 0:
            break
        time.sleep(1)
    eventual_seconds = time.monotonic() - drain_started
    eventual_pending = metric_value(metrics, "deliveries_pending")

    def diagnostic(event_id: str) -> tuple[str, dict]:
        response, body, _ = request(args.service_url, "GET", f"/events/{event_id}")
        if response != 200:
            raise RuntimeError(f"diagnostic for {event_id} returned HTTP {response}")
        return event_id, body

    with concurrent.futures.ThreadPoolExecutor(max_workers=64) as executor:
        diagnostics = dict(executor.map(diagnostic, accepted_event_ids))

    _, gateway_stats, _ = request(args.gateway_url, "GET", "/_stats", timeout=60)
    attempts = [attempt for attempt in gateway_stats["attempts"] if attempt.get("event_id") in event_metadata]
    successful_counts = collections.Counter(
        (attempt["event_id"], attempt["token"])
        for attempt in attempts
        if attempt["status"] == 202
    )
    expired_tokens = set(gateway_stats["expired_tokens"])
    valid_pairs = {pair for pair in expected_pairs if pair[1] not in expired_tokens}
    successful_pairs = set(successful_counts)
    delivered_valid_pairs = valid_pairs & successful_pairs
    duplicate_successes = sum(count - 1 for count in successful_counts.values() if count > 1)
    missing_valid_pairs = valid_pairs - successful_pairs

    stream_success_windows: dict[tuple[str, str], tuple[float, float]] = {}
    success_times: dict[tuple[str, str], list[float]] = collections.defaultdict(list)
    for attempt in attempts:
        if attempt["status"] == 202:
            success_times[(attempt["event_id"], attempt["token"])].append(attempt["received_at"])
    for pair, timestamps in success_times.items():
        stream_success_windows[pair] = (min(timestamps), max(timestamps))
    ordering_violations = 0
    events_by_stream: dict[tuple[str, str], list[tuple[int, str]]] = collections.defaultdict(list)
    for event_id, (user_id, _, tokens, _) in event_metadata.items():
        sequence = diagnostics[event_id]["sequence"]
        for token in tokens:
            if (event_id, token) in stream_success_windows:
                events_by_stream[(user_id, token)].append((sequence, event_id))
    for (_, stream_token), stream_events in events_by_stream.items():
        ordered = sorted(stream_events)
        for previous, current in zip(ordered, ordered[1:]):
            if (
                stream_success_windows[(current[1], stream_token)][0]
                < stream_success_windows[(previous[1], stream_token)][1]
            ):
                ordering_violations += 1

    gateway_acceptance_latencies = []
    confirmation_latencies = []
    gateway_acceptance_by_priority: dict[str, list[float]] = collections.defaultdict(list)
    confirmation_by_priority: dict[str, list[float]] = collections.defaultdict(list)
    within_slo = 0
    measured_valid_pairs = 0
    terminal_events = 0
    durable_attempt_outcomes = collections.Counter()
    for event_id, event in diagnostics.items():
        if event["status"] in TERMINAL_EVENTS:
            terminal_events += 1
        returned_at = notify_returned_at[event_id]
        for device in event["devices"]:
            durable_attempt_outcomes.update(attempt["outcome"] for attempt in device["attempts"])
            pair = (
                event_id,
                next(token for token in event_metadata[event_id][2] if token.endswith(device["token"][-4:])),
            )
            if pair not in valid_pairs:
                continue
            priority = event_metadata[event_id][3]
            measured_valid_pairs += 1
            accepted_at = parse_timestamp(device.get("accepted_by_gateway_at"))
            confirmed_at = parse_timestamp(device.get("confirmed_at"))
            if accepted_at is not None:
                latency = max(0, accepted_at - returned_at)
                gateway_acceptance_latencies.append(latency)
                gateway_acceptance_by_priority[priority].append(latency)
            if confirmed_at is not None:
                latency = max(0, confirmed_at - returned_at)
                confirmation_latencies.append(latency)
                confirmation_by_priority[priority].append(latency)
            completed_at = confirmed_at if confirmed_at is not None else accepted_at
            if completed_at is not None and completed_at - returned_at <= 5:
                within_slo += 1

    print("\n=== black-box notification audit ===")
    print(
        f"configuration: events={args.events} users={args.users} devices=1-3 "
        f"shape={args.shape} rps={args.rps} burst_rps={args.burst_rps} "
        f"duplicate_every={args.duplicate_every} workers={args.workers}"
    )
    print(f"submission wall time: {submission_elapsed:.1f}s")
    print(
        f"HTTP submissions: {len(submissions)} accepted={accepted_submissions} "
        f"rejected={rejected_submissions} errored={errored_submissions}"
    )
    print(f"unique accepted events: {len(accepted_event_ids)}/{args.events}")
    print(f"/notify latency: {format_percentiles(notify_latencies)}")
    print(f"expected pairs: {len(expected_pairs)} valid after expiry: {len(valid_pairs)}")
    print(
        f"successful valid pairs: {len(delivered_valid_pairs)} "
        f"({100 * len(delivered_valid_pairs) / max(1, len(valid_pairs)):.2f}%)"
    )
    print(f"duplicate successful accepts: {duplicate_successes}")
    print(f"per-device stream ordering violations: {ordering_violations}")
    print(f"gateway acceptance latency: {format_percentiles(gateway_acceptance_latencies)}")
    print(f"confirmed end-to-end latency: {format_percentiles(confirmation_latencies)}")
    for priority in ("high", "normal"):
        print(
            f"{priority} priority latency: "
            f"gateway={format_percentiles(gateway_acceptance_by_priority[priority])} "
            f"confirmed={format_percentiles(confirmation_by_priority[priority])}"
        )
    print(
        "instrumented averages: "
        f"acceptance-to-first-claim={format_average(metric_average(metrics, 'acceptance_to_first_attempt_seconds'))} "
        f"claim-to-gateway-start={format_average(metric_average(metrics, 'claim_to_gateway_start_seconds'))} "
        f"gateway-request={format_average(metric_average(metrics, 'gateway_request_duration_seconds'))} "
        f"retry-wait={format_average(metric_average(metrics, 'retry_wait_seconds'))} "
        f"gateway-acceptance-to-callback={format_average(metric_average(metrics, 'gateway_acceptance_to_callback_seconds'))}"
    )
    print(
        "durable attempt outcomes: "
        + " ".join(
            f"{outcome}={count}"
            for outcome, count in sorted(durable_attempt_outcomes.items())
        )
    )
    print(
        f"within 5s: {within_slo}/{measured_valid_pairs} "
        f"({100 * within_slo / max(1, measured_valid_pairs):.2f}%)"
    )
    print(f"pending after {args.measurement_window:g}s: {pending_after_window}")
    print(
        f"eventual: pending={eventual_pending} terminal_events={terminal_events}/{len(accepted_event_ids)} "
        f"additional_wait={eventual_seconds:.1f}s missing_valid_pairs={len(missing_valid_pairs)}"
    )
    if duplicate_successes:
        print("duplicate evidence (sanitized):")
        for event_id, token in sorted(pair for pair, count in successful_counts.items() if count > 1):
            device = next(
                item
                for item in diagnostics[event_id]["devices"]
                if token.endswith(item["token"][-4:])
            )
            gateway_timestamps = sorted(success_times[(event_id, token)])
            attempt_evidence = [
                {
                    "attempt": item["attempt_number"],
                    "started_at": item["started_at"],
                    "completed_at": item.get("completed_at"),
                    "outcome": item["outcome"],
                    "http_status": item.get("http_status"),
                    "duration_ms": item.get("duration_ms"),
                    "error_category": item.get("error_category"),
                }
                for item in device["attempts"]
            ]
            print(
                f"  event={event_id} token_suffix={token[-4:]} "
                f"gateway_202_at={gateway_timestamps} callback_confirmed_at={device.get('confirmed_at')} "
                f"durable_attempts={attempt_evidence} root_cause=late-success-after-local-timeout"
            )

    if len(accepted_event_ids) != args.events or rejected_submissions or errored_submissions:
        raise RuntimeError("not every unique event was durably accepted")
    if eventual_pending or terminal_events != len(accepted_event_ids):
        raise RuntimeError("the durable queue did not reach terminal state")
    if missing_valid_pairs:
        raise RuntimeError(f"{len(missing_valid_pairs)} valid pairs never reached gateway acceptance")
    if duplicate_successes:
        raise RuntimeError(f"observed {duplicate_successes} duplicate successful gateway accepts")
    if ordering_violations:
        raise RuntimeError(f"observed {ordering_violations} per-device stream ordering violations")


if __name__ == "__main__":
    main()
