#!/usr/bin/env bash
# Builds ToastRT.dll, the native ray tracing library of SPT-Redstone, in the toolchain container (docker/toolchain).
#
#   native/ToastRT/build/build.sh [--out DIR] [--repro]
#
#   --out DIR   output folder, recreated on every build (default: native/ToastRT/out)
#   --repro     build a second time in a fresh folder and require bit-identical results
#
# Steps: shaders/*.hlsl -> signed cs_6_6 DXIL (one kernel per "// @entry NAME" line, CSMain if there is none) ->
# C headers (build/bin2h.py); shaders/d3d11/*.hlsl -> shader model 5 DXBC for the D3D11 passes (vkd3d-compiler, one blob
# per "// @d3d11 PROFILE ENTRY" line, PROFILE = cs_5_0 / vs_5_0 / ps_5_0) -> gen/d3d11pass_shaders.h (build/dxbc2h.py,
# which checks the DXBC checksum D3D11 validates) -> native/*.cpp compiled and linked into ToastRT.dll (MinGW-w64, static
# C++ runtime, stripped, no PE timestamp) -> export and import table checks.
#
# Output: ToastRT.dll, ToastRT.exports.txt, ToastRT.imports.txt, shaders/*.dxil, shaders/d3d11/*.dxbc, gen/*.h,
# BUILDINFO.txt and
# rt/ = the runtime folder BepInEx/plugins/SPT-Redstone/rt/ (ToastRT.dll, AMD FidelityFX loader, Ray Regeneration
# denoiser and FSR upscaler, AMD licence; D3D12/ = the Microsoft Agility SDK runtime D3D12Core.dll 1.616.0 and its licence,
# the one Agility folder of ray tracing, FSR 4 and frame generation).
#
# Environment: REDSTONE_TOOLCHAIN_IMAGE (default spt-redstone-toolchain:1.5).
set -euo pipefail
export LC_ALL=C

HERE=$(cd "$(dirname "$0")" && pwd -P)
ROOT=$(dirname "$HERE")                                  # native/ToastRT
COMMON=$(dirname "$ROOT")/common                         # native/common
TP=$ROOT/third_party/fsr-sdk-2.4.0
UPS=$ROOT/third_party/fsr-upscaler-2.4.0                 # amd_fidelityfx_upscaler_dx12.dll (SDK 2.4.0) -> rt/
AGI=$ROOT/third_party/agility-1.616.0                    # x64/D3D12Core.dll 1.616.0 -> rt/D3D12/
UPH=$ROOT/third_party/ffx-upscale-2.4.0                  # ffx_upscale.h/.hpp (the FSR 4 upscaling path, native/Fsr.cpp)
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
for d in "$TP" "$COMPAT" "$UPS" "$AGI"; do
    ( cd "$d" && sha256sum --quiet -c SHA256SUMS ) || {
        echo "build.sh: $d does not match its SHA256SUMS (run tools/fetch-third-party.sh first)" >&2; exit 1; }
done
# ffx_upscale.h carries one documented include edit (SOURCE.txt): .hpp against SHA256SUMS, the edited .h against SHA256SUMS.local
( cd "$UPH" && grep -v ' ffx_upscale.h$' SHA256SUMS | sha256sum --quiet -c && sha256sum --quiet -c SHA256SUMS.local ) \
    || { echo "build.sh: $UPH does not match SHA256SUMS / SHA256SUMS.local" >&2; exit 1; }
docker image inspect "$IMAGE" >/dev/null 2>&1 || { echo "build.sh: Docker image $IMAGE not found (see docs/BUILDING.md)" >&2; exit 1; }
docker run --rm --network none "$IMAGE" sh -c 'command -v vkd3d-compiler' >/dev/null 2>&1 || {
    echo "build.sh: Docker image $IMAGE has no vkd3d-compiler (an image from before 1.5): rebuild it from docker/toolchain" >&2; exit 1; }

