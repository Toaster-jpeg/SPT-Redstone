#!/usr/bin/env bash
# Builds RedstoneFG.Preloader.dll (the BepInEx preloader patcher that loads RedstoneFG.dll early) with the .NET SDK
# container against the game's BepInEx assemblies.
#
#   GAME_DIR=/path/to/SPT preloader/build.sh [--out DIR]
#
#   GAME_DIR   the SPT game folder (read-only). Needs BepInEx/core/BepInEx.dll and BepInEx/core/Mono.Cecil.dll.
#   --out DIR  output folder (default: preloader/out)
#
# Without Docker: dotnet build RedstoneFG.Preloader.csproj -c Release -p:GameDir=<game folder> (.NET SDK 10).
# Environment: REDSTONE_DOTNET_IMAGE (default: the pinned mcr.microsoft.com/dotnet/sdk:10.0 image below).
set -euo pipefail
export LC_ALL=C
HERE=$(cd "$(dirname "$0")" && pwd -P)
IMAGE=${REDSTONE_DOTNET_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0@sha256:2b1e13a22e46b55117f9cdb4b38e73172de08a30370166c8227d06cdaff82473}
OUT=$HERE/out
while [ $# -gt 0 ]; do
    case "$1" in
        --out) OUT=$2; shift 2 ;;
        -h|--help) awk 'NR>1 && /^#/ {print; next} NR>1 {exit}' "$0"; exit 0 ;;
        *) echo "build.sh: unknown argument $1 (try --help)" >&2; exit 2 ;;
    esac
done
case "$OUT" in /*) ;; *) OUT=$(pwd -P)/$OUT ;; esac
: "${GAME_DIR:?set GAME_DIR to the SPT game folder (BepInEx/core is needed)}"
GAME_DIR=$(cd "$GAME_DIR" && pwd -P)
for f in BepInEx/core/BepInEx.dll BepInEx/core/Mono.Cecil.dll; do
    [ -f "$GAME_DIR/$f" ] || { echo "build.sh: $GAME_DIR/$f not found" >&2; exit 1; }
done

W=$OUT.work; rm -rf "$W" "$OUT"; mkdir -p "$W" "$OUT"
cp -p "$HERE/RedstoneFGPreloader.cs" "$HERE/RedstoneFG.Preloader.csproj" "$W/"
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
    -v "$W":/src -v "$GAME_DIR":/game:ro "$IMAGE" \
    sh -c "cd /src && dotnet build RedstoneFG.Preloader.csproj -c Release -p:GameDir=/game -o /src/bin-out" </dev/null
cp "$W/bin-out/RedstoneFG.Preloader.dll" "$OUT/"
rm -rf "$W"
echo "[preloader] OK $OUT/RedstoneFG.Preloader.dll sha256 $(sha256sum "$OUT/RedstoneFG.Preloader.dll" | cut -d' ' -f1)"
