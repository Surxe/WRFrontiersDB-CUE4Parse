#!/usr/bin/env bash
# Fetch the Windows native library the exporter loads, into one directory.
# The release zip ships it next to the executable, so the export never downloads anything.
#
#   oodle-data-shared.dll  Oodle decompression (OodleUE release, same as CUE4Parse and the Linux build)
#
# Detex and SkiaSharp need nothing here: CUE4Parse embeds Detex.dll, and the single-file publish
# bundles SkiaSharp's Windows native.
#
# Usage: scripts/fetch-windows-natives.sh <output-dir>
# Needs curl, sha256sum, and unzip or Python (Git Bash on the Windows runner has no unzip, so the
# extract falls back to Python's zipfile). Everything is pinned below.
set -euo pipefail

OUT_DIR="${1:?usage: $0 <output-dir>}"

OODLE_RELEASE="2026-06-04-1357"
OODLE_ZIP_SHA256="37f816a3e8f5a65a11f6defc8c28c0508287602767741ba4803c6a21a62a877b"

mkdir -p "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

# --- Oodle ---
curl -sfL -o "$WORK/oodle.zip" \
    "https://github.com/WorkingRobot/OodleUE/releases/download/${OODLE_RELEASE}/clang-cl-x64-release.zip"
echo "${OODLE_ZIP_SHA256}  $WORK/oodle.zip" | sha256sum -c --quiet -
extract_one() {  # <zip> <member> <out-dir>: write one member, flattened, into out-dir
    if command -v unzip >/dev/null; then
        unzip -q -o -j "$1" "$2" -d "$3"
        return
    fi
    local py
    py="$(command -v python3 || command -v python)" || { echo "need unzip or python" >&2; exit 1; }
    "$py" -c 'import sys, zipfile, os
z, m, d = sys.argv[1:]
with zipfile.ZipFile(z) as f, open(os.path.join(d, os.path.basename(m)), "wb") as o:
    o.write(f.read(m))' "$1" "$2" "$3"
}
extract_one "$WORK/oodle.zip" "bin/oodle-data-shared.dll" "$OUT_DIR"

# --- Check: the file is a PE image ---
# Read the bytes first, then compare: no `cmd | grep -q` pipe under pipefail.
magic="$(od -An -tx1 -N2 "$OUT_DIR/oodle-data-shared.dll" | tr -d ' \n')"
[ "$magic" = 4d5a ] || { echo "not a Windows DLL: oodle-data-shared.dll" >&2; exit 1; }

echo "Windows natives written to $OUT_DIR:"
ls -l "$OUT_DIR/oodle-data-shared.dll"
