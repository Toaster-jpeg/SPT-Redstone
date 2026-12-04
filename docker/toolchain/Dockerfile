# SPT-Redstone native toolchain: MinGW-w64 (GCC 14, cross-compiling Windows x64 DLLs on Linux), the DirectX Shader
# Compiler (HLSL -> signed DXIL) and vkd3d-compiler (HLSL -> shader model 5 DXBC for the D3D11 passes of ToastRT.dll).
# Used by native/ToastRT/build/build.sh and native/RedstoneFG/build/build.sh.
#
#   docker build -t spt-redstone-toolchain:1.5 docker/toolchain
#
# Everything is pinned so that the image produces the same bytes as the one the release was built with:
#   - the Debian base images by digest,
#   - the apt packages by exact version, installed from snapshot.debian.org at a fixed time,
#   - DXC by release tarball and sha256.
ARG SNAPSHOT=20261127T090000Z

# vkd3d-compiler 2.1 (Debian package 2.1+ds-1). It needs a newer C library than trixie has, so it is installed in a
# separate debian:sid stage (same snapshot time) and copied into the toolchain image together with the shared libraries
# it loads and the sid dynamic loader; /usr/local/bin/vkd3d-compiler below runs it through that loader.
FROM debian:sid@sha256:06889db0e48042b40d026b4505858812e4cb29f5cf7822189bb5be6522b4bee0 AS vkd3d
ARG DEBIAN_FRONTEND=noninteractive
ARG SNAPSHOT
RUN rm -f /etc/apt/sources.list.d/debian.sources \
 && echo "deb [check-valid-until=no] http://snapshot.debian.org/archive/debian/${SNAPSHOT} sid main" > /etc/apt/sources.list \
 && apt-get -o Acquire::Retries=5 update \
 && apt-get install -y --no-install-recommends \
      vkd3d-compiler=2.1+ds-1 \
      libvkd3d-shader1=2.1+ds-1 \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir -p /opt/vkd3d/bin /opt/vkd3d/lib \
 && cp /usr/bin/vkd3d-compiler /opt/vkd3d/bin/ \
 && for l in $(ldd /usr/bin/vkd3d-compiler | awk '$2 == "=>" {print $3}'); do cp -L "$l" /opt/vkd3d/lib/; done \
 && cp -L /lib64/ld-linux-x86-64.so.2 /opt/vkd3d/lib/ \
 && cp /usr/share/doc/vkd3d-compiler/copyright /opt/vkd3d/copyright

FROM debian:trixie@sha256:3cda3ca472ce45507a5109c6a3907093e24d9ae67d55954c9a07a45665dafba2

ARG DEBIAN_FRONTEND=noninteractive
ARG SNAPSHOT

# g++/gcc-mingw-w64-x86-64-posix: GCC with the posix thread model (std::mutex / std::thread through winpthreads, linked
# statically). mingw-w64-x86-64-dev: Windows SDK headers (d3d11, d3d12, dxgi) and import libraries.
# llvm: llvm-readobj for the export and import table checks.
RUN rm -f /etc/apt/sources.list.d/debian.sources \
 && printf '%s\n' \
      "deb [check-valid-until=no] http://snapshot.debian.org/archive/debian/${SNAPSHOT} trixie main" \
      "deb [check-valid-until=no] http://snapshot.debian.org/archive/debian/${SNAPSHOT} trixie-updates main" \
      "deb [check-valid-until=no] http://snapshot.debian.org/archive/debian-security/${SNAPSHOT} trixie-security main" \
      > /etc/apt/sources.list \
 && apt-get -o Acquire::Retries=5 update \
 && apt-get install -y --no-install-recommends \
      g++-mingw-w64-x86-64-posix=14.2.0-19+27+b1 \
      gcc-mingw-w64-x86-64-posix=14.2.0-19+27+b1 \
      gcc-mingw-w64-base=14.2.0-19+27+b1 \
      binutils-mingw-w64-x86-64=2.44-3+12+b1 \
      mingw-w64-x86-64-dev=12.0.0-5 \
      mingw-w64-common=12.0.0-5 \
      llvm=1:19.0-63 \
      ca-certificates curl make \
 && rm -rf /var/lib/apt/lists/*

# DXC: microsoft/DirectXShaderCompiler official release (Linux build), pinned by sha256. The tarball includes
# libdxil.so, so dxc signs (validates) DXIL on Linux.
ARG DXC_URL=https://github.com/microsoft/DirectXShaderCompiler/releases/download/v1.9.2609/linux_dxc_2026_09_28.x86_x64.tar.gz
ARG DXC_SHA256=96faadc7f5c282d2ffda49804beb4c3ee38127bc252b723234e3c5cdf7aa39a1
RUN mkdir -p /opt/dxc && curl -fsSLo /tmp/dxc.tgz "$DXC_URL" \
 && echo "$DXC_SHA256  /tmp/dxc.tgz" | sha256sum -c - \
 && tar xzf /tmp/dxc.tgz -C /opt/dxc && rm /tmp/dxc.tgz \
 && ln -s /opt/dxc/bin/dxc /usr/local/bin/dxc \
 && ln -s /opt/dxc/bin/dxv /usr/local/bin/dxv
ENV LD_LIBRARY_PATH=/opt/dxc/lib

# vkd3d-compiler from the stage above, run with its own loader and libraries (not the trixie C library).
COPY --from=vkd3d /opt/vkd3d /opt/vkd3d
RUN printf '%s\n' '#!/bin/sh' \
      'exec /opt/vkd3d/lib/ld-linux-x86-64.so.2 --library-path /opt/vkd3d/lib /opt/vkd3d/bin/vkd3d-compiler "$@"' \
      > /usr/local/bin/vkd3d-compiler \
 && chmod +x /usr/local/bin/vkd3d-compiler \
 && vkd3d-compiler --version

COPY build-dll.sh /usr/local/bin/build-dll
RUN chmod +x /usr/local/bin/build-dll
WORKDIR /w
