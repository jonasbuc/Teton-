#!/usr/bin/env python3
"""Register deterministic development devices through the public service API."""

import argparse
import concurrent.futures
import json
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen


def register(service_url: str, user_id: str, token: str, platform: str) -> None:
    payload = json.dumps({
        "user_id": user_id,
        "token": token,
        "platform": platform,
    }).encode()
    request = Request(
        service_url.rstrip("/") + "/devices",
        data=payload,
        method="POST",
        headers={"Content-Type": "application/json"},
    )
    try:
        with urlopen(request, timeout=10) as response:
            if response.status // 100 != 2:
                raise RuntimeError(f"registration returned HTTP {response.status}")
    except (HTTPError, URLError) as error:
        raise RuntimeError(f"failed to register {token}: {error}") from error


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--service-url", default="http://localhost:9090")
    parser.add_argument("--users", type=int, required=True)
    parser.add_argument("--start", type=int, default=1)
    parser.add_argument("--devices-per-user", type=int, default=2)
    parser.add_argument("--user-prefix", default="user_")
    parser.add_argument("--pad-width", type=int, default=4)
    parser.add_argument("--workers", type=int, default=32)
    args = parser.parse_args()
    if args.users < 1 or args.devices_per_user < 1:
        parser.error("users and devices-per-user must be positive")

    platforms = ("ios", "android", "web")
    registrations = []
    for number in range(args.start, args.start + args.users):
        suffix = str(number).zfill(args.pad_width)
        user_id = f"{args.user_prefix}{suffix}"
        for device in range(1, args.devices_per_user + 1):
            registrations.append((
                args.service_url,
                user_id,
                f"test_{user_id}_{device}",
                platforms[(device - 1) % len(platforms)],
            ))

    with concurrent.futures.ThreadPoolExecutor(max_workers=args.workers) as executor:
        futures = [executor.submit(register, *item) for item in registrations]
        for future in concurrent.futures.as_completed(futures):
            future.result()
    print(f"registered {len(registrations)} devices across {args.users} users")


if __name__ == "__main__":
    main()
