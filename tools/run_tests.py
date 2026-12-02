"""Run every tests/test_*.py as its own process and report pass/fail.

    python tools/run_tests.py

Each test file runs with QT_QPA_PLATFORM=offscreen so the Qt tests need no display.
Output is streamed as it happens, so a CI log shows how far a file got. A file
that runs longer than SIFT_TEST_TIMEOUT seconds (default 300) dumps the stack
of every thread (faulthandler) and fails, instead of hanging the job.
Exit code is 0 only when every test file passes.
"""

import glob
import os
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TIMEOUT = float(os.environ.get("SIFT_TEST_TIMEOUT", "300"))

# Runs the test file as __main__ with a watchdog armed.
BOOT = (
    "import faulthandler, runpy, sys\n"
    "faulthandler.dump_traceback_later({timeout}, exit=True)\n"
    "sys.argv = [{path!r}]\n"
    "sys.path.insert(0, {dir!r})\n"
    "runpy.run_path({path!r}, run_name='__main__')\n"
)


def run_file(path: str, env: dict) -> int:
    code = BOOT.format(timeout=TIMEOUT, path=path, dir=os.path.dirname(path))
    proc = subprocess.Popen(
        [sys.executable, "-u", "-X", "faulthandler", "-c", code], cwd=ROOT, env=env,
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace",
    )
    for line in proc.stdout:
        print(f"      {line.rstrip()}", flush=True)
    try:
        return proc.wait(timeout=TIMEOUT + 60)
    except subprocess.TimeoutExpired:        # watchdog didn't fire (stuck in C): kill it
        proc.kill()
        proc.wait()
        print("      killed: no exit after the timeout", flush=True)
        return -9


def main():
    env = dict(os.environ, QT_QPA_PLATFORM="offscreen", PYTHONUNBUFFERED="1")
    files = sorted(glob.glob(os.path.join(ROOT, "tests", "test_*.py")))
    if not files:
        print("No test files found in tests/")
        return 1

    failed = []
    for path in files:
        name = os.path.relpath(path, ROOT)
        print(f"RUN   {name}", flush=True)
        start = time.monotonic()
        code = run_file(path, env)
        elapsed = time.monotonic() - start
        if code == 0:
            print(f"PASS  {name} ({elapsed:.1f}s)", flush=True)
        else:
            failed.append(name)
            print(f"FAIL  {name} ({elapsed:.1f}s, exit code {code})", flush=True)

    print()
    print(f"{len(files) - len(failed)} passed, {len(failed)} failed")
    if failed:
        print("failed: " + ", ".join(failed))
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
