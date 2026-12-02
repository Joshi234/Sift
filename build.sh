#!/usr/bin/env bash
# Builds Sift on Linux or macOS:
#   dist/portable/Sift      single-file build
#   dist/app/Sift/          folder build
#
# Usage:
#   ./build.sh               create .venv if needed, run tests, build both
#   ./build.sh --test-only   run the tests and stop before PyInstaller
#   ./build.sh --no-venv     use the current python3 instead of .venv
#
# Requires Python 3.10+. The Windows installer is still built by build.bat.

set -euo pipefail
cd "$(dirname "$0")"

TEST_ONLY=0
USE_VENV=1
for arg in "$@"; do
    case "$arg" in
        --test-only) TEST_ONLY=1 ;;
        --no-venv)   USE_VENV=0 ;;
        -h|--help)   sed -n '2,8p' "$0"; exit 0 ;;
        *)           echo "Unknown option: $arg" >&2; exit 2 ;;
    esac
done

if [ "$USE_VENV" -eq 1 ]; then
    if [ ! -d .venv ]; then
        python3 -m venv .venv
    fi
    # shellcheck disable=SC1091
    . .venv/bin/activate
fi

python3 -m pip install --upgrade pip >/dev/null
python3 -m pip install -r requirements.txt pyinstaller

# Every tests/test_*.py, each with a watchdog: a hung test dumps its stack and
# fails instead of blocking the build (see tools/run_tests.py).
python3 tools/run_tests.py
echo
echo "All tests passed."

if [ "$TEST_ONLY" -eq 1 ]; then
    exit 0
fi

SIFT_MODE=onefile python3 -m PyInstaller sift.spec --noconfirm --clean --distpath dist/portable
SIFT_MODE=onedir python3 -m PyInstaller sift.spec --noconfirm --distpath dist/app

echo
echo "Done. Portable build: dist/portable/Sift  Folder build: dist/app/Sift/"
