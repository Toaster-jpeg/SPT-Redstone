#!/usr/bin/env bash
# Builds every part of SPT-Redstone and assembles the release folder and zip.
#
#   GAME_DIR=/path/to/SPT ./build.sh [--out DIR] [--repro] [--skip-image]
#
#   GAME_DIR          the SPT game folder (read-only): EscapeFromTarkov_Data/Managed and BepInEx/core are referenced by
#                     the C# projects. Nothing from it is copied into the output.
#   --out DIR         output folder (default: dist)
#   --repro           build the native DLLs twice and require bit-identical results
#   --skip-image      do not (re)build the toolchain image; it must already exist
#
# Needs Docker, bash, python3 and the AMD and Microsoft runtime DLLs (tools/fetch-third-party.sh). See docs/BUILDING.md.
#
# Output (in --out):
#   SPT-Redstone/BepInEx/...      the release layout, ready to copy into the game folder
#   SPT-Redstone-<version>.zip    the same as a zip (fixed timestamps, sorted entries)
#   SHA256SUMS.txt                sha256 of every file in the release
set -euo pipefail
export LC_ALL=C
ROOT=$(cd "$(dirname "$0")" && pwd -P)
OUT=$ROOT/dist; REPRO=(); SKIP_IMAGE=0
while [ $# -gt 0 ]; do
    case "$1" in
        --out) OUT=$2; shift 2 ;;
        --repro) REPRO=(--repro); shift ;;
        --skip-image) SKIP_IMAGE=1; shift ;;
        -h|--help) awk 'NR>1 && /^#/ {print; next} NR>1 {exit}' "$0"; exit 0 ;;
        *) echo "build.sh: unknown argument $1 (try --help)" >&2; exit 2 ;;
    esac
done
case "$OUT" in /*) ;; *) OUT=$(pwd -P)/$OUT ;; esac
: "${GAME_DIR:?set GAME_DIR to the SPT game folder}"
export GAME_DIR
log() { printf '[build] %s\n' "$*"; }

# 1. FSR 4 runs in ToastRT.dll since 1.3: its AMD upscaler and the Agility runtime come with ToastRT's rt/ folder, checked by
#    native/ToastRT/build/build.sh against third_party/*/SHA256SUMS.

# 2. toolchain image
IMAGE=${REDSTONE_TOOLCHAIN_IMAGE:-spt-redstone-toolchain:1.5}
export REDSTONE_TOOLCHAIN_IMAGE=$IMAGE
if [ $SKIP_IMAGE = 0 ] && ! docker image inspect "$IMAGE" >/dev/null 2>&1; then
    log "building the toolchain image $IMAGE"
    docker build -t "$IMAGE" "$ROOT/docker/toolchain"
fi

# 3. parts
B=$OUT/parts; rm -rf "$OUT"; mkdir -p "$B"
bash "$ROOT/native/ToastRT/build/build.sh" --out "$B/ToastRT" "${REPRO[@]}"
bash "$ROOT/native/RedstoneFG/build/build.sh" --out "$B/RedstoneFG" "${REPRO[@]}"
bash "$ROOT/plugin/build.sh" --out "$B/plugin"
bash "$ROOT/preloader/build.sh" --out "$B/preloader"

# 4. release layout
VERSION=$(sed -n 's#.*<Version>\(.*\)</Version>.*#\1#p' "$ROOT/plugin/SPT-Redstone.csproj" | head -1)
R=$OUT/SPT-Redstone; P=$R/BepInEx/plugins/SPT-Redstone
mkdir -p "$R/BepInEx/patchers" "$P/rt" "$P/fg"
cp "$B/plugin/SPT-Redstone.dll" "$P/"
cp "$ROOT/package/README.txt" "$P/README.txt"
cp "$ROOT/LICENSE" "$P/LICENSE.txt"
cp "$ROOT/THIRD-PARTY-NOTICES.md" "$P/"
cp -r "$B/ToastRT/rt/." "$P/rt/"   # ToastRT.dll, AMD loader / denoiser / upscaler, AMD licence, D3D12/ (Agility runtime + licence)
for f in ToastRT.dll amd_fidelityfx_upscaler_dx12.dll D3D12/D3D12Core.dll D3D12/LICENSE-Agility-SDK.txt; do
    [ -f "$P/rt/$f" ] || { echo "build.sh: rt/$f missing from the ToastRT build" >&2; exit 1; }
done
cp "$B/RedstoneFG/fg/"* "$P/fg/"
cp "$B/preloader/RedstoneFG.Preloader.dll" "$R/BepInEx/patchers/"
find "$R" -type d -exec chmod 755 {} +; find "$R" -type f -exec chmod 644 {} +

( cd "$R" && find BepInEx -type f | sort | xargs sha256sum ) > "$OUT/SHA256SUMS.txt"
python3 -I - "$R" "$OUT/SPT-Redstone-$VERSION.zip" <<'PY'
import os, sys, zipfile
root, out = sys.argv[1], sys.argv[2]
paths = []
for dp, ds, fs in os.walk(root):
    for n in fs:
        paths.append(os.path.relpath(os.path.join(dp, n), root).replace(os.sep, "/"))
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
    for rel in sorted(paths):
        info = zipfile.ZipInfo(rel, date_time=(2026, 1, 1, 0, 0, 0))
        info.external_attr = 0o644 << 16
        info.compress_type = zipfile.ZIP_DEFLATED
        with open(os.path.join(root, rel), "rb") as f:
            z.writestr(info, f.read())
PY
log "release folder: $R"
log "zip: $OUT/SPT-Redstone-$VERSION.zip ($(du -h "$OUT/SPT-Redstone-$VERSION.zip" | cut -f1))"
cat "$OUT/SHA256SUMS.txt"
