# RedstoneFG third-party files

Each folder has a `SHA256SUMS`; `build/build.sh` checks it before every build. Do not edit these files.

## `fsr-sdk-2.4.0-fg/`: AMD FidelityFX SDK 2.4.0 (FSR frame generation 4.0.2, frame generation swap chain for DX12 4.0.0)

Source: https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK, tag `v2.4.0` = commit
`7539ae8b6568ad29ed78a753404351daf3b5cca7`. Paths are as in the SDK.

| File | Notes |
|---|---|
| `Kits/FidelityFX/api/include/**` | ffx-api headers (DX12 parts only) |
| `Kits/FidelityFX/framegeneration/include/**` | frame generation headers (DX12 parts only) |
| `Kits/FidelityFX/signedbin/amd_fidelityfx_framegeneration_dx12.dll` | AMD-signed. Not in git: `tools/fetch-third-party.sh` |
| `Kits/FidelityFX/signedbin/amd_fidelityfx_loader_dx12.dll` | AMD-signed, the same file as ToastRT's loader. Not in git: `tools/fetch-third-party.sh` |
| `Kits/FidelityFX/docs/license.md` | ships as `fg/LICENSE-AMD-FidelityFX.txt` |

Licence: both DLLs are in the MIT-licensed file list of `license.md` and may be redistributed with that notice, which
ships next to them in `fg/`.

## `antilag2-sdk-2.0.0a/`: AMD Anti-Lag 2 SDK v2.0.0a

Source: https://github.com/GPUOpen-LibrariesAndSDKs/AntiLag2-SDK commit `390aa4a8c8655d0ae6e90079db2c85e103a96da3`
(MIT, `LICENSE.txt`). Header-only, kept for reference: the D3D11 and D3D12 functions are reimplemented in
`native/Log.cpp` with the same logic and structure layouts, because MinGW cannot bind the header's `__uuidof` on a
`MIDL_INTERFACE` declared inside a namespace. The driver side is part of the AMD driver (`amdxc64.dll`); nothing ships.

## `compat/rt_d3d12_extra.h`

The same file as `native/ToastRT/third_party/compat/rt_d3d12_extra.h` (SPT-Redstone's own declarations; see that
folder's README).
