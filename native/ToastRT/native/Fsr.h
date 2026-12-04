// Fsr.h - build-time choices of the FSR 4 upscaling path (Fsr.cpp). The interface to the other modules is in RtInternal.h
// (FsrOnEvent, FsrShutdown); the C ABI (RtFsr* exports, RT_EVENT_FSR_*, RtFsr* structs) is in include/ToastRT.h.
#pragma once
#include <stdint.h>
#include "include/ToastRT.h"

namespace rt {
// RtFsrConfig.deviceMode RT_FSR_DEV_AUTO means this. Measured (fsrprobe, RX 9070 XT, 2026-12-01): an empty second
// device costs 11.9 MB of VRAM and the GPU time of the two layouts differs by 0.02 ms (noise), so isolation from the ray
// tracing device costs nothing worth trading: OWN.
constexpr uint32_t kFsrAutoMode = RT_FSR_DEV_OWN;
constexpr int      kFsrMaxFailovers = 3;       // device losses survived per session; then RT_FSR_STATUS_DISPATCH
constexpr int      kFsrAllocRing = 4;          // command allocators, each reused only after its fence value completed
// Flags-word bits passed straight into ffxCreateContextDescUpscale.flags (they are AMD's own FFX_UPSCALE_ENABLE_* values).
constexpr uint32_t kFsrAmdMask = RT_FSRF_AMD_MASK;
// Bits whose change needs a new context: AMD's context bits and the provider choice (RT_FSRC_DEBUG_CHECKING is in CfgKey).
constexpr uint32_t kFsrCtxFlagMask = kFsrAmdMask | RT_FSRF_PREFER_FSR4;
} // namespace rt
