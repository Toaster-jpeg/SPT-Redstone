#!/bin/sh
# build-dll OUT.dll SRC.cpp [extra g++ args...]
# MinGW-w64 equivalent of: cl /LD /O2 /EHsc /MT /std:c++17 /DNDEBUG ... /link d3d11.lib d3d12.lib dxgi.lib dxguid.lib
#   -static -static-libgcc -static-libstdc++ : libstdc++, libgcc and winpthreads are linked into the DLL (the /MT part);
#                                              the C runtime itself is the OS's msvcrt.dll (always present on Windows).
#   -Wl,--out-implib : the .lib/.a import library (MSVC /IMPLIB), only needed if native code links against the DLL.
#   -Wl,--no-insert-timestamp -s : zero PE timestamp, strip at link time (a separate strip re-stamps the time) => bit-reproducible.
#   No .def file needed: __declspec(dllexport) on extern "C" functions exports undecorated names on x64.
set -eu
[ $# -ge 2 ] || { echo "usage: build-dll OUT.dll SRC.cpp [extra g++ args]"; exit 2; }
OUT=$1; SRC=$2; shift 2
x86_64-w64-mingw32-g++-posix -std=c++17 -O2 -DNDEBUG -Wall -Wno-unknown-pragmas \
    -shared -static -static-libgcc -static-libstdc++ \
    -o "$OUT" "$SRC" "$@" \
    -Wl,--out-implib,"${OUT%.dll}.dll.a" -Wl,--no-insert-timestamp -s \
    -ld3d11 -ld3d12 -ldxgi -ldxguid
echo "[build-dll] OK $OUT"
llvm-objdump -p "$OUT" | grep -E 'DLL Name' || true
