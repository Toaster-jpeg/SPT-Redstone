# Building SPT-Redstone from source

Everything is built on Linux (or WSL 2) inside Docker containers: the native DLLs are cross-compiled with MinGW-w64,
the shaders are compiled with the DirectX Shader Compiler (DXIL) and vkd3d-compiler (DXBC for the D3D11 passes), and
the C# projects are built with the .NET SDK. The build is reproducible: the same sources and toolchain produce the
same bytes.

## Requirements

- Docker, bash, python3, curl, about 3 GB of disk space.
- An SPT 4.1.6 game folder (`GAME_DIR`). The C# projects reference `EscapeFromTarkov_Data/Managed/*.dll` and
  `BepInEx/core/*.dll` from it. These files are only read; they are never copied into the repository or the release.
  If the game is installed on Windows and you build in WSL 2, use its `/mnt/c/...` path.

## Quick start

```sh
tools/fetch-third-party.sh                       # AMD runtime DLLs and the Agility D3D12Core.dll, checked by sha256
GAME_DIR=/path/to/SPT ./build.sh
```

The first run builds the toolchain image `spt-redstone-toolchain:1.5` from `docker/toolchain/Dockerfile` (an older
`spt-redstone-toolchain:1.0` image lacks vkd3d-compiler and cannot build 1.5). The result is in `dist/`:

| Path | What |
|---|---|
| `dist/SPT-Redstone/BepInEx/...` | the release layout, ready to copy into the game folder |
| `dist/SPT-Redstone-<version>.zip` | the same as a zip |
| `dist/SHA256SUMS.txt` | sha256 of every file in the release |
| `dist/parts/` | the output of each part, with `BUILDINFO.txt` for the native DLLs |

Options: `--out DIR`, `--repro` (build each native DLL twice and require identical bytes), `--skip-image` (use an
existing toolchain image; the name can be set with `REDSTONE_TOOLCHAIN_IMAGE`).

## Parts

| Part | Script | Output |
|---|---|---|
| Ray tracing library | `native/ToastRT/build/build.sh [--out DIR] [--repro]` | `ToastRT.dll`, compiled shaders, `rt/` runtime folder |
| Frame generation library | `native/RedstoneFG/build/build.sh [--out DIR] [--repro]` | `RedstoneFG.dll`, `fg/` runtime folder |
| Plugin | `GAME_DIR=... plugin/build.sh [--out DIR]` | `SPT-Redstone.dll` |
| Preloader patcher | `GAME_DIR=... preloader/build.sh [--out DIR]` | `RedstoneFG.Preloader.dll` |

Each script can be run on its own. The native scripts need the toolchain image and the AMD DLLs; the C# scripts need
only `GAME_DIR` and the .NET SDK image (pinned by digest in the scripts).

### Without Docker (C# only)

The C# projects also build with a locally installed .NET SDK 10 on Windows or Linux:

```sh
dotnet build plugin/SPT-Redstone.csproj -c Release -p:GameDir=/path/to/SPT
dotnet build preloader/RedstoneFG.Preloader.csproj -c Release -p:GameDir=/path/to/SPT
```

The native DLLs have only the Docker build. They use GCC-specific code (for example `native/common/seh_guard_x64.S`,
a structured exception handling frame for GCC, which has no `__try`/`__except`).

## Toolchain

`docker/toolchain/Dockerfile` pins everything that affects the output:

- base image `debian:trixie` by digest; packages from `snapshot.debian.org` at a fixed time, at exact versions:
  MinGW-w64 GCC 14.2.0 (posix threads), mingw-w64 headers and libraries 12.0.0, binutils 2.44, LLVM 19 (for the
  export and import checks);
- DirectX Shader Compiler v1.9.2609 (Linux release tarball, sha256-checked);
- vkd3d-compiler 2.1 (Debian package `vkd3d-compiler` / `libvkd3d-shader1` 2.1+ds-1). It needs a newer C library than
  trixie has, so it is installed in a separate `debian:sid` stage (base image by digest, same snapshot time) and copied
  into the image with the libraries it loads and the sid dynamic loader, which `/usr/local/bin/vkd3d-compiler` runs it
  through.

Compiler settings (see `docker/toolchain/build-dll.sh` and the build scripts):

- C++: `-std=c++17 -O2 -DNDEBUG`, static libstdc++/libgcc/winpthreads, the C runtime is the system `msvcrt.dll`;
  `-Wl,--no-insert-timestamp -s` (no PE timestamp, stripped) for reproducible output.
- Shaders: `dxc -T cs_6_6 -HV 2021 -O3 -Qstrip_debug -Qstrip_reflect -validator-version 1.8`. The DXIL is signed
  by the validator in the DXC release and embedded into `ToastRT.dll` as C arrays (`native/ToastRT/build/bin2h.py`).
  Each `// @entry NAME` line in a `.hlsl` file is one compute kernel.
- D3D11 shaders (`native/ToastRT/shaders/d3d11/*.hlsl`): `vkd3d-compiler -x hlsl -b dxbc-tpf -p PROFILE -e ENTRY`, one
  shader model 5 DXBC blob per `// @d3d11 PROFILE ENTRY` line (`cs_5_0`, `vs_5_0` or `ps_5_0`), embedded into
  `ToastRT.dll` as C arrays by `native/ToastRT/build/dxbc2h.py`, which also checks each blob's DXBC checksum (D3D11
  refuses a shader whose checksum is wrong).
- Checks: the export table must equal `native/*/native/EXPORTS.txt`, and the DLLs may import only system DLLs (the AMD
  loader is loaded at run time by full path).

## Verifying a release

Build the tag of the release and compare `dist/SHA256SUMS.txt` with the `SHA256SUMS.txt` published with it. The
native DLLs, the shaders and the C# assemblies are deterministic, so every file should match.