log() { printf '[toastrt] %s\n' "$*"; }
tool() { docker run --rm --network none -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$1":/w -w /w "$IMAGE" "${@:2}"; }

# build_once WORK: the whole build happens inside WORK, mounted at /w in the container.
build_once() {
    local W=$1
    rm -rf "$W"; mkdir -p "$W/src/native" "$W/src/shaders" "$W/dxil" "$W/dxbc" "$W/gen" "$W/out" "$W/tp"
    cp -rp "$ROOT"/native/. "$W/src/native/"
    cp -rp "$ROOT"/shaders/. "$W/src/shaders/"
    cp -rp "$TP/Kits" "$W/tp/"; cp -rp "$COMPAT" "$W/tp/compat"; cp -rp "$UPH" "$W/tp/ffxup"; chmod -R u+w "$W/tp"
    cp "$COMMON/seh_guard_x64.S" "$W/seh_guard_x64.S"

    # 1. shaders
    local jobs="" pairs=() f base e entries
    for f in "$W"/src/shaders/*.hlsl; do
        base=$(basename "$f" .hlsl)
        [[ "$base" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]] || { echo "build.sh: shader file name $base is not a C identifier" >&2; exit 1; }
        entries=$(sed -n 's#^[[:space:]]*//[[:space:]]*@entry[[:space:]]\+\([A-Za-z_][A-Za-z0-9_]*\).*#\1#p' "$f")
        [ -n "$entries" ] || entries=CSMain
        for e in $entries; do
            jobs+="$base $e"$'\n'; pairs+=("${base}_${e}=$W/dxil/${base}_${e}.dxil")
        done
    done
    printf '%s' "$jobs" > "$W/shaders.jobs"
    tool "$W" bash -euc '
        export PATH=$PATH:/opt/dxc/bin
        while read -r base e; do
          dxc -nologo -T cs_6_6 -E "$e" -HV 2021 -O3 -Qstrip_debug -Qstrip_reflect -validator-version 1.8 -I src/shaders \
              "src/shaders/$base.hlsl" -Fo "dxil/${base}_${e}.dxil"
          dxv "dxil/${base}_${e}.dxil" >/dev/null || { echo "dxv failed: ${base}_${e}"; exit 1; }
          echo "  dxc ${base}.hlsl:$e ($(stat -c %s "dxil/${base}_${e}.dxil") bytes)"
        done < shaders.jobs' </dev/null
    python3 -I "$HERE/bin2h.py" "$W/gen" "${pairs[@]}"

    # 1b. D3D11 shaders: one vkd3d-compiler call per "// @d3d11 PROFILE ENTRY" line, blob name = ENTRY
    local d11jobs="" d11pairs=() prof
    for f in "$W"/src/shaders/d3d11/*.hlsl; do
        [ -e "$f" ] || continue
        while read -r prof e; do
            d11jobs+="$(basename "$f") $prof $e"$'\n'; d11pairs+=("$e=$W/dxbc/$e.dxbc")
        done < <(sed -n 's#^[[:space:]]*//[[:space:]]*@d3d11[[:space:]]\+\([a-z]s_5_0\)[[:space:]]\+\([A-Za-z_][A-Za-z0-9_]*\).*#\1 \2#p' "$f")
    done
    if [ -n "$d11jobs" ]; then
        printf '%s' "$d11jobs" > "$W/d3d11.jobs"
        tool "$W" bash -euc '
            while read -r file prof e; do
              vkd3d-compiler -x hlsl -b dxbc-tpf -p "$prof" -e "$e" -o "dxbc/$e.dxbc" "src/shaders/d3d11/$file"
              echo "  vkd3d-compiler $prof d3d11/$file:$e ($(stat -c %s "dxbc/$e.dxbc") bytes)"
            done < d3d11.jobs' </dev/null
        python3 -I "$HERE/dxbc2h.py" "$W/gen/d3d11pass_shaders.h" "${d11pairs[@]}"
    fi

    # 2. native code. build-dll = g++ -std=c++17 -O2 -shared -static -static-libgcc -static-libstdc++ ...
    #    -Wl,--no-insert-timestamp -s (docker/toolchain/build-dll.sh)
    local cpps=()
    for f in "$W"/src/native/*.cpp; do cpps+=("/w/src/native/$(basename "$f")"); done
    tool "$W" sh -euc '
        build-dll /w/out/ToastRT.dll "$@" >/w/build-dll.log 2>&1 || { cat /w/build-dll.log; exit 1; }
        grep -v "^\[build-dll\]\|DLL Name" /w/build-dll.log || true
        llvm-readobj --coff-exports /w/out/ToastRT.dll | sed -n "s/^ *Name: //p" | LC_ALL=C sort > /w/out/ToastRT.exports.txt
        llvm-readobj --coff-imports /w/out/ToastRT.dll | sed -n "s/^ *Name: //p" > /w/out/ToastRT.imports.txt
        x86_64-w64-mingw32-g++-posix --version | head -1 > /w/out/gcc.version' sh \
        "${cpps[@]}" /w/seh_guard_x64.S \
        -D_WINDOWS -I/w/src/native -I/w/gen -I/w/tp/compat \
        -I/w/tp/Kits/FidelityFX/api/include -I/w/tp/Kits/FidelityFX/denoisers/include -I/w/tp/ffxup </dev/null
}

WORK=$OUT.work
build_once "$WORK/a"

# 3. checks: the export table must match native/EXPORTS.txt, and only system DLLs may be imported (the AMD loader is
#    loaded at run time by full path).
E=$WORK/a/out/ToastRT.exports.txt; I=$WORK/a/out/ToastRT.imports.txt
diff <(grep -v '^\s*\(#\|$\)' "$ROOT/native/EXPORTS.txt" | sort) "$E" \
    || { echo "build.sh: export table differs from native/EXPORTS.txt (< expected, > built)" >&2; exit 1; }
log "exports ($(wc -l < "$E")) match native/EXPORTS.txt"
ALLOW="KERNEL32.dll msvcrt.dll d3d12.dll dxgi.dll d3d11.dll USER32.dll ADVAPI32.dll ole32.dll"
bad=0
while read -r dll; do
    ok=0; for a in $ALLOW; do [ "${dll,,}" = "${a,,}" ] && ok=1; done
    [ $ok = 1 ] || { echo "build.sh: unexpected import $dll" >&2; bad=1; }
done < "$I"
[ $bad = 0 ] || exit 1
log "imports OK: $(tr '\n' ' ' < "$I")"

if [ $REPRO = 1 ]; then
    build_once "$WORK/b"
    ( cd "$WORK/a" && find out dxil dxbc gen -type f ! -name '*.log' | sort | xargs sha256sum ) > "$WORK/a.sums"
    ( cd "$WORK/b" && find out dxil dxbc gen -type f ! -name '*.log' | sort | xargs sha256sum ) > "$WORK/b.sums"
    diff "$WORK/a.sums" "$WORK/b.sums" || { echo "build.sh: two builds differ (see above)" >&2; exit 1; }
    log "reproducible: two fresh builds are bit-identical"
fi

# 4. publish
rm -rf "$OUT"; mkdir -p "$OUT/shaders/d3d11" "$OUT/gen" "$OUT/rt"
cp "$WORK/a/out/ToastRT.dll" "$WORK/a/out/ToastRT.exports.txt" "$WORK/a/out/ToastRT.imports.txt" "$OUT/"
cp "$WORK/a/dxil/"* "$OUT/shaders/"
cp "$WORK/a/dxbc/"* "$OUT/shaders/d3d11/" 2>/dev/null || true
cp "$WORK/a/gen/"* "$OUT/gen/"
cp "$OUT/ToastRT.dll" "$TP/signedbin/amd_fidelityfx_loader_dx12.dll" "$TP/signedbin/amd_fidelityfx_denoiser_dx12.dll" \
   "$TP/LICENSE-AMD-FidelityFX.txt" "$UPS/amd_fidelityfx_upscaler_dx12.dll" "$OUT/rt/"
mkdir -p "$OUT/rt/D3D12"
cp "$AGI/x64/D3D12Core.dll" "$AGI/LICENSE-Agility-SDK.txt" "$OUT/rt/D3D12/"
chmod -R u+w "$OUT"/rt
{
    echo "ToastRT $(sed -n 's/^#define TRT_VERSION "\([^"]*\)".*/\1/p' "$ROOT/native/RtInternal.h") build"
    echo "image: $IMAGE $(docker image inspect -f '{{.Id}}' "$IMAGE")"
    echo "gcc: $(cat "$WORK/a/out/gcc.version")"
    echo "dxc: -T cs_6_6 -HV 2021 -O3 -Qstrip_debug -Qstrip_reflect -validator-version 1.8"
    echo "vkd3d-compiler: $(tool "$WORK/a" vkd3d-compiler --version 2>&1 | head -1); -x hlsl -b dxbc-tpf"
    echo "AMD FidelityFX SDK v2.4.0 (commit 7539ae8b6568ad29ed78a753404351daf3b5cca7)"
    echo "reproducibility check: $([ $REPRO = 1 ] && echo passed || echo not run)"
    echo
    ( cd "$OUT" && find ToastRT.dll shaders rt -type f | sort | xargs sha256sum )
} > "$OUT/BUILDINFO.txt"
rm -rf "$WORK"
log "OK $OUT/ToastRT.dll sha256 $(sha256sum "$OUT/ToastRT.dll" | cut -d' ' -f1)"
