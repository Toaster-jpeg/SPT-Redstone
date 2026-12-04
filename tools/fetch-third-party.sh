#!/usr/bin/env bash
# Downloads the runtime DLLs that the build packages but that are not kept in git, and checks each against its recorded
# sha256: the AMD FidelityFX DLLs from the official AMD FidelityFX SDK repository at the pinned v2.4.0 commit, and the
# Microsoft DirectX 12 Agility SDK runtime D3D12Core.dll 1.616.0 from Microsoft's NuGet package Microsoft.Direct3D.D3D12.
#
#   tools/fetch-third-party.sh
#
# Files already present with the right sha256 are not downloaded again.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd -P)
SDK=https://raw.githubusercontent.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/7539ae8b6568ad29ed78a753404351daf3b5cca7
BIN=Kits/FidelityFX/signedbin

# destination (relative to the repository root)                                         source path in the SDK   sha256
FILES="
native/ToastRT/third_party/fsr-sdk-2.4.0/signedbin/amd_fidelityfx_loader_dx12.dll         $BIN/amd_fidelityfx_loader_dx12.dll           e2191d3c0828be45eb8affd4e3ec0378f2293adc345b772a7170edcf3b021ecb
native/ToastRT/third_party/fsr-sdk-2.4.0/signedbin/amd_fidelityfx_denoiser_dx12.dll       $BIN/amd_fidelityfx_denoiser_dx12.dll         4ca5182d5c8a855441e0c82673716e4776f9afcfadfdb4225d2fc6113b0f853c
native/RedstoneFG/third_party/fsr-sdk-2.4.0-fg/$BIN/amd_fidelityfx_loader_dx12.dll        $BIN/amd_fidelityfx_loader_dx12.dll           e2191d3c0828be45eb8affd4e3ec0378f2293adc345b772a7170edcf3b021ecb
native/RedstoneFG/third_party/fsr-sdk-2.4.0-fg/$BIN/amd_fidelityfx_framegeneration_dx12.dll $BIN/amd_fidelityfx_framegeneration_dx12.dll e6843252f58b0341a0d80f6a20bc0d840643ee95bc48c22cac08745344577bb6
native/ToastRT/third_party/fsr-upscaler-2.4.0/amd_fidelityfx_upscaler_dx12.dll           $BIN/amd_fidelityfx_upscaler_dx12.dll         aad4fccccb29084a655f9a4f9f613bd22c8c03fb4a0f8840148cc6543b4ccace
"

echo "$FILES" | while read -r dest src sum; do
    [ -n "$dest" ] || continue
    out=$ROOT/$dest
    if [ -f "$out" ] && [ "$(sha256sum "$out" | cut -d' ' -f1)" = "$sum" ]; then
        echo "ok        $dest"; continue
    fi
    mkdir -p "$(dirname "$out")"
    curl -fsSL --retry 3 -o "$out.part" "$SDK/$src"
    got=$(sha256sum "$out.part" | cut -d' ' -f1)
    if [ "$got" != "$sum" ]; then
        rm -f "$out.part"; echo "sha256 mismatch for $src: got $got, expected $sum" >&2; exit 1
    fi
    mv "$out.part" "$out"
    echo "fetched   $dest"
done

# Microsoft DirectX 12 Agility SDK 1.616.0: D3D12Core.dll from the NuGet package (build/native/bin/x64/), into rt/D3D12/ at build time
AGI_OUT=$ROOT/native/ToastRT/third_party/agility-1.616.0/x64/D3D12Core.dll
AGI_SUM=83820d5eed8a35ad4ba1169d6b66545d3638225fc3f640702432360a38143bc5
if [ -f "$AGI_OUT" ] && [ "$(sha256sum "$AGI_OUT" | cut -d' ' -f1)" = "$AGI_SUM" ]; then
    echo "ok        native/ToastRT/third_party/agility-1.616.0/x64/D3D12Core.dll"
else
    TMP=$(mktemp -d); trap 'rm -rf "$TMP"' EXIT
    curl -fsSL --retry 3 -o "$TMP/agility.nupkg" https://www.nuget.org/api/v2/package/Microsoft.Direct3D.D3D12/1.616.0
    python3 -I -c 'import sys, zipfile; z = zipfile.ZipFile(sys.argv[1]); open(sys.argv[2], "wb").write(z.read("build/native/bin/x64/D3D12Core.dll"))' \
        "$TMP/agility.nupkg" "$TMP/D3D12Core.dll"
    got=$(sha256sum "$TMP/D3D12Core.dll" | cut -d' ' -f1)
    [ "$got" = "$AGI_SUM" ] || { echo "sha256 mismatch for D3D12Core.dll: got $got, expected $AGI_SUM" >&2; exit 1; }
    mkdir -p "$(dirname "$AGI_OUT")"; mv "$TMP/D3D12Core.dll" "$AGI_OUT"
    echo "fetched   native/ToastRT/third_party/agility-1.616.0/x64/D3D12Core.dll"
fi
