"""Run every tests/test_*.py as its own process and report pass/fail.

    python tools/run_tests.py

Each test file runs with QT_QPA_PLATFORM=offscreen so the Qt tests need no display.
Exit code is 0 only when every test file passes.
"""

import glob
import os
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def main():
    env = dict(os.environ, QT_QPA_PLATFORM="offscreen")
    files = sorted(glob.glob(os.path.join(ROOT, "tests", "test_*.py")))
    if not files:
        print("No test files found in tests/")
        return 1

    failed = []
    for path in files:
        name = os.path.relpath(path, ROOT)
        start = time.monotonic()
        proc = subprocess.run(
            [sys.executable, path], cwd=ROOT, env=env,
            capture_output=True, text=True,
        )
        elapsed = time.monotonic() - start
        if proc.returncode == 0:
            print(f"PASS  {name} ({elapsed:.1f}s)")
            continue
        failed.append(name)
        print(f"FAIL  {name} ({elapsed:.1f}s, exit code {proc.returncode})")
        output = (proc.stdout + proc.stderr).rstrip()
        for line in output.splitlines():
            print(f"      {line}")

    print()
    print(f"{len(files) - len(failed)} passed, {len(failed)} failed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
