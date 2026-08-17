#!/usr/bin/env python3
"""Repeat the external per-device ordering verifier under a concurrent submission burst."""

import argparse
import os
import pathlib
import subprocess
import sys


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--runs", type=int, default=10)
    parser.add_argument("--events", type=int, default=200)
    parser.add_argument("--users", type=int, default=20)
    args = parser.parse_args()
    if min(args.runs, args.events, args.users) < 1:
        parser.error("runs, events, and users must be positive")

    compose_environment = os.environ.copy()
    compose_environment.update({
        "FAIL_5XX_RATE": "0",
        "DROP_RATE": "0",
        "TOKEN_EXPIRY_RATE": "0",
        "LATENCY_MAX_MS": "250",
        "CALLBACK_DELAY_MS": "50",
    })
    subprocess.run(
        ["docker", "compose", "up", "-d", "--force-recreate", "mock-gateway"],
        check=True,
        env=compose_environment,
    )

    audit = pathlib.Path(__file__).with_name("load-audit.py")
    for run in range(1, args.runs + 1):
        print(f"\n--- external ordering run {run}/{args.runs} ---", flush=True)
        subprocess.run(
            [
                sys.executable,
                str(audit),
                "--events", str(args.events),
                "--users", str(args.users),
                "--shape", "saturation",
                "--duplicate-every", "10",
                "--eventual-timeout", "60",
                "--measurement-window", "1",
                "--reset-database",
            ],
            check=True,
            env=compose_environment,
        )

    print(
        f"external per-device ordering audit: {args.runs}/{args.runs} runs passed "
        "with zero duplicate accepts and zero ordering violations"
    )


if __name__ == "__main__":
    main()
