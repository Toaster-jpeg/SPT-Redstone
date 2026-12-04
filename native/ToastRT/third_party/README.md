# ToastRT third-party files

Each folder has a `SHA256SUMS`; `build/build.sh` checks it before every build. Do not edit these files; add a new
versioned folder instead. The DLLs are not kept in git: `tools/fetch-third-party.sh` downloads them from the official
sources below and checks every sha256.

## `fsr-sdk-2.4.0/`: AMD FidelityFX SDK 2.4.0 (ffx-api, FSR Ray Regeneration 1.2.1)

Source: https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK, tag `v2.4.0` = commit
`7539ae8b6568ad29ed78a753404351daf3b5cca7`. Paths below `Kits/` are as in the SDK.

| File | Notes |
|---|---|
| `Kits/FidelityFX/api/include/**` | ffx-api headers (C and C++, DX12) |
| `Kits/FidelityFX/denoisers/include/**` | FSR Ray Regeneration headers (`FFX_DENOISER_VERSION` 1.2.1) |
| `signedbin/amd_fidelityfx_loader_dx12.dll` | SDK `Kits/FidelityFX/signedbin/`, AMD-signed, FileVersion 2.3.0.4555. Not in git: `tools/fetch-third-party.sh` |
| `signedbin/amd_fidelityfx_denoiser_dx12.dll` | SDK `Kits/FidelityFX/signedbin/`, AMD-signed, "AMD FSR Ray Regeneration" 1.2.1.4555. Not in git: `tools/fetch-third-party.sh` |
| `LICENSE-AMD-FidelityFX.txt` | SDK `Kits/FidelityFX/docs/license.md` |

Licence: both DLLs and the headers are in the MIT-licensed file list of `LICENSE-AMD-FidelityFX.txt`; they may be
redistributed with that notice, which ships next to them in `rt/`. Nothing outside that list is used.

## `ffx-upscale-2.4.0/`: FSR upscaler headers

`ffx_upscale.h` / `ffx_upscale.hpp` from the same SDK commit, `Kits/FidelityFX/upscalers/include/` (MIT). One include path
in `ffx_upscale.h` is shortened (see `SOURCE.txt`), so the edited file is checked against `SHA256SUMS.local`. Build only.

## `fsr-upscaler-2.4.0/`: AMD FSR 4 upscaler

`amd_fidelityfx_upscaler_dx12.dll` (FSR 4 upscaler 4.1.2) from the same SDK commit, `Kits/FidelityFX/signedbin/`,
AMD-signed, MIT. Ships in `rt/` next to the loader, which takes its providers from its own folder. Not in git:
`tools/fetch-third-party.sh`.

## `agility-1.616.0/`: Microsoft DirectX 12 Agility SDK runtime 1.616.0

`x64/D3D12Core.dll` from the NuGet package `Microsoft.Direct3D.D3D12` 1.616.0 (`build/native/bin/x64/`), and the package's
`LICENSE.txt` as `LICENSE-Agility-SDK.txt`. Both ship unchanged in `rt/D3D12/`. Not in git: `tools/fetch-third-party.sh`.

## `compat/rt_d3d12_extra.h`

SPT-Redstone's own header. MinGW-w64 12's `d3d12.h` lacks `ID3D12SDKConfiguration1` and `ID3D12DeviceFactory` (needed for
`CreateDeviceFactory`); this header declares them from Microsoft's public documentation (its comment lists the sources).
Only MinGW-w64's own `d3d12.h` is on the include path.

## Run-time notes

- The DLLs import the Microsoft Visual C++ 2015-2022 x64 runtime (MSVCP140, VCRUNTIME140, VCRUNTIME140_1).
- The loader looks for its providers in its own folder, so the denoiser and the upscaler must sit next to the loader that
  ToastRT loads. ToastRT loads `rt\amd_fidelityfx_loader_dx12.dll` by full path and binds it with `ffxLoadFunctions()`;
  a load by bare name could return another copy of the loader (same file name), which has other providers next to it.
- `ffx_api_loader.h` defines `ffxLoadFunctions` only when `_WINDOWS` or `PLATFORM_WINDOWS` is defined. MinGW defines
  neither, so the build passes `-D_WINDOWS`.
- ToastRT creates its Direct3D 12 device through `ID3D12DeviceFactory` with SDK version 616 and the folder `rt\D3D12\`
  (absolute path, derived from the location of ToastRT.dll), so one D3D12Core is loaded per process. If the factory is not
  available it falls back to `D3D12CreateDevice` and requires Shader Model 6.6. The game executable does not export
  `D3D12SDKVersion`, so the per-process Agility opt-in is not available.
- FSR Ray Regeneration and FSR 4 need an AMD Radeon RX 9000 series GPU (RDNA 4), DirectX 12 with Shader Model 6.6, and
  Windows 11.
- No `dxil.dll` ships: every ToastRT shader is precompiled, signed DXIL.
