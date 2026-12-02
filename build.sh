#!/usr/bin/env bash
# Builds Sift 2 on Linux or macOS (Rust engine + Avalonia app).
#
# Usage:
#   ./build.sh               run all tests, then build
#   ./build.sh --test-only   run the Rust and .NET tests and stop
#   ./build.sh --no-test     skip the tests
#   ./build.sh --rid <rid>   target runtime (default: this machine: linux-x64, osx-arm64, ...)
#
# Needs Rust (cargo) and the .NET SDK 8+. Output:
#   dist/app/<rid>/            Sift + sift-engine, self-contained
#   dist/Sift-<rid>.tar.gz     the same, archived (keeps the executable bits)
# The Windows installer is built by build.bat.

set -euo pipefail
cd "$(dirname "$0")"

TEST_ONLY=0
NO_TEST=0
RID=""
while [ $# -gt 0 ]; do
    case "$1" in
        --test-only) TEST_ONLY=1 ;;
        --no-test)   NO_TEST=1 ;;
        --rid)       shift; RID="${1:?--rid needs a value}" ;;
        -h|--help)   sed -n '2,14p' "$0"; exit 0 ;;
        *)           echo "Unknown option: $1" >&2; exit 2 ;;
    esac
    shift
done

if [ -z "$RID" ]; then
    case "$(uname -s)-$(uname -m)" in
        Linux-x86_64)            RID=linux-x64 ;;
        Linux-aarch64|Linux-arm64) RID=linux-arm64 ;;
        Darwin-arm64)            RID=osx-arm64 ;;
        Darwin-x86_64)           RID=osx-x64 ;;
        *) echo "Unsupported platform; pass --rid" >&2; exit 2 ;;
    esac
fi
VERSION="$(tr -d '[:space:]' < VERSION)"
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1

if [ "$NO_TEST" -eq 0 ]; then
    (cd rust && cargo test --workspace --release)
    dotnet test app/Sift.sln -c Release
    echo
    echo "All tests passed."
fi
[ "$TEST_ONLY" -eq 1 ] && exit 0

(cd rust && cargo build --release)

OUT="dist/app/$RID"
rm -rf "$OUT" "dist/Sift-$RID.tar.gz"
dotnet publish app/src/Sift.App -c Release -r "$RID" --self-contained -p:Version="$VERSION" -o "$OUT"
cp rust/target/release/sift-engine "$OUT/"
chmod +x "$OUT/sift-engine" "$OUT/Sift"
rm -f "$OUT"/*.pdb
tar -C "$OUT" -czf "dist/Sift-$RID.tar.gz" .

echo
echo "Done. Folder build: $OUT  Archive: dist/Sift-$RID.tar.gz"
