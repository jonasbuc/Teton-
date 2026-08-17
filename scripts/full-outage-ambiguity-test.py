#!/usr/bin/env python3
"""Exercise the irreducible failure domain where dispatcher and callback ingress are both down."""

import pathlib
import subprocess
import sys


subprocess.run(
    [
        sys.executable,
        str(pathlib.Path(__file__).with_name("crash-recovery-test.py")),
        "--full-outage",
    ],
    check=True,
)
