#!/usr/bin/env bash
# Builds SPT-Redstone.dll (the BepInEx plugin) with the .NET SDK container against the game's own assemblies.
#
#   GAME_DIR=/path/to/SPT plugin/build.sh [--out DIR]
#
#   GAME_DIR   the SPT game folder (read-only). Needs EscapeFromTarkov_Data/Managed/*.dll and BepInEx/core/*.dll.
#              Game assemblies are only referenced, never copied into the output.
#   --out DIR  output folder (default: plugin/out)
#
# Without Docker: dotnet build SPT-Redstone.csproj -c Release -p:GameDir=<game folder> (.NET SDK 10).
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
: "${GAME_DIR:?set GAME_DIR to the SPT game folder (EscapeFromTarkov_Data/Managed and BepInEx/core are needed)}"
GAME_DIR=$(cd "$GAME_DIR" && pwd -P)
for f in EscapeFromTarkov_Data/Managed/Assembly-CSharp.dll BepInEx/core/BepInEx.dll BepInEx/core/0Harmony.dll; do
    [ -f "$GAME_DIR/$f" ] || { echo "build.sh: $GAME_DIR/$f not found" >&2; exit 1; }
done

# The project is copied to a fresh folder so that obj/ and bin/ never end up in the source tree.
W=$OUT.work; rm -rf "$W" "$OUT"; mkdir -p "$W" "$OUT"
cp -rp "$HERE/src" "$HERE/SPT-Redstone.csproj" "$W/"
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
    -v "$W":/src -v "$GAME_DIR":/game:ro "$IMAGE" \
    sh -c "cd /src && dotnet build SPT-Redstone.csproj -c Release -p:GameDir=/game -o /src/bin-out" </dev/null
cp "$W/bin-out/SPT-Redstone.dll" "$OUT/"
rm -rf "$W"
echo "[plugin] OK $OUT/SPT-Redstone.dll sha256 $(sha256sum "$OUT/SPT-Redstone.dll" | cut -d' ' -f1)"
