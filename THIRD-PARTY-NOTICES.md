# Third-party notices

SPT-Redstone is licensed under GPL-3.0 (see `LICENSE`). Its source code is its own. The release redistributes the AMD and
Microsoft files below unchanged, and the native DLLs statically link the MinGW-w64 runtime.

## AMD FidelityFX SDK 2.4.0 and AMD Anti-Lag 2 SDK 2.0.0a (MIT)

https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK, tag `v2.4.0` (commit `7539ae8b6568ad29ed78a753404351daf3b5cca7`)

| Shipped file | Component |
|---|---|
| `rt/amd_fidelityfx_loader_dx12.dll`, `fg/...` | ffx-api loader 2.3.0.4555 |
| `rt/amd_fidelityfx_denoiser_dx12.dll` | AMD FSR Ray Regeneration 1.2.1 |
| `rt/amd_fidelityfx_upscaler_dx12.dll` | AMD FSR 4 upscaler 4.1.2 |
| `fg/amd_fidelityfx_framegeneration_dx12.dll` | AMD FSR frame generation 4.0.2 |

The DLLs are AMD-signed binaries. The source tree also contains the SDK's ffx-api, denoiser, upscaler and frame generation
headers (`native/*/third_party/fsr-sdk-2.4.0*`, `native/ToastRT/third_party/ffx-upscale-2.4.0`) and the Anti-Lag 2 SDK
headers (https://github.com/GPUOpen-LibrariesAndSDKs/AntiLag2-SDK, commit `390aa4a8c8655d0ae6e90079db2c85e103a96da3`, in
`native/RedstoneFG/third_party/antilag2-sdk-2.0.0a/`), whose logic `native/RedstoneFG/native/Log.cpp` reimplements; the
run-time part of Anti-Lag 2 is in the AMD driver. All of these files are in the MIT-licensed file list of AMD's licence. The
licence text ships next to every copy of the DLLs as `LICENSE-AMD-FidelityFX.txt`.

```
Copyright (C) Advanced Micro Devices, Inc. All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```

## Microsoft DirectX 12 Agility SDK runtime 1.616.0

`rt/D3D12/D3D12Core.dll` is the unchanged `D3D12Core.dll` of Microsoft's `Microsoft.Direct3D.D3D12` 1.616.0 NuGet package,
redistributed under Microsoft's licence terms for the DirectX 12 Agility SDK (not the GPL), which ship next to it as
`rt/D3D12/LICENSE-Agility-SDK.txt`.

## MinGW-w64 runtime (statically linked into ToastRT.dll and RedstoneFG.dll)

The native DLLs are built with MinGW-w64 GCC and link libstdc++ and libgcc statically (GPL-3.0 with the GCC Runtime Library
Exception) and winpthreads from the mingw-w64 project:

```
Copyright (c) 2011-2016 mingw-w64 project

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```

---

SPT-Redstone is not affiliated with or endorsed by AMD, Microsoft, Battlestate Games, SPT or Fika. AMD, Radeon, FidelityFX
and FSR are trademarks of Advanced Micro Devices, Inc.
