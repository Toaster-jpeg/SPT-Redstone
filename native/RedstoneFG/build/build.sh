#!/usr/bin/env bash
# Builds RedstoneFG.dll, the frame generation library of SPT-Redstone, in the toolchain container (docker/toolchain).
#
#   native/RedstoneFG/build/build.sh [--out DIR] [--repro]
#
#   --out DIR   output folder, recreated on every build (default: native/RedstoneFG/out)
#   --repro     build a second time in a fresh folder and require a bit-identical DLL
#
# Output: RedstoneFG.dll, RedstoneFG.exports.txt, RedstoneFG.imports.txt, BUILDINFO.txt and
# fg/ = the runtime folder BepInEx/plugins/SPT-Redstone/fg/ (RedstoneFG.dll, AMD FidelityFX loader and frame generation
# DLL, AMD licence).
#
# Environment: REDSTONE_TOOLCHAIN_IMAGE (default spt-redstone-toolchain:1.5).
set -euo pipefail
export LC_ALL=C

HERE=$(cd "$(dirname "$0")" && pwd -P)
ROOT=$(dirname "$HERE")                                  # native/RedstoneFG
COMMON=$(dirname "$ROOT")/common                         # native/common
TP=$ROOT/third_party/fsr-sdk-2.4.0-fg
AL=$ROOT/third_party/antilag2-sdk-2.0.0a
COMPAT=$ROOT/third_party/compat
IMAGE=${REDSTONE_TOOLCHAIN_IMAGE:-spt-redstone-toolchain:1.5}
OUT=$ROOT/out; REPRO=0
while [ $# -gt 0 ]; do
    case "$1" in
        --out) OUT=$2; shift 2 ;;
        --repro) REPRO=1; shift ;;
        -h|--help) awk 'NR>1 && /^#/ {print; next} NR>1 {exit}' "$0"; exit 0 ;;
        *) echo "build.sh: unknown argument $1 (try --help)" >&2; exit 2 ;;
    esac
done
case "$OUT" in /*) ;; *) OUT=$(pwd -P)/$OUT ;; esac
for d in "$TP" "$AL" "$COMPAT"; do
    ( cd "$d" && sha256sum --quiet -c SHA256SUMS ) || {
        echo "build.sh: $d does not match its SHA256SUMS (run tools/fetch-third-party.sh first)" >&2; exit 1; }
done
docker image inspect "$IMAGE" >/dev/null 2>&1 || { echo "build.sh: Docker image $IMAGE not found (see docs/BUILDING.md)" >&2; exit 1; }

log() { printf '[redstonefg] %s\n' "$*"; }

build_once() {
    local W=$1
    rm -rf "$W"; mkdir -p "$W/src" "$W/out" "$W/tp"
    cp -rp "$ROOT/native" "$W/src/native"
    cp -rp "$TP/Kits" "$W/tp/"; cp -rp "$COMPAT" "$W/tp/compat"; chmod -R u+w "$W/tp"
    cp "$COMMON/seh_guard_x64.S" "$W/seh_guard_x64.S"
    local cpps=() f
    for f in "$W"/src/native/*.cpp; do cpps+=("/w/src/native/$(basename "$f")"); done
    docker run --rm --network none -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$W":/w -w /w "$IMAGE" sh -euc '
        build-dll /w/out/RedstoneFG.dll "$@" >/w/build-dll.log 2>&1 || { cat /w/build-dll.log; exit 1; }
        grep -v "^\[build-dll\]\|DLL Name" /w/build-dll.log || true
        llvm-readobj --coff-exports /w/out/RedstoneFG.dll | sed -n "s/^ *Name: //p" | LC_ALL=C sort > /w/out/RedstoneFG.exports.txt
        llvm-readobj --coff-imports /w/out/RedstoneFG.dll | sed -n "s/^ *Name: //p" > /w/out/RedstoneFG.imports.txt
        x86_64-w64-mingw32-g++-posix --version | head -1 > /w/out/gcc.version' sh \
        "${cpps[@]}" /w/seh_guard_x64.S -D_WINDOWS -I/w/src/native -I/w/tp/compat \
        -I/w/tp/Kits/FidelityFX/api/include -I/w/tp/Kits/FidelityFX/framegeneration/include </dev/null
}

WORK=$OUT.work
build_once "$WORK/a"
E=$WORK/a/out/RedstoneFG.exports.txt; I=$WORK/a/out/RedstoneFG.imports.txt
diff <(grep -v '^\s*\(#\|$\)' "$ROOT/native/EXPORTS.txt" | sort) "$E" \
    || { echo "build.sh: export table differs from native/EXPORTS.txt (< expected, > built)" >&2; exit 1; }
log "exports ($(wc -l < "$E")) match native/EXPORTS.txt"
# No graphics DLL may be a static import: RedstoneFG is loaded before Unity creates its device and loads dxgi.dll and
# d3d12.dll itself at run time.
ALLOW="KERNEL32.dll msvcrt.dll USER32.dll ADVAPI32.dll ole32.dll"
bad=0
while read -r dll; do
    ok=0; for a in $ALLOW; do [ "${dll,,}" = "${a,,}" ] && ok=1; done
    [ $ok = 1 ] || { echo "build.sh: unexpected import $dll" >&2; bad=1; }
done < "$I"
[ $bad = 0 ] || exit 1
log "imports OK: $(tr '\n' ' ' < "$I")"
if [ $REPRO = 1 ]; then
    build_once "$WORK/b"
    cmp "$WORK/a/out/RedstoneFG.dll" "$WORK/b/out/RedstoneFG.dll" || { echo "build.sh: two builds differ" >&2; exit 1; }
    log "reproducible: two fresh builds are bit-identical"
fi
rm -rf "$OUT"; mkdir -p "$OUT/fg"
cp "$WORK/a/out/"{RedstoneFG.dll,RedstoneFG.exports.txt,RedstoneFG.imports.txt} "$OUT/"
cp "$OUT/RedstoneFG.dll" "$TP/Kits/FidelityFX/signedbin/amd_fidelityfx_loader_dx12.dll" \
   "$TP/Kits/FidelityFX/signedbin/amd_fidelityfx_framegeneration_dx12.dll" "$OUT/fg/"
cp "$TP/Kits/FidelityFX/docs/license.md" "$OUT/fg/LICENSE-AMD-FidelityFX.txt"
chmod u+w "$OUT"/fg/*
{
    echo "RedstoneFG $(sed -n 's/^#define RFG_VERSION "\([^"]*\)".*/\1/p' "$ROOT/native/RfgInternal.h") build"
    echo "image: $IMAGE $(docker image inspect -f '{{.Id}}' "$IMAGE")"
    echo "gcc: $(cat "$WORK/a/out/gcc.version")"
    echo "AMD FidelityFX SDK v2.4.0 (commit 7539ae8b6568ad29ed78a753404351daf3b5cca7); AMD Anti-Lag 2 SDK v2.0.0a (commit 390aa4a8)"
    echo "reproducibility check: $([ $REPRO = 1 ] && echo passed || echo not run)"
    echo
    ( cd "$OUT" && find RedstoneFG.dll fg -type f | sort | xargs sha256sum )
} > "$OUT/BUILDINFO.txt"
rm -rf "$WORK"
log "OK $OUT/RedstoneFG.dll sha256 $(sha256sum "$OUT/RedstoneFG.dll" | cut -d' ' -f1)"
