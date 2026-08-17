#!/usr/bin/env python3
"""Compare gateway timeout or dispatcher concurrency with the same shaped workload."""

import argparse
import os
import pathlib
import re
import subprocess
import sys
import time


INTERESTING_PREFIXES = (
    "submission wall time:",
    "successful valid pairs:",
    "duplicate successful accepts:",
    "per-device stream ordering violations:",
    "gateway acceptance latency:",
    "high priority latency:",
    "normal priority latency:",
    "instrumented averages:",
    "durable attempt outcomes:",
    "eventual:",
)


def parse_memory_mebibytes(value: str) -> float:
    number = float(re.search(r"[0-9.]+", value).group())
    if "GiB" in value:
        return number * 1024
    if "KiB" in value:
        return number / 1024
    return number


def sample_resources() -> tuple[float, float, int]:
    container_id = subprocess.run(
        ["docker", "compose", "ps", "-q", "notification-service"],
        check=False,
        capture_output=True,
        text=True,
    ).stdout.strip()
    stats = ""
    if container_id:
        stats = subprocess.run(
            [
                "docker", "stats", "--no-stream", "--format",
                "{{.CPUPerc}}|{{.MemUsage}}", container_id,
            ],
            check=False,
            capture_output=True,
            text=True,
        ).stdout.strip()
    cpu = memory = 0.0
    if stats:
        cpu_text, memory_text = stats.split("|", 1)
        cpu = float(cpu_text.rstrip("%"))
        memory = parse_memory_mebibytes(memory_text.split("/")[0].strip())
    connections_text = subprocess.run(
        [
            "docker", "compose", "exec", "-T", "postgres", "psql",
            "-At", "-U", "teton", "-d", "teton_notifications", "-c",
            "SELECT count(*) FROM pg_stat_activity WHERE datname = 'teton_notifications';",
        ],
        check=False,
        capture_output=True,
        text=True,
    ).stdout.strip()
    return cpu, memory, int(connections_text or 0)


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--axis", choices=("timeout", "concurrency"), required=True)
    parser.add_argument("--events", type=int, default=800)
    parser.add_argument("--users", type=int, default=500)
    parser.add_argument("--timeout-ms", type=int, default=5_000)
    parser.add_argument(
        "--values",
        help="optional comma-separated timeout or concurrency values for focused reruns",
    )
    args = parser.parse_args()
    if min(args.events, args.users, args.timeout_ms) < 1:
        parser.error("events, users, and timeout must be positive")

    values = (
        [int(value) for value in args.values.split(",")]
        if args.values
        else ([5_000, 8_000, 10_000, 12_000] if args.axis == "timeout" else [256, 512, 768, 1024])
    )
    if not values or min(values) < 1:
        parser.error("benchmark values must be positive")
    configurations = (
        [(timeout, 256) for timeout in values]
        if args.axis == "timeout"
        else [(args.timeout_ms, concurrency) for concurrency in values]
    )
    audit = pathlib.Path(__file__).with_name("load-audit.py")
    summaries = []
    for timeout_ms, concurrency in configurations:
        environment = os.environ.copy()
        environment.update({
            "GATEWAY_TIMEOUT_MS": str(timeout_ms),
            "WORKER_MAX_CONCURRENCY": str(concurrency),
            "WORKER_HIGH_RESERVED": str(max(1, concurrency // 8)),
            "WORKER_LEASE_SECONDS": str(max(20, timeout_ms // 1000 + 5)),
            "FAIL_5XX_RATE": "0.05",
            "DROP_RATE": "0.01",
            "TOKEN_EXPIRY_RATE": "0.02",
            "LATENCY_MAX_MS": "4000",
            "CALLBACK_DELAY_MS": "200",
        })
        print(
            f"\n--- benchmark timeout={timeout_ms}ms concurrency={concurrency} ---",
            flush=True,
        )
        subprocess.run(
            ["docker", "compose", "up", "-d", "--force-recreate", "notification-service"],
            check=True,
            env=environment,
        )
        process = subprocess.Popen(
            [
                sys.executable,
                str(audit),
                "--events", str(args.events),
                "--users", str(args.users),
                "--shape", "challenge",
                "--rps", "100",
                "--burst-rps", "300",
                "--duplicate-every", "20",
                "--eventual-timeout", "180",
                "--reset-database",
            ],
            env=environment,
            stdout=subprocess.PIPE,
            text=True,
        )
        peak_cpu = peak_memory = 0.0
        peak_connections = 0
        while process.poll() is None:
            cpu, memory, connections = sample_resources()
            peak_cpu = max(peak_cpu, cpu)
            peak_memory = max(peak_memory, memory)
            peak_connections = max(peak_connections, connections)
            time.sleep(1)
        output = process.communicate()[0]
        selected = [line for line in output.splitlines() if line.startswith(INTERESTING_PREFIXES)]
        print("\n".join(selected))
        print(
            f"peak resources: cpu={peak_cpu:.1f}% memory={peak_memory:.1f}MiB "
            f"postgres_connections={peak_connections}"
        )
        if process.returncode:
            print(output)
            raise RuntimeError(f"benchmark workload exited with {process.returncode}")
        summaries.append((timeout_ms, concurrency, peak_cpu, peak_memory, peak_connections, selected))

    print("\n=== benchmark comparison ===")
    for timeout_ms, concurrency, cpu, memory, connections, selected in summaries:
        gateway = next(line for line in selected if line.startswith("gateway acceptance latency:"))
        outcomes = next(line for line in selected if line.startswith("durable attempt outcomes:"))
        print(
            f"timeout={timeout_ms}ms concurrency={concurrency} cpu={cpu:.1f}% "
            f"memory={memory:.1f}MiB db_connections={connections}; {gateway}; {outcomes}"
        )


if __name__ == "__main__":
    main()
