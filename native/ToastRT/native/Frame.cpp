// Frame.cpp - the per-frame render graph.
//   Resources per render size (shared inputs/outputs + private guides/signals), one shader-visible descriptor heap,
//   root signature (RTS0 of CSPrepare) + the compute PSOs, per-slot upload CBV / allocators, lists A (sun) / B (GI) /
//   C (composite), explicit barriers, GPU timestamps (ring readback, 60-frame mean), VRAM accounting, main-thread exports
//   RtPrewarm / RtGetSharedTexture / RtGetSharedGeneration / RtSetAreaLut.
//
// Fence ordering rule (both devices signal the SAME shared fence with one monotonic counter): a fence written by two
// queues only stays monotonic if each side GPU-waits for the other side's last signal before it signals itself.
//   D3D12 side: every Signal12 here follows a Wait12 on the newest D3D11 value (Signal11 is always followed by Wait12).
//   D3D11 side: SyncD11ToD12() queues Wait11(last D3D12 signal) before every Signal11 (E1 after a skipped E3, and E3
//   before the colour hand-over). Without it a D3D11 Signal(v1) at E3 could land before D3D12's S2 of list B, the fence
//   would go 11 -> 10, and list C's Wait(11) plus D3D11's Wait(S3) would deadlock.
//
// Resource states: shared textures are COMMON at every list boundary (RtInternal.h rule). Private textures rest in
// NON_PIXEL_SHADER_RESOURCE (NPSR) between lists and are UNORDERED_ACCESS only while written; RR (DenoiserIo) gets its
// inputs in NPSR and its outputs in UNORDERED_ACCESS and leaves the states unchanged.
#include "RtInternal.h"
#include "toastrt_shaders.h"
#include "Capture.h"
#include "Timeline.h"   // GPU timeline recorder hooks (one atomic load each while idle)
#include "DnScale.h"  // denoiser context A at a reduced resolution

#include <atomic>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <chrono>
#include <algorithm>
#include <cstdlib>
#include <vector>

namespace rt {
void FramePipelinesRelease();   // SHUTDOWN: drop PSOs/heaps before the device
// Diagnostics defined in Scene.cpp: SceneGeneration() is +1 at every scene READY; SceneProbe() is a one-time CPU check of
// the instance boxes around the camera (render thread).
uint32_t SceneGeneration();
void     SceneProbe(const float cameraPos[3]);
// 1.4: the staged size change (StageRun) uses these (Device.cpp / Denoiser.cpp; not in RtInternal.h)
bool     FenceDone12(uint64_t v);                                            // non-blocking: the GPU passed v
void     DenoiserDropView(int view);                                         // every context of the view (caller: GPU done)
int      DenoiserEnsureOne(uint32_t w, uint32_t h, uint32_t ff, int view);  // 1 one created, 0 all done, -1 failed
}

namespace {
using namespace rt;

// ---- constants ------------------------------------------------------------------------------------------------
constexpr UINT     kCbStride       = 1024;                // sizeof(RtFrameConstants) rounded up to a multiple of 256
constexpr UINT     kQueriesPerSlot = 28;                  // 12 D3D12 stages x (begin, end) (pair 7 = SCENE_UPDATE, 8 TRACE_REFL, 9 RR_REFL,
                                                          // 10 DIRECT, 11 TRACE_SHAFTS) + 2 sub-pairs inside TRACE_SHAFTS:
                                                          // 12 sun map (CSSunState + CSSunMap), 13 sun march (RtInternal.h kQPairSun*)
static_assert(sizeof(RtFrameConstants) <= kCbStride && kCbStride % 256 == 0, "constant buffer stride");
// D3D12 query pair of a stage: stages 0..6 = pairs 0..6, RT_STAGE_SCENE_UPDATE (11) = pair 7, TRACE_REFL = 8, RR_REFL = 9,
// DIRECT (14) = 10.
constexpr UINT QPair(int stage) { return stage == RT_STAGE_SCENE_UPDATE ? 7u : stage == RT_STAGE_TRACE_REFL ? 8u : stage == RT_STAGE_RR_REFL ? 9u :
                                         stage == RT_STAGE_DIRECT ? 10u : stage == RT_STAGE_TRACE_SHAFTS ? 11u : (UINT)stage; }
static_assert(QPair(RT_STAGE_TRACE_SHAFTS) * 2 + 1 < kQueriesPerSlot && QPair(RT_STAGE_COMPOSITE) == 6, "query pairs");
static_assert(kQPairSunMap == QPair(RT_STAGE_TRACE_SHAFTS) + 1 && kQPairSunMarch * 2 + 1 < kQueriesPerSlot, "sun-shaft query pairs");
// Slot::ranStages bit for the sun-shaft sub-pairs (above the 16 RtStage bits; the timeline file carries it in "ran").
constexpr uint32_t kRanSunShafts = 1u << 16;
constexpr UINT     kD12Stages      = RT_STAGE_COMPOSITE + 1;
constexpr uint32_t kCtxFlags       = RT_FF_SUN | RT_FF_GI | RT_FF_CHECKERBOARD | RT_FF_RR_DEBUG | RT_FF_RR_VALIDATION | RT_FF_REFL;
// The context bits that need the GPU idle and the frame resources re-created; SUN and GI only switch contexts on/off.
constexpr uint32_t kResFlags       = RT_FF_CHECKERBOARD | RT_FF_RR_DEBUG | RT_FF_RR_VALIDATION | RT_FF_REFL;   // REFL textures exist only with RT_FF_REFL
constexpr int      kAvgFrames      = 60;
constexpr int      kRetireFrames   = 8;                   // shared set kept alive this many FRAME_BEGINs after a re-create
constexpr DWORD    kSlotWaitMs     = 2000;                // ring-slot reuse; timeout = device lost
constexpr D3D12_RESOURCE_STATES kNPSR = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
constexpr D3D12_RESOURCE_STATES kUAV  = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
constexpr D3D12_RESOURCE_STATES kCOM  = D3D12_RESOURCE_STATE_COMMON;

// Ray statistics (Bindings.hlsli RT_STAT_*, u10): counters only grow (wrapping uint32); every list that ran a trace
// kernel copies its region into the slot's readback, read with the ring-slot delay, per-frame differences summed on the CPU.
constexpr UINT     kStatUav         = 10;                 // u10 in the UAV table
constexpr UINT     kStatBins        = 32, kStatPerBin = 16;
constexpr UINT     kStatRegionBytes = kStatBins * kStatPerBin * 4;   // 2048
constexpr UINT     kStatRegions     = 3;                              // region 0 SUN, 1 GI, 2 DIRECT
constexpr UINT     kStatBytes       = kStatRegions * kStatRegionBytes;
constexpr double   kDiagPeriodMs    = 10000.0;            // constants / rays / perf lines
enum { SR_SUN = 0, SR_GI = 1, SR_DIRECT = 2 };
enum { ST_SUN_PIXELS, ST_SUN_SKY, ST_SUN_EARLY, ST_SUN_BACK, ST_SUN_TRACED, ST_SUN_HIT, ST_SUN_BADRAY, ST_SUN_TSUM };
enum { ST_GI_PIXELS, ST_GI_SKY, ST_GI_TRACED, ST_GI_HIT, ST_GI_AO_NEAR, ST_GI_AO_TRACED, ST_GI_AO_HIT, ST_GI_SUN_RAYS,
       ST_GI_SUN_BLOCK, ST_GI_BADRAY, ST_GI_TSUM, ST_GI_FAR, ST_GI_OFF,
       ST_GI_LAMP_RAYS, ST_GI_LAMP_BLOCK, ST_GI_NONOPAQUE };   // 13, 14 lamp shadow rays, 15 non-opaque hits (Bindings.hlsli RT_STAT_GI_*)
static_assert(ST_GI_NONOPAQUE < (int)kStatPerBin, "GI counters fit a bin");
enum { ST_DIR_PIXELS, ST_DIR_EX_RAYS, ST_DIR_EX_BLOCK, ST_DIR_MANY_PX, ST_DIR_MANY_ROWS, ST_DIR_MANY_RAYS, ST_DIR_MANY_BLOCK,
       ST_DIR_HIST_DROP, ST_AREA_PX, ST_AREA_ROWS, ST_AREA_RAYS, ST_AREA_BLOCK, ST_AREA_DROP };   // Bindings.hlsli RT_STAT_DIR_* / RT_STAT_AREA_*

// Shader-visible CBV/SRV/UAV heap layout.
constexpr UINT kHeapSrv     = 0;                               // t0..t17  space0  (RP_SRV_TABLE)
constexpr UINT kHeapUav     = kHeapSrv + kSrvCount;            // u0..u18  space0  (RP_UAV_TABLE)
constexpr UINT kHeapScene   = kHeapUav + kUavCount;            // 4 per ring slot  (RP_SCENE_TABLE)
constexpr UINT kHeapExtra   = kHeapScene + kSceneSrvCount * RT_RING;   // clear-only UAVs of the RR outputs
constexpr UINT kExtraCount  = 5;                               // GiDenoised, AoDenoised, SunDenoised, RrDebug, ReflDenoised
constexpr UINT kHeapCount   = kHeapExtra + kExtraCount;
// CPU-only heap (ClearUnorderedAccessView* needs a non-shader-visible CPU handle): the table UAVs + the extras.
constexpr UINT kCpuCount    = kUavCount + kExtraCount;
// Further views (the scope) follow the main view's block in both heaps: their full tables in the same layout as above, then
// the SRV + UAV tables of the GI traced at the reduced size (relative to the view's heapBase).
constexpr UINT kViewLowSrv    = kHeapCount;
constexpr UINT kViewLowUav    = kViewLowSrv + kSrvCount;
constexpr UINT kViewHeapCount = kViewLowUav + kUavCount;
constexpr UINT kHeapTotal     = kHeapCount + (RT_VIEW_COUNT - 1) * kViewHeapCount;
constexpr UINT kCpuTotal      = kCpuCount * RT_VIEW_COUNT;
// Constant ring: the main view one buffer per slot, further views two (the view size, and the GI size for its GI trace).
constexpr UINT kCbCount       = RT_RING + (RT_VIEW_COUNT - 1) * RT_RING * 2;
constexpr UINT kQueryTotal    = RT_VIEW_COUNT * RT_RING * kQueriesPerSlot;

enum Kernel { K_PREPARE, K_TRACE_SUN, K_SUN_APPLY, K_TRACE_GI, K_COMPOSITE, K_TRACE_GI_NL, K_TRACE_GI_FEW,
              K_PREPARE_DYN,   // prepare + history-reset hints, only on frames with hint rows (reserved0.y)
              K_TRACE_REFL, K_TRACE_REFL_NL, K_TRACE_REFL_FEW,   // reflection rays (many / no / few lamps)
              K_TRACE_GI_MB, K_TRACE_GI_NL_MB, K_TRACE_GI_FEW_MB,   // multi-bounce GI, 2..4 bounces (gpu.knobs.w RT_GI_BOUNCES_*)
              K_COMPOSITE_DIRECT,   // the composite with the ray-traced light shadows (frames with direct-shadow rows only)
              K_LIGHT_GRID,    // world-space light grid for the many-lights kernels (lightgrid.hlsl)
              K_TRACE_DIRECT, K_TRACE_DIRECT_MANY,   // light-shadow rays: exact rows only / exact + stochastic rows (trace_direct.hlsl)
              K_DIRECT_FILTER_A, K_DIRECT_FILTER_B,  // the stochastic tier's a-trous passes (direct_filter.hlsl)
              K_TRACE_AREA, K_AREA_TEMPORAL, K_AREA_FILTER_A, K_AREA_FILTER_B,   // area-light shadows, list B (area.hlsl)
              K_AREA_APPLY,                                                      // list D at RT_EVENT_AREA_APPLY
              K_SHAFT_MAPS, K_SHAFT_MARCH,           // light shafts: visibility maps + the in-scatter march (shafts.hlsl)
              K_SHAFT_MERGE,                         // shafts-merge: the game's volume buffer + ours, list C (shafts.hlsl)
              K_SUN_STATE, K_SUN_MAP, K_SUN_MARCH,   // sun shafts: window state, visibility map, march (sunshafts.hlsl)
              K_TRACE_GI_CAP, K_TRACE_GI_NL_CAP, K_TRACE_GI_FEW_CAP, K_COMPOSITE_CAP,
              K_TRACE_GI_MB_CAP, K_TRACE_GI_NL_MB_CAP, K_TRACE_GI_FEW_MB_CAP,
              K_TRACE_REFL_SPEC, K_TRACE_REFL_NL_SPEC, K_TRACE_REFL_FEW_SPEC,   // 1.4: reflections + hit specular (RT_EXT_SPEC_TABLE frames; optional: missing = spec off)
              K_COMPOSITE_DEBUG, K_COMPOSITE_DIRECT_DEBUG,   // 1.4: the composites with the debug views (frames with gMode.y != 0 only; optional: missing = the picture)
              // 1.4: one-GI-ray twins of five GI kernels (gKnobs.x <= 1: Low / Medium / High); optional: missing = the generic kernel
              K_TRACE_GI_R1, K_TRACE_GI_FEW_R1, K_TRACE_GI_MB_R1, K_TRACE_GI_NL_MB_R1, K_TRACE_GI_FEW_MB_R1,
              K_SUN_APPLY_SEL,   // RT_SUNAPPLY_SELECT frames; optional: missing = CSSunApply (MULTIPLY)
              K_COMPOSITE_SUN, K_COMPOSITE_DIRECT_SUN,   // frames with RT_EXT_SUNPBR; optional: missing = sun detail off
              K_SUN_FOLIAGE,                             // back-facing foliage: list A after the sun apply; optional
              K_COUNT };   // *_CAP: frame-capture variants (debug only, optional)
struct KernelName { const char* exact; const char* entry; uint32_t pass; };
const KernelName kKernels[K_COUNT] = {
    { "prepare_CSPrepare",     "CSPrepare",   0 /*RT_PASS_PREPARE*/   },
    { "trace_sun_CSTraceSun",  "CSTraceSun",  1 /*RT_PASS_TRACE_SUN*/ },
    { "composite_CSSunApply",  "CSSunApply",  2 /*RT_PASS_SUN_APPLY*/ },
    { "trace_gi_CSTraceGi",    "CSTraceGi",   3 /*RT_PASS_TRACE_GI*/  },
    { "composite_CSComposite", "CSComposite", 4 /*RT_PASS_COMPOSITE*/ },
    { "trace_gi_CSTraceGiNoLamps", "CSTraceGiNoLamps", 3 /*RT_PASS_TRACE_GI*/ },   // GI without lamp code
    { "trace_gi_CSTraceGiFewLamps", "CSTraceGiFewLamps", 3 /*RT_PASS_TRACE_GI*/ }, // GI with few lamps
    { "prepare_CSPrepareDyn",  "CSPrepareDyn", 0 /*RT_PASS_PREPARE*/  },   // prepare + history-reset hints
    { "trace_refl_CSTraceRefl",         "CSTraceRefl",         5 /*RT_PASS_TRACE_REFL*/ },   // reflections
    { "trace_refl_CSTraceReflNoLamps",  "CSTraceReflNoLamps",  5 },
    { "trace_refl_CSTraceReflFewLamps", "CSTraceReflFewLamps", 5 },
    { "trace_gi_CSTraceGiMb",          "CSTraceGiMb",          3 },   // multi-bounce GI
    { "trace_gi_CSTraceGiNoLampsMb",   "CSTraceGiNoLampsMb",   3 },
    { "trace_gi_CSTraceGiFewLampsMb",  "CSTraceGiFewLampsMb",  3 },
    { "composite_CSCompositeDirect",   "CSCompositeDirect",    4 /*RT_PASS_COMPOSITE*/ },   // + light shadows
    { "lightgrid_CSLightGrid",         "CSLightGrid",          3 },   // light grid build (one 32-thread group per cell)
    { "trace_direct_CSTraceDirect",     "CSTraceDirect",      6 /*RT_PASS_TRACE_DIRECT*/ },
    { "trace_direct_CSTraceDirectMany", "CSTraceDirectMany",  6 },
    { "direct_filter_CSDirectFilterA",  "CSDirectFilterA",    7 /*RT_PASS_DIRECT_FILTER*/ },
    { "direct_filter_CSDirectFilterB",  "CSDirectFilterB",    7 },
    { "area_CSTraceArea",               "CSTraceArea",        8 /*RT_PASS_AREA*/ },   // area-light shadows
    { "area_CSAreaTemporal",            "CSAreaTemporal",     8 },
    { "area_CSAreaFilterA",             "CSAreaFilterA",      8 },
    { "area_CSAreaFilterB",             "CSAreaFilterB",      8 },
    { "area_CSAreaApply",               "CSAreaApply",        8 },
    { "shafts_CSShaftMaps",             "CSShaftMaps",        9 /*RT_PASS_SHAFTS*/ },
    { "shafts_CSShaftMarch",            "CSShaftMarch",       9 },
    { "shafts_CSShaftMerge",            "CSShaftMerge",       9 },
    { "sunshafts_CSSunState",           "CSSunState",        10 /*RT_PASS_SUNSHAFTS*/ },
    { "sunshafts_CSSunMap",             "CSSunMap",          10 },
    { "sunshafts_CSSunMarch",           "CSSunMarch",        10 },
    { "trace_gi_CSTraceGiCap",         "CSTraceGiCap",         3 },   // capture variants (also write u11)
    { "trace_gi_CSTraceGiNoLampsCap",  "CSTraceGiNoLampsCap",  3 },
    { "trace_gi_CSTraceGiFewLampsCap", "CSTraceGiFewLampsCap", 3 },
    { "composite_CSCompositeCap",      "CSCompositeCap",       4 },   // replay only
    { "trace_gi_CSTraceGiMbCap",         "CSTraceGiMbCap",         3 },   // capture variants of the multi-bounce kernels
    { "trace_gi_CSTraceGiNoLampsMbCap",  "CSTraceGiNoLampsMbCap",  3 },
    { "trace_gi_CSTraceGiFewLampsMbCap", "CSTraceGiFewLampsMbCap", 3 },
    { "trace_refl_CSTraceReflSpec",         "CSTraceReflSpec",         5 },   // 1.4
    { "trace_refl_CSTraceReflNoLampsSpec",  "CSTraceReflNoLampsSpec",  5 },   // 1.4
    { "trace_refl_CSTraceReflFewLampsSpec", "CSTraceReflFewLampsSpec", 5 },   // 1.4
    { "composite_CSCompositeDebug",       "CSCompositeDebug",       4 /*RT_PASS_COMPOSITE*/ },   // 1.4: + debug views
    { "composite_CSCompositeDirectDebug", "CSCompositeDirectDebug", 4 /*RT_PASS_COMPOSITE*/ },   // 1.4: + light shadows + debug views
    // 1.4: one-GI-ray twins (trace_gi.hlsl TraceGiBody R1 = 1)
    { "trace_gi_CSTraceGiR1",          "CSTraceGiR1",          3 },
    { "trace_gi_CSTraceGiFewLampsR1",  "CSTraceGiFewLampsR1",  3 },
    { "trace_gi_CSTraceGiMbR1",        "CSTraceGiMbR1",        3 },
    { "trace_gi_CSTraceGiNoLampsMbR1", "CSTraceGiNoLampsMbR1", 3 },
    { "trace_gi_CSTraceGiFewLampsMbR1","CSTraceGiFewLampsMbR1",3 },
    { "composite_CSSunApplySelect",    "CSSunApplySelect",     2 /*RT_PASS_SUN_APPLY*/ },
    { "composite_CSCompositeSun",       "CSCompositeSun",       4 /*RT_PASS_COMPOSITE*/ },
    { "composite_CSCompositeDirectSun", "CSCompositeDirectSun", 4 /*RT_PASS_COMPOSITE*/ },
    { "trace_sun_CSSunFoliage",         "CSSunFoliage",         1 /*RT_PASS_TRACE_SUN*/ },
};

// Private textures. srv = t register, uav = u register (-1 none), extra = clear-only UAV index.
enum Priv { P_LINDEPTH, P_MOTION, P_NORMALS, P_DIFFALB, P_SPECALB, P_GI_NOISY, P_AO_NOISY, P_SUN_NOISY,
            P_GI_DEN, P_AO_DEN, P_SUN_DEN, P_RR_DEBUG, P_REFL_NOISY, P_REFL_DEN, P_COUNT };   // REFL_* only with RT_FF_REFL
struct PrivDesc { const char* name; DXGI_FORMAT fmt; bool traceWidth; int srv; int uav; int extra; float clear[4]; };
const PrivDesc kPriv[P_COUNT] = {
    { "LinearDepth",    DXGI_FORMAT_R32_FLOAT,          false,  4,  0, -1, { -1.0e7f, 0, 0, 0 } },
    { "Motion",         DXGI_FORMAT_R16G16B16A16_FLOAT, false,  5,  1, -1, { 0, 0, 0, 0 } },
    { "Normals",        DXGI_FORMAT_R10G10B10A2_UNORM,  false,  6,  2, -1, { 0.5f, 0.5f, 0, 0 } },
    { "DiffuseAlbedo",  DXGI_FORMAT_R8G8B8A8_UNORM,     false,  7,  3, -1, { 0, 0, 0, 0 } },
    { "SpecularAlbedo", DXGI_FORMAT_R8G8B8A8_UNORM,     false,  8,  4, -1, { 0, 0, 0, 0 } },
    { "GiNoisy",        DXGI_FORMAT_R16G16B16A16_FLOAT, true,   9,  5, -1, { 0, 0, 0, 65504.0f } },
    { "AoNoisy",        DXGI_FORMAT_R8_UNORM,           true,  10,  6, -1, { 1, 1, 1, 1 } },
    { "SunNoisy",       DXGI_FORMAT_R16_FLOAT,          false, 11,  7, -1, { 65504.0f, 0, 0, 0 } },
    { "GiDenoised",     DXGI_FORMAT_R16G16B16A16_FLOAT, false, 12, -1,  0, { 0, 0, 0, 65504.0f } },
    { "AoDenoised",     DXGI_FORMAT_R8_UNORM,           false, 13, -1,  1, { 1, 1, 1, 1 } },
    { "SunDenoised",    DXGI_FORMAT_R8_UNORM,           false, 14, -1,  2, { 1, 1, 1, 1 } },
    { "RrDebug",        DXGI_FORMAT_R8G8B8A8_UNORM,     false, 15, -1,  3, { 0, 0, 0, 1 } },   // only with RT_FF_RR_DEBUG
    { "ReflNoisy",      DXGI_FORMAT_R16G16B16A16_FLOAT, false, 18, 12, -1, { 0, 0, 0, 65504.0f } },   // only with RT_FF_REFL
    { "ReflDenoised",   DXGI_FORMAT_R16G16B16A16_FLOAT, false, 19, -1,  4, { 0, 0, 0, 65504.0f } },   // only with RT_FF_REFL
};

// Shared textures: requested format, SRV register, UAV register, SRV wants sRGB.
struct SharedDesc { const char* name; DXGI_FORMAT fmt; int srv; int uav; bool srgb; };
const SharedDesc kShared[RT_SHARED_COUNT] = {
    { "shared Depth",     DXGI_FORMAT_R32_FLOAT,             0, -1, false },
    { "shared GBuffer0",  DXGI_FORMAT_R8G8B8A8_TYPELESS,     1, -1, true  },
    { "shared GBuffer1",  DXGI_FORMAT_R8G8B8A8_TYPELESS,     2, -1, true  },
    { "shared GBuffer2",  DXGI_FORMAT_R10G10B10A2_TYPELESS,  3, -1, false },
    { "shared Color",     DXGI_FORMAT_R16G16B16A16_FLOAT,   -1,  8, false },
    { "shared SunApply",  DXGI_FORMAT_R8G8B8A8_UNORM,       -1,  9, false },
    { "shared Indoor",    DXGI_FORMAT_R16G16B16A16_FLOAT,   17, -1, false },   // t17 InIndoor
};

// ---- state ----------------------------------------------------------------------------------------------------
struct Slot {
    ComPtr<ID3D12CommandAllocator> alloc[4];   // A, B, C, D (the area-shadow apply at RT_EVENT_AREA_APPLY)
    uint64_t done = 0;          // newest D3D12 signal of this slot's work: CPU-waited before the slot is reused
    uint64_t s1 = 0, sLast = 0; // S1 (list A) and the newest of S1/S2 of the current use
    bool     begun = false;     // E1 submitted lists for the current use (E2/E3 act only then)
    bool     sunWaited = false;
    bool     readPending = false;
    uint32_t ranStages = 0;     // bit per RtStage that did real work
    uint32_t lists = 0;         // bit 0 A, 1 B, 2 C
    uint32_t statsCopied = 0;   // bit 0 SUN, bit 1 GI region copied into this slot's stats readback by this use
    LONGLONG cpuTicks = 0;      // render-thread time of this use's events
};

struct Pipelines {
    ComPtr<ID3D12RootSignature>   rs;
    ComPtr<ID3D12PipelineState>   pso[K_COUNT];
    ComPtr<ID3D12DescriptorHeap>  heap, cpuHeap;
    UINT                          inc = 0;
    D3D12_CPU_DESCRIPTOR_HANDLE   heapCpu{}, cpuHeapCpu{};
    D3D12_GPU_DESCRIPTOR_HANDLE   heapGpu{};
    ComPtr<ID3D12QueryHeap>       queries;
    ComPtr<ID3D12Resource>        readback, upload;
    ComPtr<ID3D12Resource>        stats, statsReadback;    // u10 counters (DEFAULT, COMMON between lists) + RT_RING copies
    const uint8_t*                statsPtr = nullptr;
    const uint64_t*               readbackPtr = nullptr;
    uint8_t*                      uploadPtr = nullptr;
    int64_t                       bytes = 0;  // tracked under "frame"
    bool                          ok = false;
};

struct Resources {
    InteropTexture              shared[RT_SHARED_COUNT];
    int64_t                sharedBytes = 0;
    ComPtr<ID3D12Resource> priv[P_COUNT];
    int64_t                privBytes = 0;
    uint32_t w = 0, h = 0, traceW = 0, ctx = 0;
    uint32_t traceH = 0;                         // GI trace height (main: h; scope: the GI size)
    bool     ok = false;
};

// Native copy of one optional input: its size is checked once per pointer (cached) so a mismatched texture never reaches
// CopyResource.
struct InputCache { void* ptr = nullptr; bool ok = false; };

// Per-stage GPU times of one view (render thread writes, main thread reads under g_statsMu).
struct StageStats {
    float    lastMs[RT_STAGE_COUNT];
    float    hist[RT_STAGE_COUNT][kAvgFrames];
    int      histN[RT_STAGE_COUNT];
    int      histPos[RT_STAGE_COUNT];
    double   winSum[RT_STAGE_COUNT];   // 10 s window for the perf line (mean / max of the frames a stage really ran)
    float    winMax[RT_STAGE_COUNT];
    uint32_t winN[RT_STAGE_COUNT];
    float    renderThreadMs = -1.0f;
    uint32_t framesRendered = 0, lastFrameIndex = 0;
};

// ---- views ----------------------------------------------------------------------------------------------------
// One traced camera. View 0 (RT_VIEW_MAIN) is the game's FPS camera with every feature; further views (the optic camera)
// reuse the scene, the light rows and the PSOs read-only and own only what is below: resources at their size, ring slots
// (allocators, fences), command lists, the input cache, the retired shared set, their regions of the shader-visible heap,
// the constant ring and the query heap, and their stage statistics. Render-thread code reaches the view of the event being
// handled through Cur(); main-thread code names the view explicitly. Main-only state (light shadows, area shadows, light
// shafts, reflections, ray statistics, capture) stays outside the struct and belongs to view 0.
struct View {
    int        id = RT_VIEW_MAIN;
    Resources  r;
    Slot       slot[RT_RING];
    ComPtr<ID3D12GraphicsCommandList> list[4];   // A, B, C, D (D: area-shadow apply, view 0 only)
    int        tlList[4] = { 0, 1, 2, 3 };       // timeline list ids (Timeline.cpp li)
    InputCache in[RT_SHARED_COUNT];
    InteropTexture  retired[RT_SHARED_COUNT];         // the previous shared set, alive for kRetireFrames begins
    int64_t    retiredBytes = 0;
    int        retireCountdown = 0;
    UINT       heapBase = 0;                     // first descriptor of this view's tables in the shader-visible heap
    UINT       cpuBase = 0;                      // first descriptor of this view's clear-only copies in the CPU heap
    UINT       cbBase = 0;                       // first constant buffer (kCbStride units) of this view's ring
    UINT       queryBase = 0;                    // first timestamp query of this view's ring
    UINT       cbPerSlot = 1;                    // constant buffers per ring slot
    int32_t    status = RT_STATUS_OK;            // >= RT_STATUS_FATAL_FIRST: this view is off (never the main view)
    uint32_t   giW = 0, giH = 0;                 // further views: GI trace / denoise size
    float      giScale = 0.0f;
    LONGLONG   diagLast = 0;                     // further views: QPC of the last 10 s perf line
    StageStats st;
    // main-thread visible
    void*      sharedPtr[RT_SHARED_COUNT] = {};  // under g_sharedMu
    std::atomic<int32_t> generation{ 0 };
    uint32_t   prewarmW = 0, prewarmH = 0, prewarmFlags = 0;   // under g_prewarmMu
    bool       prewarmStaged = false;            // 1.4: RtPrewarm bit 30 (the host repeats PREWARM), under g_prewarmMu
};
View  g_view[RT_VIEW_COUNT];
View* g_cur = &g_view[RT_VIEW_MAIN];             // render thread: the view of the event being handled
View& Cur() { return *g_cur; }
View& Main() { return g_view[RT_VIEW_MAIN]; }
// Sets the view of a render-thread entry point.
View& Enter(int view) { g_cur = &g_view[view]; return *g_cur; }

// Ray-traced light shadows (u14..u18, Bindings.hlsli): created on the first frame that needs them (exact rows: the deficit;
// stochastic rows: the rest), kept until the frame resources are re-created or released. Always in UNORDERED_ACCESS.
enum DirTex { D_DEFICIT, D_SUMB, D_HIST, D_ID, D_FILT, D_EMIT, D_COUNT };   // D_EMIT: glow light (emissive surfaces, u27)
struct DirDesc { const char* name; DXGI_FORMAT fmt; bool doubleH; UINT uav; };
const DirDesc kDir[D_COUNT] = {
    { "LightShadowDeficit", DXGI_FORMAT_R16G16B16A16_FLOAT, false, 14 },
    { "LightShadowSumB",    DXGI_FORMAT_R16G16B16A16_FLOAT, false, 15 },
    { "LightShadowHistory", DXGI_FORMAT_R16G16B16A16_FLOAT, true,  16 },
    { "LightShadowId",      DXGI_FORMAT_R16_UINT,           true,  17 },
    { "LightShadowFilter",  DXGI_FORMAT_R16_FLOAT,          true,  18 },
    { "GlowLight",          DXGI_FORMAT_R16G16B16A16_FLOAT, false, kUavEmitAdd },   // u27: glow rows' irradiance + cap (frames with glow rows)
};
struct DirectRes {
    ComPtr<ID3D12Resource> t[D_COUNT];
    int64_t  bytes = 0;
    bool     failed = false;     // creation failed or a format is unsupported: the feature stays off until the next re-create
    bool     formatsOk = true;   // typed UAV load + store of every format (checked once at pipeline creation)
    uint64_t lastManyBegin = 0;  // g_begins of the last frame whose list B ran the stochastic tier
    uint32_t parity = 0;         // history half written by the last stochastic frame
    bool     histFresh = true;   // history textures (re)created: nothing valid in them yet
};

Pipelines g_p;
Resources& g_r = g_view[RT_VIEW_MAIN].r;   // view 0's resources: the main-only paths (light shadows, area, shafts, capture)
DirectRes g_dir;
uint64_t  g_begins = 0;         // FrameBegin calls that recorded lists (stochastic history continuity)
bool      g_directRan[RT_RING] = {};   // list B of this slot's frame wrote the light-shadow deficit (u14)
bool      g_emitRan[RT_RING] = {};     // ... and the glow light (u27): glow rows in the exact block, or debug view 33

// ---- light shafts ----------------------------------------------------------------------------------------------------
// The shared texture RT_SHARED_SHAFTS ((W/2) x (H/2), u23) lives with the render-size shared set (created, retired and released
// with it, same generation) but outside kShared[] because of its size. The map atlas (u24, private) is created on the first
// frame with shaft rows, after a QuiesceGpu, and kept until the frame resources are released.
constexpr uint32_t    kShaftAtlas    = 2048u;                                 // Shafts.hlsli RT_SHAFT_ATLAS
constexpr DXGI_FORMAT kShaftTexFmt   = DXGI_FORMAT_R16G16B16A16_FLOAT;
constexpr DXGI_FORMAT kShaftMapFmt   = DXGI_FORMAT_R16_FLOAT;
constexpr UINT        kShaftTexUav   = 23, kShaftMapUav = 24;   // after the area-light shadow UAVs u19..u22
struct ShaftRes {
    InteropTexture              tex, retired;      // RT_SHARED_SHAFTS: current / retired with the shared set
    InteropTexture              game, gameRetired; // RT_SHARED_SHAFTS_GAME (shafts-merge): the game's volume buffer copied in by C#
    int64_t                gameBytes = 0, gameRetiredBytes = 0;
    int64_t                texBytes = 0, retiredBytes = 0;
    ComPtr<ID3D12Resource> maps;              // u24 atlas, always UNORDERED_ACCESS
    int64_t                mapBytes = 0;
    bool                   failed = false;    // atlas creation failed: shafts off until the frame resources are re-created
    bool                   formatsOk = true;  // typed UAV load + store of R16_FLOAT (checked at pipeline creation)
    bool                   dirty = false;     // the texture holds shafts of an earlier frame (cleared on the next frame without rows)
    uint32_t               winMerged = 0;     // shafts-merge frames in the 10-s window (render thread)
};
ShaftRes  g_sh;
void*     g_shaftsPtr = nullptr;              // RtGetSharedTexture(RT_SHARED_SHAFTS) (under g_sharedMu)
void*     g_shaftsGamePtr = nullptr;          // RtGetSharedTexture(RT_SHARED_SHAFTS_GAME) (under g_sharedMu)
uint32_t DirectManyRows(const RtFrameParams& p);   // below
// Shaft rows of a frame (Shafts.hlsli RtShaftCount): after lamps, hints, exact + stochastic rows and area records.
uint32_t ShaftRows(const RtFrameParams& p)
{
    const uint64_t used = (uint64_t)p.gpu.lights.x + p.gpu.reserved0.y + std::min(p.gpu.reserved0.w, (uint32_t)RT_DIRECT_MAX)
                        + DirectManyRows(p) + (uint64_t)2u * ((p.gpu.reserved0.z >> 16) & 0xFFu);
    if (used >= RT_MAX_LIGHTS) return 0u;
    return std::min(std::min(RT_KNOBS_W_SHAFTS(p.gpu.knobs.w), (uint32_t)RT_SHAFT_MAX), (uint32_t)(RT_MAX_LIGHTS - used));
}
uint32_t ShaftMapSize(const RtFrameParams& p)
{
    static const uint32_t kS[4] = { 512u, 256u, 1024u, 384u };
    return kS[(p.gpu.knobs.w >> RT_KNOBS_W_SHAFT_MAP_SHIFT) & 3u];
}
uint32_t ShaftDown(const RtFrameParams& p) { return ((p.gpu.knobs.w >> RT_KNOBS_W_SHAFT_RES_SHIFT) & 3u) == 1u ? 4u : 2u; }
// Resolution code 2 (the game's Full setting) is not drawn: C# sends no rows then; a caller that does gets nothing.
bool ShaftResOk(const RtFrameParams& p) { return ((p.gpu.knobs.w >> RT_KNOBS_W_SHAFT_RES_SHIFT) & 3u) != 2u; }

// ---- sun shafts (sunshafts.hlsl, SunShafts.hlsli) --------------------------------------------------------------------
// u25 the visibility map (R32_FLOAT N x N, UNORDERED_ACCESS for its life), u26 the 64-byte window state (raw buffer, COMMON
// between lists). Both are created on the first frame with the sun row (after a QuiesceGpu), again on a map-size change, and
// released with the frame resources. The march writes into the lamp shafts' texture (u23), after them in the same stage.
constexpr UINT kSunStateBytes = 64;
struct SunRes {
    ComPtr<ID3D12Resource> map, state;
    uint32_t n = 0;                               // map size of the current resources
    int64_t  bytes = 0;
    bool     failed = false;                      // creation failed: sun shafts off until the frame resources are re-created
    bool     fresh = true;                        // the next sun frame re-traces every cell (new resources / new scene / a gap)
    bool     ranPrev = false;                     // the previous list B ran the sun kernels
    uint32_t sceneGen = 0;                        // SceneGeneration() of the last sun frame
    // 10-s window for the "[shafts] sun ..." line (render thread)
    uint32_t winFrames = 0, winTimed = 0, winFull = 0, lastWord = 0;
    double   winMapMs = 0.0, winMarchMs = 0.0, winMapMax = 0.0;
};
SunRes g_sun;
uint32_t AreaRows(const RtFrameParams& p);        // below
uint32_t DirectExactRows(const RtFrameParams& p); // below
uint32_t SunWord(const RtFrameParams& p) { return (p.gpu.reserved0.z & RT_SUNSHAFT_WORD_MASK) >> RT_SUNSHAFT_MAP_SHIFT; }
uint32_t SunN(const RtFrameParams& p)    { const uint32_t c = SunWord(p) & 3u; return c == 1u ? 2048u : c == 2u ? 512u : 1024u; }
// The sun row this frame: lights.w bit 29, a drawable volume-buffer resolution, and a row index inside the slot (the row
// itself is checked by the kernels: RT_LIGHTF_SUNSHAFT, range > 0).
bool SunOn(const RtFrameParams& p)
{
    if ((p.gpu.lights.w & RT_LIGHTS_W_SUNSHAFT) == 0u || !ShaftResOk(p)) return false;
    const uint64_t first = (uint64_t)p.gpu.lights.x + p.gpu.reserved0.y + DirectExactRows(p) + DirectManyRows(p) + 2ull * AreaRows(p);
    return first + ShaftRows(p) < RT_MAX_LIGHTS;
}

// Light-shadow rows of a frame: exact (reserved0.w, <= 16) and stochastic (lights.w bits 8..15, <= 64, within the slot's rows).
uint32_t DirectExactRows(const RtFrameParams& p) { return std::min(p.gpu.reserved0.w, (uint32_t)RT_DIRECT_MAX); }
uint32_t DirectManyRows(const RtFrameParams& p)
{
    const uint64_t used = (uint64_t)p.gpu.lights.x + p.gpu.reserved0.y + DirectExactRows(p);
    if (used >= RT_MAX_LIGHTS) return 0u;
    return std::min(std::min(RT_LIGHTS_W_MANY(p.gpu.lights.w), (uint32_t)RT_DIRECT_MANY_MAX), (uint32_t)(RT_MAX_LIGHTS - used));
}
bool HasDirectRows(const RtFrameParams& p) { return DirectExactRows(p) != 0u || DirectManyRows(p) != 0u; }
// Emissive surfaces: glow rows (RT_LIGHTF_EMIT_ADD) among the exact rows of each slot's frame (FrameBegin), and debug view 33
// (the emission rays see at the primary surface: runs the light-shadow pass without rows while a table exists).
uint32_t g_emitRows[RT_RING] = {};
bool EmitView(const RtFrameParams& p) { return p.gpu.mode.y == RT_DEBUG_EMISSION && SceneEmissionReady(); }

// ---- area-light shadows (area.hlsl, AreaLights.hlsli): u19..u22 per render size, created on the first frame with area
// records; the game's three lookup tables (t21, once per device); list D + its two timestamps per slot. Always UAV state.
enum AreaTex { AR_SUMB, AR_HIST, AR_ID, AR_FILT, AR_COUNT };
const DirDesc kArea[AR_COUNT] = {
    { "AreaShadowSumB",    DXGI_FORMAT_R16G16B16A16_FLOAT, false, 19 },
    { "AreaShadowHistory", DXGI_FORMAT_R16G16B16A16_FLOAT, true,  20 },
    { "AreaShadowId",      DXGI_FORMAT_R32_UINT,           true,  21 },
    { "AreaShadowFilter",  DXGI_FORMAT_R16_FLOAT,          true,  22 },
};
constexpr UINT kAreaLutSrv = 21;                 // t21
struct AreaRes {
    ComPtr<ID3D12Resource> t[AR_COUNT];
    int64_t  bytes = 0;
    bool     failed = false;     // creation failed: the feature stays off until the next re-create
    bool     formatsOk = true;
    uint64_t lastBegin = 0;      // g_begins of the last frame whose list B ran the area pass
    uint32_t parity = 0;
    bool     histFresh = true;
    // per device (FramePipelinesCreate .. FramePipelinesRelease)
    ComPtr<ID3D12Resource> lut;                      // 64 x 64 x 3 R16G16B16A16_FLOAT, NON_PIXEL_SHADER_RESOURCE
    bool     lutFailed = false;
    ComPtr<ID3D12QueryHeap> queries;                 // list D: 2 timestamps per slot
    ComPtr<ID3D12Resource>  readback;
    const uint64_t* readbackPtr = nullptr;
    bool     ran[RT_RING] = {};                      // list B of this slot's frame ran the area pass (list D may apply it)
    bool     applied[RT_RING] = {};                  // list D ran for this slot's current use (its timestamps are pending)
    // log window
    uint32_t winFrames = 0, winApplied = 0, winRecords = 0;
    double   winApplyCpuMs = 0.0, winApplyGpuMs = 0.0;
    uint32_t winApplyGpuN = 0;
};
AreaRes g_area;
// The game's area-light lookup tables as the host handed them over (RtSetAreaLut, main thread): written once under g_areaLutMu,
// then g_areaLutSet; process lifetime (they outlive device re-creates). Until they arrive the area pass does not run.
std::mutex g_areaLutMu;
uint16_t g_areaLutData[RT_AREA_LUT_BYTES / 2];
std::atomic<bool> g_areaLutSet{false};
bool g_areaLutWaitLogged = false;                // render thread: "records but no tables yet" logged once
// The default spot cookie of the lamp shafts (feature "shaft-cookie"): the host hands the game's over once per session
// (RtSetShaftCookie, main thread; one byte per texel, row 0 = v 0). Written once under g_cookieMu, then g_cookieSet; process
// lifetime. The render thread uploads it as an R8_UINT texture (t23) at the first frame with shaft rows, once per device. Until
// then the lamp-shaft pass does not run (sun shafts do not read it).
std::mutex g_cookieMu;
std::vector<uint8_t> g_cookieData;
uint32_t g_cookieW = 0, g_cookieH = 0;
std::atomic<bool> g_cookieSet{false};
struct CookieRes {
    ComPtr<ID3D12Resource> tex;                  // R8_UINT W x H, NON_PIXEL_SHADER_RESOURCE (per device)
    bool failed = false;                         // creation / upload failed: lamp shafts off until the device is re-created
    bool waitLogged = false;                     // "shaft rows but no cookie yet" logged once per device
};
CookieRes g_cookie;

// ---- 1.4: frame extension block, cloud cookie, stencil mask, skin-motion texture ----------------------------------------------
// Ext ring (RtSubmitFrameExt, main thread, under g_extMu): a slot's block counts only for the next FRAME_BEGIN of that slot (the
// fresh flag is consumed there); a FRAME_BEGIN without a fresh block reads all zero = every 1.4 feature off (the 1.3 behaviour).
std::mutex g_extMu;
RtFrameExt g_extRing[RT_RING] = {};
bool       g_extFresh[RT_RING] = {};
RtFrameExt g_extSnap[RT_RING] = {};       // render thread: the (sanitised) block of the slot's current frame, FRAME_BEGIN .. FRAME_END
RtFrameExt g_extNewest = {};              // render thread: the newest main-view block (view 1 copies its cloud rows)
RtUInt4    g_extTail[RT_RING] = {};       // RtFrameExtSunPbr.sunPbr of the slot (under g_extMu; 0 without RT_EXT_SUNPBR)
RtUInt4    g_extTailSnap[RT_RING] = {};   // sanitised, FRAME_BEGIN .. FRAME_END (main view; cb 1008)
// Optional shared textures 10..12 (RtGetSharedTexture; same generation counter as the render-size set; NULL for view 1):
//   O_CLOUD   RT_SHARED_CLOUD        R8_UNORM N x N: RtSetCloudCookie stores N, RT_EVENT_CLOUD_PREWARM creates it (0 = release);
//   O_SKINMOT RT_SHARED_SKIN_MOTION  R16G16_FLOAT render size, UAV: PREWARM with RT_FF_SKIN_MOTION and SkinMotionPrewarm true;
//   O_STENCIL RT_SHARED_STENCIL      R8_UNORM render size: PREWARM with RT_FF_STENCIL.
// Each is COMMON at every list boundary (shared-texture rule). A replaced one is retired for kRetireFrames main FRAME_BEGINs (C#
// may still hold an external that wraps it), like the render-size set.
enum OptTex { O_CLOUD, O_SKINMOT, O_STENCIL, O_SUNMASK /* sun mask */, O_COUNT };
struct OptDesc { int which; DXGI_FORMAT fmt; bool uav; const char* name; uint32_t ffBit; };
const OptDesc kOpt[O_COUNT] = {
    { RT_SHARED_CLOUD,       DXGI_FORMAT_R8_UNORM,     false, "shared CloudCookie", 0u },
    { RT_SHARED_SKIN_MOTION, DXGI_FORMAT_R16G16_FLOAT, true,  "shared SkinMotion",  RT_FF_SKIN_MOTION },
    { RT_SHARED_STENCIL,     DXGI_FORMAT_R8_UNORM,     false, "shared Stencil",     RT_FF_STENCIL },
    { RT_SHARED_SUN_MASK,    DXGI_FORMAT_R8_UNORM,     false, "shared SunMask",     RT_FF_SUN_MASK },
};
struct OptShared {
    InteropTexture cur[O_COUNT], retired[O_COUNT];
    int64_t  curBytes[O_COUNT] = {}, retiredBytes[O_COUNT] = {};
    int      countdown[O_COUNT] = {};
    void*    ptr[O_COUNT] = {};                    // RtGetSharedTexture (under g_sharedMu)
    uint32_t want = 0;                             // RT_FF_STENCIL | RT_FF_SKIN_MOTION of the newest PREWARM
    uint32_t failed = 0;                           // ffBit: creation (or SkinMotionPrewarm) failed; retried at the next PREWARM
    bool     skinMotionOn = false;                 // SkinMotionPrewarm(w, h) returned true for the current texture
    uint32_t cloudSize = 0;                        // render thread: side of the current cloud texture (0 = none)
};
OptShared g_opt;
std::mutex g_cloudMu;                              // RtSetCloudCookie (main thread) -> RT_EVENT_CLOUD_PREWARM (render thread)
int32_t    g_cloudReqSize = 0;
uint32_t   g_cloudReqFmt = 0;
bool CloudOk()   { return g_opt.cur[O_CLOUD].r12 != nullptr; }
bool StencilOk() { return g_opt.cur[O_STENCIL].r12 != nullptr; }
bool SunMaskOk() { return g_opt.cur[O_SUNMASK].r12 != nullptr; }
float Unit01(float x) { return std::isfinite(x) ? std::min(std::max(x, 0.0f), 1.0f) : 0.0f; }
float Finite(float x) { return std::isfinite(x) ? x : 0.0f; }
// FRAME_BEGIN of the main view: take the slot's fresh block (or zero), sanitise it and keep it for the frame. A bit whose
// resource is missing this frame is cleared here, so a kernel never reads a null view as data (a null t25 reads 0 = full shadow):
// CLOUD_* need RT_SHARED_CLOUD and strength > 0; STENCIL_FP_MOTION needs RT_SHARED_STENCIL and RT_FF_STENCIL (C# wrote it);
// SKIN_MOTION needs RT_FF_SKIN_MOTION and the skin motion pass (Skin.cpp). Unknown bits and z / w are cleared.
void ExtTake(int slot, const RtFrameParams& p)
{
    RtFrameExt e = {};
    RtUInt4 tail = {};
    {
        std::lock_guard<std::mutex> lk(g_extMu);
        if (g_extFresh[slot]) { e = g_extRing[slot]; tail = g_extTail[slot]; }      // + tail
        g_extFresh[slot] = false;
    }
    e.cloud.x = Unit01(e.cloud.x); e.cloud.y = Finite(e.cloud.y); e.cloud.z = Finite(e.cloud.z); e.cloud.w = Finite(e.cloud.w);
    e.cloudU = { Finite(e.cloudU.x), Finite(e.cloudU.y), Finite(e.cloudU.z), 0.0f };
    e.cloudV = { Finite(e.cloudV.x), Finite(e.cloudV.y), Finite(e.cloudV.z), 0.0f };
    uint32_t x = e.extFlags.x & (RT_EXT_USED_MASK | RT_EXT_SUN_HISTORY_RESET | RT_EXT_REFL_MASK | RT_EXT_SUNPBR_MASK);   // 0x20: sun-history-reset; reflections: 0x380; sun detail: 0x1800
    if (!CloudOk() || e.cloud.x <= 0.0f) x &= ~(RT_EXT_CLOUD_SUN_AT_HIT | RT_EXT_CLOUD_SHAFTS);
    if (!StencilOk() || !(p.flags & RT_FF_STENCIL)) x &= ~(RT_EXT_STENCIL_FP_MOTION | RT_EXT_LOOK_GUARD);   // + LOOK_GUARD
    if (!g_opt.skinMotionOn || !(p.flags & RT_FF_SKIN_MOTION)) x &= ~RT_EXT_SKIN_MOTION;
    float spec; memcpy(&spec, &e.extFlags.y, 4); spec = Unit01(spec); memcpy(&e.extFlags.y, &spec, 4);
    if (SceneShadowOnlyInstances()) x |= 0x40u | (SceneShadowOnlyMask() << 24);   // RT_EXT_SHADOW_ONLY 0x40 (shadow-only-rows), set by native only, never by C#; their masks in bits 24..31
    uint32_t fogZ = 0u, fogW = 0u;                                                  // the TOD fog words
    if (x & RT_EXT_REFL_FOG) {
        float d; memcpy(&d, &e.extFlags.z, 4); d = Unit01(d); memcpy(&fogZ, &d, 4);
        const uint32_t w = e.extFlags.w;
        fogW = ((w & 0x7C00u) == 0x7C00u || (w & 0x7C000000u) == 0x7C000000u) ? 0u : w;   // a half with exponent 31 = inf / NaN
    }
    // The tail words. Sun detail and foliage need this frame's sun mask (texture 13 + RT_FF_SUN_MASK), specular F0 and foliage
    // this frame's character mask (texture 12 + RT_FF_STENCIL); nothing without the Sun composite kernels. No strength left = the
    // bits go (the frame runs the 1.4 composite, bit-identical). The light colour: finite, 0..64 per channel.
    RtUInt4 sp = {};
    if (x & RT_EXT_SUNPBR) {
        uint32_t w8 = tail.x;
        if (!SunMaskOk() || !(p.flags & RT_FF_SUN_MASK)) w8 &= ~0x00FF00FFu;           // sun detail, foliage
        if (!StencilOk() || !(p.flags & RT_FF_STENCIL)) w8 &= ~0x00FFFF00u;            // specular F0, foliage
        if (!g_p.pso[K_COMPOSITE_SUN] || !g_p.pso[K_COMPOSITE_DIRECT_SUN]) w8 = 0u;
        if (!g_p.pso[K_SUN_FOLIAGE]) w8 &= ~0x00FF0000u;
        sp.x = w8;
        float c3[3]; memcpy(&c3[0], &tail.y, 4); memcpy(&c3[1], &tail.z, 4); memcpy(&c3[2], &tail.w, 4);
        for (float& c : c3) c = std::min(std::max(Finite(c), 0.0f), 64.0f);
        memcpy(&sp.y, &c3[0], 4); memcpy(&sp.z, &c3[1], 4); memcpy(&sp.w, &c3[2], 4);
        if (w8 == 0u) { x &= ~RT_EXT_SUNPBR_MASK; sp = RtUInt4{}; }
    } else x &= ~RT_EXT_SUNPBR_MASK;
    g_extTailSnap[slot] = sp;
    e.extFlags.x = x; e.extFlags.z = fogZ; e.extFlags.w = fogW;                     // (was z = w = 0)
    if (!(x & (RT_EXT_CLOUD_SUN_AT_HIT | RT_EXT_CLOUD_SHAFTS)) && p.gpu.mode.y != RT_DEBUG_CLOUD)
        e.cloud = e.cloudU = e.cloudV = RtFloat4{};   // clouds off: the rows read 0 (debug view 35 keeps them to show the cookie)
    g_extSnap[slot] = e;
    g_extNewest = e;
}
// cb bytes 944..1007 = the block, 1008..1023 = 0.
void ExtWriteCb(uint8_t* cb, const RtFrameExt& e)
{
    memcpy(cb + RT_FRAME_EXT_CB_OFFSET, &e, sizeof(e));
    memset(cb + RT_FRAME_EXT_CB_OFFSET + sizeof(e), 0, kCbStride - RT_FRAME_EXT_CB_OFFSET - sizeof(e));
}
// cb 1008 = gSunPbr of the main view's slot (after ExtWriteCb; zero without RT_EXT_SUNPBR).
void ExtWriteTail(uint8_t* cb, int slot)
{
    memcpy(cb + RT_FRAME_EXT_CB_OFFSET + sizeof(RtFrameExt), &g_extTailSnap[slot & (RT_RING - 1)], sizeof(RtUInt4));
}
static_assert(RT_FRAME_EXT_CB_OFFSET + sizeof(RtFrameExt) + 16u == kCbStride, "ext block ends 16 reserved bytes before kCbStride");
uint32_t AreaRows(const RtFrameParams& p)        // records (2 rows each), clamped to the rows the slot has left
{
    const uint64_t used = (uint64_t)p.gpu.lights.x + p.gpu.reserved0.y + DirectExactRows(p) + DirectManyRows(p);
    if (used >= RT_MAX_LIGHTS) return 0u;
    return std::min(std::min(RT_AREA_COUNT(p.gpu.reserved0.z), (uint32_t)RT_AREA_MAX), (uint32_t)((RT_MAX_LIGHTS - used) / 2u));
}
bool HasAreaRows(const RtFrameParams& p) { return AreaRows(p) != 0u; }
// ---- end area-light shadows state
double SinceInitS();            // diagnostics section below

uint64_t g_lastD12 = 0;         // newest value signalled by our lists
bool     g_reflOn[RT_RING] = {};  // this slot's frame traces / composites reflections (RT_FF_REFL + data + cube copy)
uint64_t g_lightReaders[RT_RING] = {};   // newest D3D12 value of a further view's lists that read this main slot's light rows
ID3D12Resource* g_capU11 = nullptr;   // frame capture: resource behind the u11 descriptor (GI parts) or null
uint64_t g_capU11Gen = 0;             // CapGiPartsGen() of that resource (a new array can reuse a freed one's pointer)
uint64_t g_d11Waited = 0;       // newest D3D12 value D3D11 has GPU-waited for

// main-thread visible (per view: View::sharedPtr, generation, prewarm*)
std::mutex           g_sharedMu;
std::mutex           g_prewarmMu;
// 1.4: RtPrewarm frameFlags bit 31 = bits 16..25 carry the RR resolution scale the host sends in
// 1.4: RtFrameConstants.dyn.w, in thousandths (0 = dyn.w 0: full resolution / debug-rr-scale.txt). Both are
// 1.4: taken out of the stored flags (no RT_FF_* bit lives there). Without bit 31: as before (the newest
// 1.4: FRAME_BEGIN's scale, else the file), so the menu prewarm built context A at full resolution and the
// 1.4: first raid FRAME_BEGIN (dyn.w 0.75) re-created the frame resources and context A.
constexpr uint32_t kPrewarmDnGiven = 0x80000000u, kPrewarmDnShift = 16, kPrewarmDnMask = 0x3FFu << kPrewarmDnShift;   // 1.4
float g_prewarmDn = -1.0f;      // 1.4: dyn.w given with RtPrewarm (-1: none), under g_prewarmMu
// 1.4: RtPrewarm frameFlags bit 30 = "staged": the host pauses ray tracing and issues RT_EVENT_PREWARM again
// every frame until RtGetSharedGeneration changes, so a size change may be built over several render events (StageRun) instead
// of one ~180 ms event. Only a size change is staged (it always ends with generation +1); anything else is built at once. An older
// DLL keeps bit 30 in its stored flags, where no RT_FF_* bit lives (ignored), and builds at once: the host sees the generation
// change after the first event. Taken out of the stored flags like bits 16..25 / 31.
constexpr uint32_t kPrewarmStaged = RT_PREWARM_STAGED;   // ToastRT.h (0x40000000)

// stats (render thread writes, main thread reads under g_statsMu; per view: View::st)
std::timed_mutex g_statsMu;   // timed, so the main thread never blocks forever on it
bool       g_statsInit = false;

// Diagnostics (render thread)
struct RayStats {
    uint32_t last[kStatRegions][kStatPerBin] = {};   // cumulative GPU sums at the previous read (wrapping)
    bool     haveLast[kStatRegions] = {};
    uint64_t sum[kStatRegions][kStatPerBin] = {};    // differences summed over the current 10 s window
    uint32_t frames[kStatRegions] = {};
};
RayStats g_rays;
LONGLONG g_diagLast = 0;        // QPC of the last periodic block
uint32_t g_diagGen = 0;         // scene generation whose "first frame after READY" lines were logged
LONGLONG g_initQpc = 0;         // FramePipelinesCreate = INIT

// one-shot log suppression
uint32_t g_logOnce = 0;
bool Once(uint32_t bit) { if (g_logOnce & bit) return false; g_logOnce |= bit; return true; }

// ---- residency + test pressure ------------------------------------------------------------------------------------
std::vector<ComPtr<ID3D12Resource>> g_pressure;   // debug-vram-pressure.txt: dummy memory at NORMAL priority (testing only)
bool     g_pressureDone = false;
double   g_reservedMB = 0;

// Frame textures (private + shared) at MAXIMUM residency priority; logs the totals with the denoiser's share.
void ApplyFrameResidency()
{
    if (ResidencyDisabled()) return;
    ID3D12Pageable* objs[P_COUNT + RT_SHARED_COUNT + 4];
    UINT n = 0; double mb = 0;
    for (int i = 0; i < P_COUNT; ++i) if (g_r.priv[i]) { objs[n++] = g_r.priv[i].Get(); mb += PageableMB(g_r.priv[i].Get()); }
    for (int i = 0; i < RT_SHARED_COUNT; ++i) if (g_r.shared[i].r12) { objs[n++] = g_r.shared[i].r12.Get(); mb += PageableMB(g_r.shared[i].r12.Get()); }
    if (g_p.stats) { objs[n++] = g_p.stats.Get(); mb += PageableMB(g_p.stats.Get()); }
    if (LightGrid()) { objs[n++] = LightGrid(); mb += PageableMB(LightGrid()); }
    const bool ok = SetMaxResidency(objs, n);
    uint32_t rn = 0; double rmb = 0;
    DenoiserResidency(rn, rmb);
    static uint32_t s_n = 0, s_rn = 0;
    if (n == s_n && rn == s_rn) return;               // unchanged (sun / GI toggles): do not log again
    s_n = n; s_rn = rn;
    Log("residency: %u objects, %.1f MB at MAXIMUM priority (frame %u / %.1f MB%s, denoiser %u / %.1f MB); scene buffers not covered",
        (ok ? n : 0) + rn, (ok ? mb : 0) + rmb, n, mb, ok ? "" : " FAILED", rn, rmb);
}

// IDXGIAdapter3::SetVideoMemoryReservation for what we hold (frame + scene + RR), capped at what the OS allows; logged
// with the budget before / after. Redone when the total moves by more than 32 MB (scene READY / release, context changes).
void UpdateReservation(const char* why)
{
    if (ResidencyDisabled() || !G().adapter) return;
    const double total = TrackedMB("frame") + TrackedMB("scene") + TrackedMB("rr") + TrackedMB("scope") + TrackedMB("rr-scope");
    if (std::fabs(total - g_reservedMB) < 32.0) return;
    DXGI_QUERY_VIDEO_MEMORY_INFO a = {}, b = {};
    if (FAILED(G().adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &a))) return;
    UINT64 want = (UINT64)(total * 1048576.0);
    if (want > a.AvailableForReservation) want = a.AvailableForReservation;
    HRESULT hr = G().adapter->SetVideoMemoryReservation(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, want);
    G().adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &b);
    g_reservedMB = total;
    Log("residency: video-memory reservation %.0f MB (%s; ours %.0f MB, allowed %.0f MB): %s; budget %.0f -> %.0f MB, used %.0f MB",
        want / 1048576.0, why, total, a.AvailableForReservation / 1048576.0, SUCCEEDED(hr) ? "set" : "FAILED",
        a.Budget / 1048576.0, b.Budget / 1048576.0, b.CurrentUsage / 1048576.0);
}

// Testing aid: if rt\debug-vram-pressure.txt holds a number of MB, allocate that much dummy memory on our device at
// NORMAL priority after the first PREWARM (the menu prewarm), write it once so it is really resident, free it at SHUTDOWN.
// The file is not part of a release install.
void ApplyTestPressure()
{
    if (g_pressureDone) return;
    g_pressureDone = true;
    const wchar_t* dir = PluginDir();
    wchar_t path[MAX_PATH];
    if (!dir || swprintf(path, MAX_PATH, L"%ls\\debug-vram-pressure.txt", dir) < 0) return;
    FILE* f = _wfopen(path, L"rb");
    if (!f) return;
    char line[64] = {};
    if (!fgets(line, sizeof(line), f)) line[0] = 0;
    fclose(f);
    const int mb = atoi(line);
    if (mb <= 0 || mb > 16384) { Log("debug-vram-pressure.txt: %d MB: no test pressure (1..16384 MB turns it on)", mb); return; }
    double used0 = 0, budget0 = 0; VramQuery(used0, budget0);
    const int chunk = 128;
    for (int got = 0; got < mb; got += chunk) {
        const uint64_t bytes = (uint64_t)((mb - got) < chunk ? (mb - got) : chunk) * 1048576ull;
        ComPtr<ID3D12Resource> r = CreateBuffer(bytes, D3D12_HEAP_TYPE_DEFAULT, kCOM, D3D12_RESOURCE_FLAG_NONE, "TEST vram pressure");
        if (!r) break;
        ID3D12Pageable* pg = r.Get(); D3D12_RESIDENCY_PRIORITY pr = D3D12_RESIDENCY_PRIORITY_NORMAL;
        G().d12->SetResidencyPriority(1, &pg, &pr);
        g_pressure.push_back(r);
    }
    // Write every buffer once (copy chain) so its pages are really touched.
    if (g_pressure.size() >= 2) {
        if (ID3D12GraphicsCommandList4* cl = OneShotBegin()) {
            for (size_t i = 0; i < g_pressure.size(); ++i) {
                ID3D12Resource* dst = g_pressure[i].Get(); ID3D12Resource* src = g_pressure[(i + 1) % g_pressure.size()].Get();
                const UINT64 n = std::min(dst->GetDesc().Width, src->GetDesc().Width);
                D3D12_RESOURCE_BARRIER bb[2] = {};
                bb[0].Type = bb[1].Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
                bb[0].Transition.pResource = dst; bb[0].Transition.StateBefore = kCOM; bb[0].Transition.StateAfter = D3D12_RESOURCE_STATE_COPY_DEST;
                bb[1].Transition.pResource = src; bb[1].Transition.StateBefore = kCOM; bb[1].Transition.StateAfter = D3D12_RESOURCE_STATE_COPY_SOURCE;
                bb[0].Transition.Subresource = bb[1].Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
                cl->ResourceBarrier(2, bb);
                cl->CopyBufferRegion(dst, 0, src, 0, n);
                std::swap(bb[0].Transition.StateBefore, bb[0].Transition.StateAfter);
                std::swap(bb[1].Transition.StateBefore, bb[1].Transition.StateAfter);
                cl->ResourceBarrier(2, bb);
            }
            OneShotSubmitAndWait(20000);
        }
    }
    double used1 = 0, budget1 = 0; VramQuery(used1, budget1);
    Log("debug-vram-pressure.txt: TEST pressure %zu x %d MB = %d MB requested, %zu buffers at NORMAL priority, written once; "
        "VRAM used %.0f -> %.0f MB, budget %.0f -> %.0f MB", g_pressure.size(), chunk, mb, g_pressure.size(), used0, used1, budget0, budget1);
}

// ---- composite flag bits that native code ORs into gpu.mode.x (the C# side leaves them 0) ----------------------------
// RT_CF_HUE_TOE: on by default; rt\debug-composite-hue.txt with first line "0" turns it off (per-channel toe, for A/B
// comparisons).
uint32_t NativeModeBitsImpl()
{
    static int s = -1;
    if (s < 0) {
        s = 1;
        const wchar_t* dir = PluginDir(); wchar_t path[MAX_PATH];
        FILE* f = (dir && swprintf(path, MAX_PATH, L"%ls\\debug-composite-hue.txt", dir) > 0) ? _wfopen(path, L"rb") : nullptr;
        if (f) { char line[16] = {}; if (!fgets(line, sizeof(line), f)) line[0] = 0; fclose(f); s = line[0] == '0' ? 0 : 1; }
        Log("composite: hue-preserving gamma toe %s%s", s ? "on" : "off (per-channel toe)", f ? " (debug-composite-hue.txt)" : " (default)");
    }
    static int a = -1;
    if (a < 0) {   // RT_CF_AO_POST: on by default (AO applied after the gamma curve keeps covered pixels much closer to the
        a = 1;     // game's own brightness); rt\debug-composite-ao.txt "0" turns it off (AO inside the curve)
        const wchar_t* dir = PluginDir(); wchar_t path[MAX_PATH];
        FILE* f = (dir && swprintf(path, MAX_PATH, L"%ls\\debug-composite-ao.txt", dir) > 0) ? _wfopen(path, L"rb") : nullptr;
        if (f) { char line[16] = {}; if (!fgets(line, sizeof(line), f)) line[0] = 0; fclose(f); a = line[0] == '0' ? 0 : 1; }
        Log("composite: AO %s%s", a ? "after the gamma curve as ao^(1/2.4)" : "inside the gamma curve (as before)", f ? " (debug-composite-ao.txt)" : " (default)");
    }
    return (s ? RT_CF_HUE_TOE : 0u) | (a ? RT_CF_AO_POST : 0u);
}

// ---- small helpers --------------------------------------------------------------------------------------------
double QpcMs(LONGLONG ticks)
{
    static LARGE_INTEGER f = {};
    if (!f.QuadPart) QueryPerformanceFrequency(&f);
    return f.QuadPart ? (double)ticks * 1000.0 / (double)f.QuadPart : 0.0;
}
LONGLONG Qpc() { LARGE_INTEGER t; QueryPerformanceCounter(&t); return t.QuadPart; }

D3D12_CPU_DESCRIPTOR_HANDLE Cpu(UINT i)     { D3D12_CPU_DESCRIPTOR_HANDLE h = g_p.heapCpu;    h.ptr += (SIZE_T)i * g_p.inc; return h; }
D3D12_GPU_DESCRIPTOR_HANDLE Gpu(UINT i)     { D3D12_GPU_DESCRIPTOR_HANDLE h = g_p.heapGpu;    h.ptr += (UINT64)i * g_p.inc; return h; }
D3D12_CPU_DESCRIPTOR_HANDLE CpuOnly(UINT i) { D3D12_CPU_DESCRIPTOR_HANDLE h = g_p.cpuHeapCpu; h.ptr += (SIZE_T)i * g_p.inc; return h; }

int64_t AllocBytes(ID3D12Resource* r)
{
    if (!r) return 0;
    D3D12_RESOURCE_DESC d = r->GetDesc();
    D3D12_RESOURCE_ALLOCATION_INFO ai = G().d12->GetResourceAllocationInfo(0, 1, &d);
    return ai.SizeInBytes == UINT64_MAX ? 0 : (int64_t)ai.SizeInBytes;
}
int64_t EstimateTex(uint32_t w, uint32_t h, DXGI_FORMAT f, bool uav)
{
    D3D12_RESOURCE_DESC d = {};
    d.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D; d.Width = w; d.Height = h; d.DepthOrArraySize = 1; d.MipLevels = 1;
    d.Format = f; d.SampleDesc.Count = 1; d.Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN;
    d.Flags = uav ? D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS : D3D12_RESOURCE_FLAG_NONE;
    D3D12_RESOURCE_ALLOCATION_INFO ai = G().d12->GetResourceAllocationInfo(0, 1, &d);
    return ai.SizeInBytes == UINT64_MAX ? 0 : (int64_t)ai.SizeInBytes;
}
double MB(int64_t b) { return (double)b / (1024.0 * 1024.0); }

// View format for a (possibly typeless) resource format.
DXGI_FORMAT ViewFormat(DXGI_FORMAT f, bool srgb)
{
    switch (f) {
    case DXGI_FORMAT_R8G8B8A8_TYPELESS:     return srgb ? DXGI_FORMAT_R8G8B8A8_UNORM_SRGB : DXGI_FORMAT_R8G8B8A8_UNORM;
    case DXGI_FORMAT_R8G8B8A8_UNORM:        return srgb ? DXGI_FORMAT_R8G8B8A8_UNORM_SRGB : f;   // only valid typeless; logged
    case DXGI_FORMAT_R10G10B10A2_TYPELESS:  return DXGI_FORMAT_R10G10B10A2_UNORM;
    case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
    case DXGI_FORMAT_R32_TYPELESS:          return DXGI_FORMAT_R32_FLOAT;
    default:                                return f;
    }
}

void NullSrv(D3D12_CPU_DESCRIPTOR_HANDLE h)
{
    D3D12_SHADER_RESOURCE_VIEW_DESC d = {};
    d.Format = DXGI_FORMAT_R8G8B8A8_UNORM; d.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
    d.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING; d.Texture2D.MipLevels = 1;
    G().d12->CreateShaderResourceView(nullptr, &d, h);
}
void NullUav(D3D12_CPU_DESCRIPTOR_HANDLE h)
{
    D3D12_UNORDERED_ACCESS_VIEW_DESC d = {};
    d.Format = DXGI_FORMAT_R8G8B8A8_UNORM; d.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
    G().d12->CreateUnorderedAccessView(nullptr, nullptr, &d, h);
}
// 1.4: null views whose type matches the HLSL declaration (t24 StructuredBuffer stride 16, t27 ByteAddressBuffer, u30 RG16F).
void NullBufSrv(D3D12_CPU_DESCRIPTOR_HANDLE h, bool raw)
{
    D3D12_SHADER_RESOURCE_VIEW_DESC d = {};
    d.Format = raw ? DXGI_FORMAT_R32_TYPELESS : DXGI_FORMAT_UNKNOWN; d.ViewDimension = D3D12_SRV_DIMENSION_BUFFER;
    d.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    d.Buffer.FirstElement = 0; d.Buffer.NumElements = 1; d.Buffer.StructureByteStride = raw ? 0u : 16u;
    d.Buffer.Flags = raw ? D3D12_BUFFER_SRV_FLAG_RAW : D3D12_BUFFER_SRV_FLAG_NONE;
    G().d12->CreateShaderResourceView(nullptr, &d, h);
}
void NullUavFmt(D3D12_CPU_DESCRIPTOR_HANDLE h, DXGI_FORMAT f)
{
    D3D12_UNORDERED_ACCESS_VIEW_DESC d = {};
    d.Format = f; d.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
    G().d12->CreateUnorderedAccessView(nullptr, nullptr, &d, h);
}
void Srv(ID3D12Resource* r, DXGI_FORMAT f, D3D12_CPU_DESCRIPTOR_HANDLE h)
{
    if (!r) { NullSrv(h); return; }
    D3D12_SHADER_RESOURCE_VIEW_DESC d = {};
    d.Format = f; d.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
    d.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING; d.Texture2D.MipLevels = 1;
    G().d12->CreateShaderResourceView(r, &d, h);
}
void Uav(ID3D12Resource* r, DXGI_FORMAT f, D3D12_CPU_DESCRIPTOR_HANDLE h)
{
    if (!r) { NullUav(h); return; }
    D3D12_UNORDERED_ACCESS_VIEW_DESC d = {};
    d.Format = f; d.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
    G().d12->CreateUnorderedAccessView(r, nullptr, &d, h);
}

// Fixed-capacity barrier batch (no allocations per frame).
struct Barriers {
    D3D12_RESOURCE_BARRIER b[32];
    UINT n = 0;
    void T(ID3D12Resource* r, D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to)
    {
        if (!r || from == to || n >= 32) return;
        D3D12_RESOURCE_BARRIER& x = b[n++];
        x = {};
        x.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        x.Transition.pResource = r; x.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        x.Transition.StateBefore = from; x.Transition.StateAfter = to;
    }
    void U(ID3D12Resource* r)
    {
        if (n >= 32) return;
        D3D12_RESOURCE_BARRIER& x = b[n++];
        x = {};
        x.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV; x.UAV.pResource = r;
    }
    void Flush(ID3D12GraphicsCommandList* cl) { if (n) cl->ResourceBarrier(n, b); n = 0; }
};

ID3D12Resource* P(int i) { return Cur().r.priv[i].Get(); }
ID3D12Resource* S(int i) { return Cur().r.shared[i].r12.Get(); }

// The shared inputs between COMMON and NPSR (every list reads some of them; the traces read InDepth/InGBuffer2).
void SharedInputs(Barriers& b, bool toRead)
{
    for (int i = RT_SHARED_DEPTH; i <= RT_SHARED_GBUFFER2; ++i)
        b.T(S(i), toRead ? kCOM : kNPSR, toRead ? kNPSR : kCOM);
    b.T(S(RT_SHARED_INDOOR), toRead ? kCOM : kNPSR, toRead ? kNPSR : kCOM);   // t17 (GI trace + composite read it)
    if (Cur().id == RT_VIEW_MAIN)                                            // reflections are main-view only
        b.T(ReflCube(), toRead ? kCOM : kNPSR, toRead ? kNPSR : kCOM);       // t20, the game's cubemap copy (null: none)
    // 1.4 (null while absent = no barrier): t25 the cloud cookie (both views read it), t26 the stencil mask (main view only)
    b.T(g_opt.cur[O_CLOUD].r12.Get(), toRead ? kCOM : kNPSR, toRead ? kNPSR : kCOM);
    if (Cur().id == RT_VIEW_MAIN) b.T(g_opt.cur[O_STENCIL].r12.Get(), toRead ? kCOM : kNPSR, toRead ? kNPSR : kCOM);
    if (Cur().id == RT_VIEW_MAIN) b.T(g_opt.cur[O_SUNMASK].r12.Get(), toRead ? kCOM : kNPSR, toRead ? kNPSR : kCOM);   // t28
}

void Stamp(ID3D12GraphicsCommandList* cl, int slot, int stage, bool end)
{
    cl->EndQuery(g_p.queries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, Cur().queryBase + (UINT)slot * kQueriesPerSlot + QPair(stage) * 2 + (end ? 1 : 0));
}
// Query pairs that are not stages (the sun-shaft sub-times, pairs kQPairSun*): the same ring layout as Stamp / Resolve.
void StampPair(ID3D12GraphicsCommandList* cl, int slot, UINT pair, bool end)
{
    cl->EndQuery(g_p.queries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, Cur().queryBase + (UINT)slot * kQueriesPerSlot + pair * 2 + (end ? 1 : 0));
}
void ResolvePairs(ID3D12GraphicsCommandList* cl, int slot, UINT firstPair, UINT pairs)
{
    const UINT first = Cur().queryBase + (UINT)slot * kQueriesPerSlot + firstPair * 2;
    cl->ResolveQueryData(g_p.queries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, first, pairs * 2, g_p.readback.Get(), (UINT64)first * 8);
}
void Resolve(ID3D12GraphicsCommandList* cl, int slot, int firstStage, int lastStage)
{
    UINT first = Cur().queryBase + (UINT)slot * kQueriesPerSlot + QPair(firstStage) * 2, count = (QPair(lastStage) - QPair(firstStage) + 1) * 2;
    cl->ResolveQueryData(g_p.queries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, first, count, g_p.readback.Get(), (UINT64)first * 8);
}

// ---- ray statistics ----------------------------------------------------------------------------------------------
void StatsUav(D3D12_CPU_DESCRIPTOR_HANDLE h)      // raw view of the counters (null raw view when they do not exist)
{
    D3D12_UNORDERED_ACCESS_VIEW_DESC d = {};
    d.Format = DXGI_FORMAT_R32_TYPELESS; d.ViewDimension = D3D12_UAV_DIMENSION_BUFFER;
    d.Buffer.FirstElement = 0; d.Buffer.NumElements = kStatBytes / 4; d.Buffer.Flags = D3D12_BUFFER_UAV_FLAG_RAW;
    G().d12->CreateUnorderedAccessView(g_p.stats.Get(), nullptr, &d, h);
}
// Before a trace kernel: counters COMMON -> UAV (flushed by the caller's next Flush).
// Ray statistics are collected by the main view only (the counters are one buffer).
bool StatsOn() { return g_p.stats && Cur().id == RT_VIEW_MAIN; }
void StatsToUav(Barriers& b) { if (StatsOn()) b.T(g_p.stats.Get(), kCOM, kUAV); }
// After it: UAV -> COPY_SOURCE, copy the region into the slot's readback, back to COMMON.
void StatsCopy(ID3D12GraphicsCommandList* cl, Barriers& b, int slot, int region)
{
    if (!StatsOn()) return;
    b.T(g_p.stats.Get(), kUAV, D3D12_RESOURCE_STATE_COPY_SOURCE);
    b.Flush(cl);
    cl->CopyBufferRegion(g_p.statsReadback.Get(), (UINT64)slot * kStatBytes + (UINT64)region * kStatRegionBytes,
                         g_p.stats.Get(), (UINT64)region * kStatRegionBytes, kStatRegionBytes);
    b.T(g_p.stats.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, kCOM);
    b.Flush(cl);
    Main().slot[slot].statsCopied |= 1u << region;   // ray statistics: main view only
}
// Once the slot's previous use is complete (after WaitCpu): sum the bins, add the difference to the window.
void ReadSlotStats(int slot)
{
    Slot& s = Main().slot[slot];
    const uint32_t copied = s.statsCopied;
    s.statsCopied = 0;
    if (!g_p.statsPtr) return;
    for (int r = 0; r < (int)kStatRegions; ++r) {
        if (!(copied & (1u << r))) continue;
        const uint32_t* q = reinterpret_cast<const uint32_t*>(g_p.statsPtr + (size_t)slot * kStatBytes + (size_t)r * kStatRegionBytes);
        uint32_t cur[kStatPerBin] = {};
        for (UINT bin = 0; bin < kStatBins; ++bin)
            for (UINT c = 0; c < kStatPerBin; ++c) cur[c] += q[bin * kStatPerBin + c];
        if (g_rays.haveLast[r]) {
            for (UINT c = 0; c < kStatPerBin; ++c) g_rays.sum[r][c] += (uint32_t)(cur[c] - g_rays.last[r][c]);
            ++g_rays.frames[r];
        }
        memcpy(g_rays.last[r], cur, sizeof(cur));
        g_rays.haveLast[r] = true;
    }
}

// The constant buffer of a view's ring slot (kCbStride units in the upload ring).
UINT CbIndex(const View& v, int slot) { return v.cbBase + (UINT)slot * v.cbPerSlot; }
void Bind(ID3D12GraphicsCommandList* cl, int slot)
{
    const View& v = Cur();
    ID3D12DescriptorHeap* heaps[] = { g_p.heap.Get() };
    cl->SetDescriptorHeaps(1, heaps);
    cl->SetComputeRootSignature(g_p.rs.Get());
    cl->SetComputeRootConstantBufferView(RP_FRAME_CBV, g_p.upload->GetGPUVirtualAddress() + (UINT64)CbIndex(v, slot) * kCbStride);
    cl->SetComputeRootShaderResourceView(RP_TLAS, SceneReady() ? SceneTlas() : 0);
    cl->SetComputeRootDescriptorTable(RP_SRV_TABLE, Gpu(v.heapBase + kHeapSrv));
    cl->SetComputeRootDescriptorTable(RP_UAV_TABLE, Gpu(v.heapBase + kHeapUav));
    cl->SetComputeRootDescriptorTable(RP_SCENE_TABLE, Gpu(v.heapBase + kHeapScene + kSceneSrvCount * (UINT)slot));
}
void Run(ID3D12GraphicsCommandList* cl, int k, uint32_t w, uint32_t h, uint32_t z = 0u)
{
    const bool stats = StatsOn() && (k == K_TRACE_SUN || k == K_TRACE_GI || k == K_TRACE_GI_NL || k == K_TRACE_GI_FEW ||
                                     k == K_TRACE_GI_MB || k == K_TRACE_GI_NL_MB || k == K_TRACE_GI_FEW_MB ||
                                     (k >= K_TRACE_GI_R1 && k <= K_TRACE_GI_FEW_MB_R1) ||   // 1.4: one-GI-ray twins
                                     k == K_TRACE_DIRECT || k == K_TRACE_DIRECT_MANY ||
                                     k == K_TRACE_AREA || k == K_AREA_TEMPORAL);   // gPass.y bit 0: collect ray statistics (u10)
    const bool comp = k == K_COMPOSITE || k == K_COMPOSITE_DIRECT || k == K_COMPOSITE_DEBUG || k == K_COMPOSITE_DIRECT_DEBUG   // 1.4
                      || k == K_COMPOSITE_SUN || k == K_COMPOSITE_DIRECT_SUN;
    const uint32_t pass[4] = { kKernels[k].pass, stats ? 1u : 0u, z, comp ? DnScalePassW(Cur().id) : 0u };   // z = RT_DPASS_*, w = reduced RR size
    cl->SetPipelineState(g_p.pso[k].Get());
    cl->SetComputeRoot32BitConstants(RP_PASS_CONSTANTS, 4, pass, 0);
    cl->Dispatch((w + 7) / 8, (h + 7) / 8, 1);
}
// 1.4: the one-GI-ray twin of a GI kernel when the frame traces one GI ray per pixel (gKnobs.x 0 / 1; the
// kernel clamps it to 1..4) and the twin's PSO exists. Same body with the ray loop's state compiled out (fewer registers,
// higher occupancy), bit-identical output.
int GiOneRay(int k, uint32_t giRays)
{
    if (giRays > 1u) return k;
    // no twin for CSTraceGiNoLamps (single bounce, no lamps): no measured gain ('lamps off' 0.376 -> 0.382 ms)
    const int t = k == K_TRACE_GI ? K_TRACE_GI_R1 : k == K_TRACE_GI_FEW ? K_TRACE_GI_FEW_R1 :
                  k == K_TRACE_GI_MB ? K_TRACE_GI_MB_R1 : k == K_TRACE_GI_NL_MB ? K_TRACE_GI_NL_MB_R1 :
                  k == K_TRACE_GI_FEW_MB ? K_TRACE_GI_FEW_MB_R1 : -1;
    return t >= 0 && g_p.pso[t] ? t : k;
}
// 1.4: the composite kernel of a frame. The picture kernels (CSComposite / CSCompositeDirect) carry no debug-view
// code (composite.hlsl withDebug); a frame whose constants select a debug view (mode.y != 0, the value uploaded to gMode.y)
// runs the *Debug twin. A missing *Debug PSO (optional) leaves the picture kernel: debug views then show the picture.
// sunPbr = the frame kept RT_EXT_SUNPBR (main view): the picture kernel with the sun relight (the *Debug twins
// carry it too); a missing Sun PSO leaves the 1.4 kernel (ExtTake already cleared the words then).
int CompositeKernel(bool direct, uint32_t debugView, bool sunPbr = false)
{
    const int k = direct ? K_COMPOSITE_DIRECT : K_COMPOSITE;
    const int ks = direct ? K_COMPOSITE_DIRECT_SUN : K_COMPOSITE_SUN;
    if (debugView == 0u) return sunPbr && g_p.pso[ks] ? ks : k;         // (was: return k)
    const int d = direct ? K_COMPOSITE_DIRECT_DEBUG : K_COMPOSITE_DEBUG;
    return g_p.pso[d] ? d : k;
}
// Clear a private texture (must be in UNORDERED_ACCESS) to its neutral value: used when its producer is skipped so
// every consumer (RR, sun apply, composite, debug views) reads defined data.
void Clear(ID3D12GraphicsCommandList* cl, int p)
{
    const PrivDesc& d = kPriv[p];
    ID3D12Resource* r = P(p);
    if (!r) return;
    UINT gpuIdx, cpuIdx;
    if (d.uav >= 0) { gpuIdx = kHeapUav + (UINT)d.uav; cpuIdx = (UINT)d.uav; }
    else            { gpuIdx = kHeapExtra + (UINT)d.extra; cpuIdx = kUavCount + (UINT)d.extra; }
    cl->ClearUnorderedAccessViewFloat(Gpu(Cur().heapBase + gpuIdx), CpuOnly(Cur().cpuBase + cpuIdx), r, d.clear, 0, nullptr);
}

DenoiserIo Io()
{
    DenoiserIo io = {};
    io.linearDepth = P(P_LINDEPTH); io.motion = P(P_MOTION); io.normals = P(P_NORMALS);
    io.diffuseAlbedo = P(P_DIFFALB); io.specularAlbedo = P(P_SPECALB);
    io.giIn = P(P_GI_NOISY); io.giOut = P(P_GI_DEN); io.aoIn = P(P_AO_NOISY); io.aoOut = P(P_AO_DEN);
    io.sunIn = P(P_SUN_NOISY); io.sunOut = P(P_SUN_DEN); io.debugOut = P(P_RR_DEBUG);
    io.reflIn = P(P_REFL_NOISY); io.reflOut = P(P_REFL_DEN);
    return io;
}

// Frame capture: the live resources for the capture hooks.
CapLive Live()
{
    CapLive l = {};
    for (int i = 0; i < RT_SHARED_COUNT; ++i) l.shared[i] = S(i);
    l.linDepth = P(P_LINDEPTH); l.motion = P(P_MOTION); l.normals = P(P_NORMALS); l.diffAlb = P(P_DIFFALB); l.specAlb = P(P_SPECALB);
    l.giNoisy = P(P_GI_NOISY); l.aoNoisy = P(P_AO_NOISY); l.sunNoisy = P(P_SUN_NOISY);
    l.giDen = P(P_GI_DEN); l.aoDen = P(P_AO_DEN); l.sunDen = P(P_SUN_DEN); l.rrDebug = P(P_RR_DEBUG);
    l.w = Cur().r.w; l.h = Cur().r.h; l.traceW = Cur().r.traceW;
    l.stencil = Cur().id == RT_VIEW_MAIN ? g_opt.cur[O_STENCIL].r12.Get() : nullptr;   // capture in.stencil
    return l;
}
void CapU11(ID3D12Resource* r)
{
    const uint64_t gen = r ? CapGiPartsGen() : 0;
    if (r == g_capU11 && gen == g_capU11Gen) return;   // (was: r == g_capU11 only: a stale u11 after pointer reuse)
    g_capU11 = r; g_capU11Gen = gen;
    if (!r) { NullUav(Cpu(kHeapUav + 11)); return; }
    D3D12_UNORDERED_ACCESS_VIEW_DESC d = {};
    d.Format = DXGI_FORMAT_R16G16B16A16_FLOAT; d.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2DARRAY;
    d.Texture2DArray.ArraySize = r->GetDesc().DepthOrArraySize;
    G().d12->CreateUnorderedAccessView(r, nullptr, &d, Cpu(kHeapUav + 11));
}
struct CapTimer {                     // CPU time of the capture hooks of one slot (render thread)
    int slot; LONGLONG t0;
    explicit CapTimer(int s) : slot(s), t0(Qpc()) {}
    ~CapTimer() { CapAddCpu(slot, QpcMs(Qpc() - t0)); }
};

// D3D11 must GPU-wait for our newest signal before it signals the shared fence itself (see the header comment).
void SyncD11ToD12()
{
    if (g_lastD12 > g_d11Waited) { Wait11(g_lastD12); g_d11Waited = g_lastD12; }
}

// ---- async lists --------------------------------------------------------------------------------------------------
// Measured (Customs timelines): our DIRECT queue and Unity's D3D11 context share the 3D engine
// and are time-sliced (no concurrent work), so every list ms of ours is added to Unity's frame. With async lists, lists A
// and B of the main view run on a COMPUTE queue of our device (a separate engine): they can run while D3D11 renders the
// sun's shadow map and the lights between E1 and E3. Same lists, same order, same fence values (Signal12Q / Wait12Q keep
// the monotonic rule); list C, list D, scope views and one-shots stay on the direct queue.
// rt\debug-async-lists.txt first line "0" = off, "1" = on; default AsyncListsDefault.
constexpr int kAsyncListsDefault = 0;   // set from the measured A/B
struct AsyncLists {
    int wanted = -1;
    ID3D12Device5* dev = nullptr;         // the device the queue belongs to
    ComPtr<ID3D12CommandQueue> q;
    uint64_t waited = 0;                  // highest fence value this queue already GPU-waits for
    bool failed = false;
} g_aq;
bool AsyncListsWanted()
{
    if (g_aq.wanted < 0) {
        g_aq.wanted = kAsyncListsDefault;
        const wchar_t* dir = PluginDir(); wchar_t path[MAX_PATH];
        FILE* f = (dir && swprintf(path, MAX_PATH, L"%ls\\debug-async-lists.txt", dir) > 0) ? _wfopen(path, L"rb") : nullptr;
        if (f) { char line[16] = {}; if (!fgets(line, sizeof(line), f)) line[0] = 0; fclose(f); g_aq.wanted = line[0] == '0' ? 0 : 1; }
        Log("frame: async lists %s%s", g_aq.wanted ? "on (lists A/B on a compute queue)" : "off (all lists on the direct queue)",
            f ? " (debug-async-lists.txt)" : " (default)");
    }
    return g_aq.wanted == 1;
}
// Main view, before list A is recorded: true when lists A/B are compute lists on g_aq.q. The first time (and after the
// lists or the device were re-created) the GPU is drained and the allocators/lists of A and B are swapped for compute ones.
bool AsyncListsReady(View& v)
{
    if (v.id != RT_VIEW_MAIN || g_aq.failed || !AsyncListsWanted()) return false;
    ID3D12Device5* dev = G().d12.Get();
    if (!dev || !v.list[0] || !v.list[1]) return false;
    if (g_aq.q && g_aq.dev == dev && v.list[0]->GetType() == D3D12_COMMAND_LIST_TYPE_COMPUTE &&
        v.list[1]->GetType() == D3D12_COMMAND_LIST_TYPE_COMPUTE) return true;
    auto fail = [](const char* what, HRESULT hr) { g_aq.failed = true; Log("frame: async lists off: %s failed 0x%08lx", what, (unsigned long)hr); return false; };
    if (!QuiesceGpu()) return false;                  // the old allocators may still be in flight
    g_d11Waited = g_lastD12;
    HRESULT hr;
    if (!g_aq.q || g_aq.dev != dev) {
        D3D12_COMMAND_QUEUE_DESC qd = {};
        qd.Type = D3D12_COMMAND_LIST_TYPE_COMPUTE;
        qd.Priority = D3D12_COMMAND_QUEUE_PRIORITY_NORMAL;
        ComPtr<ID3D12CommandQueue> q;
        if (FAILED(hr = dev->CreateCommandQueue(&qd, IID_PPV_ARGS(&q)))) return fail("compute queue", hr);
        q->SetName(L"ToastRT async lists");
        UINT64 f = 0;
        q->GetTimestampFrequency(&f);
        if (f != G().timestampFreq) { g_aq.failed = true; Log("frame: async lists off: compute timestamp frequency %llu != direct %llu", (unsigned long long)f, (unsigned long long)G().timestampFreq); return false; }
        g_aq.q = q; g_aq.dev = dev; g_aq.waited = 0;
    }
    ComPtr<ID3D12CommandAllocator> al[RT_RING][2];
    ComPtr<ID3D12GraphicsCommandList> li[2];
    for (int s = 0; s < RT_RING; ++s)
        for (int l = 0; l < 2; ++l)
            if (FAILED(hr = dev->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COMPUTE, IID_PPV_ARGS(&al[s][l])))) return fail("compute allocator", hr);
    for (int l = 0; l < 2; ++l) {
        if (FAILED(hr = dev->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COMPUTE, al[0][l].Get(), nullptr, IID_PPV_ARGS(&li[l])))) return fail("compute list", hr);
        li[l]->Close();
    }
    for (int s = 0; s < RT_RING; ++s) for (int l = 0; l < 2; ++l) v.slot[s].alloc[l] = al[s][l];
    for (int l = 0; l < 2; ++l) v.list[l] = li[l];
    Log("frame: async lists ready: lists A/B of the main view on a compute queue (timestamp frequency %llu)", (unsigned long long)G().timestampFreq);
    return true;
}

bool BeginList(int li, int slot)
{
    View& vw = Cur();
    ID3D12CommandAllocator* a = vw.slot[slot].alloc[li].Get();
    HRESULT hr = vw.list[li]->Reset(a, nullptr);
    if (FAILED(hr)) { Fail(RT_STATUS_DISPATCH_FAILED, "view %d list %c Reset failed 0x%08lx", vw.id, 'A' + li, (unsigned long)hr); return false; }
    TlListBegin(vw.list[li].Get(), vw.tlList[li]);
    return true;
}
// Close + execute + signal. Returns the signalled value or 0 on failure (Fail called; nothing may wait on it).
uint64_t SubmitList(int li)
{
    View& vw = Cur();
    ID3D12GraphicsCommandList* cl = vw.list[li].Get();
    const int tl = vw.tlList[li];
    TlListEnd(cl, tl);
    HRESULT hr = cl->Close();
    if (FAILED(hr)) { Fail(RT_STATUS_DISPATCH_FAILED, "view %d list %c Close failed 0x%08lx", vw.id, 'A' + li, (unsigned long)hr); return 0; }
    if (!Healthy()) { TlListSubmitted(tl, 0); return 0; }   // a failed ffx dispatch inside the list: do not execute it (timeline: not run)
    ID3D12CommandList* lists[] = { cl };
    uint64_t v;
    if (cl->GetType() == D3D12_COMMAND_LIST_TYPE_COMPUTE && g_aq.q) {   // async lists A/B (compute queue)
        g_aq.q->ExecuteCommandLists(1, lists);
        v = Signal12Q(g_aq.q.Get(), g_aq.waited);
    } else {
        G().queue->ExecuteCommandLists(1, lists);
        v = Signal12();
    }
    TlListSubmitted(tl, v);
    if (CheckDeviceLost() || !Healthy()) return 0;
    g_lastD12 = v;
    return v;
}

// ---- timestamps / stats ---------------------------------------------------------------------------------------
// Every frame pushes one entry per stage, -1 when the stage did not run, so the mean covers the last 60 frames and ages
// out (to -1) once a stage stops running (e.g. sun apply, or the D3D11 sun wait when E2 no longer fires) instead of
// keeping its old mean forever.
void PushStage(int stage, float ms)   // into the current view's statistics (caller holds g_statsMu)
{
    StageStats& t = Cur().st;
    t.lastMs[stage] = ms;
    t.hist[stage][t.histPos[stage]] = ms;
    t.histPos[stage] = (t.histPos[stage] + 1) % kAvgFrames;
    if (t.histN[stage] < kAvgFrames) ++t.histN[stage];
    if (ms >= 0.0f) { t.winSum[stage] += ms; if (ms > t.winMax[stage]) t.winMax[stage] = ms; ++t.winN[stage]; }
}
void StatsInit()
{
    std::lock_guard<std::timed_mutex> lk(g_statsMu);
    for (View& v : g_view)
        for (int i = 0; i < RT_STAGE_COUNT; ++i) {
            v.st.lastMs[i] = -1.0f; v.st.histN[i] = 0; v.st.histPos[i] = 0;
            v.st.winSum[i] = 0; v.st.winMax[i] = 0; v.st.winN[i] = 0;
        }
    g_statsInit = true;
}
// D3D11 timer index of a stage: the timers are per ring slot and stage (Device.cpp); further views time their D3D11 stages
// under stage indices the main view never times with D3D11 (the D3D12 stages 0..2), so the two views never share a timer.
int D11Stage(int stage)
{
    if (Cur().id == RT_VIEW_MAIN) return stage;
    return stage == RT_STAGE_D3D11_COPY_IN ? 0 : stage == RT_STAGE_D3D11_WAIT_SUN ? 1 : 2;
}
// Called once the slot's previous use is complete on the GPU (after WaitCpu), before anything is re-recorded.
void ReadSlotTimings(int slot, float& rrSunMs, float& rrGiMs)
{
    Slot& s = Cur().slot[slot];
    rrSunMs = rrGiMs = -1.0f;
    if (!s.readPending) return;
    s.readPending = false;
    const uint64_t* q = g_p.readbackPtr + Cur().queryBase + (size_t)slot * kQueriesPerSlot;
    const bool main = Cur().id == RT_VIEW_MAIN;
    if (main) TlSlotStages(slot, q, (int)kQueriesPerSlot, s.ranStages, s.lists);
    const double freq = (double)G().timestampFreq;
    // The D3D11 driver calls happen before the stats lock is taken, so a fault inside them can never leave it held.
    const float d11CopyIn = D11TimerResultMs(slot, D11Stage(RT_STAGE_D3D11_COPY_IN));
    const float d11WaitSun = D11TimerResultMs(slot, D11Stage(RT_STAGE_D3D11_WAIT_SUN));
    const float d11WaitEnd = D11TimerResultMs(slot, D11Stage(RT_STAGE_D3D11_WAIT_END));
    std::lock_guard<std::timed_mutex> lk(g_statsMu);
    uint64_t first = 0, last = 0;
    for (int st = 0; st < (int)kD12Stages; ++st) {
        bool listRan = (st <= RT_STAGE_SUN_APPLY) ? (s.lists & 1) : (st <= RT_STAGE_RR_GI) ? (s.lists & 2) : (s.lists & 4);
        uint64_t b = q[st * 2], e = q[st * 2 + 1];
        if (listRan) { if (!first || b < first) first = b; if (e > last) last = e; }
        bool real = listRan && (s.ranStages & (1u << st)) && e >= b && freq > 0.0;
        const float ms = real ? (float)((double)(e - b) * 1000.0 / freq) : -1.0f;
        PushStage(st, ms);
        if (st == RT_STAGE_RR_SUN) rrSunMs = ms;
        if (st == RT_STAGE_RR_GI)  rrGiMs = ms;
    }
    {   // RT_STAGE_SCENE_UPDATE (list A, query pair 7)
        const int st = RT_STAGE_SCENE_UPDATE;
        const bool listRan = (s.lists & 1) != 0;
        uint64_t b = q[QPair(st) * 2], e = q[QPair(st) * 2 + 1];
        if (listRan) { if (!first || b < first) first = b; if (e > last) last = e; }
        bool real = listRan && (s.ranStages & (1u << st)) && e >= b && freq > 0.0;
        PushStage(st, real ? (float)((double)(e - b) * 1000.0 / freq) : -1.0f);
    }
    for (int st = RT_STAGE_TRACE_REFL; st <= RT_STAGE_RR_REFL; ++st) {   // reflections: list B, query pairs 8 / 9
        const bool listRan = (s.lists & 2) != 0;
        uint64_t b = q[QPair(st) * 2], e = q[QPair(st) * 2 + 1];
        bool real = listRan && (s.ranStages & (1u << st)) && e >= b && freq > 0.0;
        if (real) { if (!first || b < first) first = b; if (e > last) last = e; }   // never-written pairs (refl off) stay out of the total
        PushStage(st, real ? (float)((double)(e - b) * 1000.0 / freq) : -1.0f);
    }
    {   // light shadows: list B, query pair 10
        const int st = RT_STAGE_DIRECT;
        const bool listRan = (s.lists & 2) != 0;
        uint64_t b = q[QPair(st) * 2], e = q[QPair(st) * 2 + 1];
        bool real = listRan && (s.ranStages & (1u << st)) && e >= b && freq > 0.0;
        if (real) { if (!first || b < first) first = b; if (e > last) last = e; }
        float ms = real ? (float)((double)(e - b) * 1000.0 / freq) : -1.0f;
        // list D (the area-shadow apply at RT_EVENT_AREA_APPLY) is counted inside this stage (no stage of its own)
        if (main && real && g_area.applied[slot] && g_area.readbackPtr) {
            const uint64_t db = g_area.readbackPtr[slot * 2], de = g_area.readbackPtr[slot * 2 + 1];
            if (de >= db && db) {
                const double dms = (double)(de - db) * 1000.0 / freq;
                ms += (float)dms; g_area.winApplyGpuMs += dms; ++g_area.winApplyGpuN;   // not in the D3D12 total's span:
                                                                                          // list D runs after the game's own work
            }
        }
        if (main) g_area.applied[slot] = false;
        PushStage(st, ms);
    }
    {   // light shafts: list B, query pair 11 (lamps + sun); the sun's sub-times in pairs 12 / 13 (log line only)
        const int st = RT_STAGE_TRACE_SHAFTS;
        const bool listRan = (s.lists & 2) != 0;
        uint64_t b = q[QPair(st) * 2], e = q[QPair(st) * 2 + 1];
        bool real = listRan && (s.ranStages & (1u << st)) && e >= b && freq > 0.0;
        if (real) { if (!first || b < first) first = b; if (e > last) last = e; }
        PushStage(st, real ? (float)((double)(e - b) * 1000.0 / freq) : -1.0f);
        const uint64_t mb = q[kQPairSunMap * 2], me = q[kQPairSunMap * 2 + 1], cb = q[kQPairSunMarch * 2], ce = q[kQPairSunMarch * 2 + 1];
        if (real && (s.ranStages & kRanSunShafts) && me >= mb && ce >= cb) {
            const double map = (double)(me - mb) * 1000.0 / freq, march = (double)(ce - cb) * 1000.0 / freq;
            g_sun.winMapMs += map; g_sun.winMarchMs += march; ++g_sun.winTimed;
            if (map > g_sun.winMapMax) g_sun.winMapMax = map;
        }
    }
    PushStage(RT_STAGE_D3D12_TOTAL, (first && last >= first && freq > 0.0) ? (float)((double)(last - first) * 1000.0 / freq) : -1.0f);
    PushStage(RT_STAGE_D3D11_COPY_IN,  d11CopyIn);
    PushStage(RT_STAGE_D3D11_WAIT_SUN, d11WaitSun);
    PushStage(RT_STAGE_D3D11_WAIT_END, d11WaitEnd);
}

// ---- kernels --------------------------------------------------------------------------------------------------
bool EndsWith(const char* s, const char* suffix)
{
    size_t a = strlen(s), b = strlen(suffix);
    return a > b && s[a - b - 1] == '_' && strcmp(s + a - b, suffix) == 0;
}
int FindKernel(int k)
{
    for (int i = 0; i < (int)TRT_SHADER_COUNT; ++i)
        if (strcmp(g_trt_shaders[i].name, kKernels[k].exact) == 0) return i;
    // Not the expected file name (e.g. a stub build): accept any "<file>_<entry>" kernel, and log it so it is never hidden.
    for (int i = 0; i < (int)TRT_SHADER_COUNT; ++i)
        if (EndsWith(g_trt_shaders[i].name, kKernels[k].entry)) {
            Log("frame: kernel %s taken from %s (not the contract file name)", kKernels[k].exact, g_trt_shaders[i].name);
            return i;
        }
    return -1;
}

// ---- resources ------------------------------------------------------------------------------------------------
// Memory group of a view's textures ("frame" = the main view, reported by RtQueryStats).
const char* MemGroup(const View& v) { return v.id == RT_VIEW_MAIN ? "frame" : "scope"; }
void PublishShared()
{
    View& v = Cur();
    std::lock_guard<std::mutex> lk(g_sharedMu);
    for (int i = 0; i < RT_SHARED_COUNT; ++i) v.sharedPtr[i] = v.r.shared[i].t11.Get();
    if (v.id == RT_VIEW_MAIN) { g_shaftsPtr = g_sh.tex.t11.Get(); g_shaftsGamePtr = g_sh.game.t11.Get(); }   // light shafts (main view only)
}
// the shafts texture follows its shared set (current / retired).
void ShaftsReleaseTex(bool current)
{
    InteropTexture& t = current ? g_sh.tex : g_sh.retired;
    int64_t& b = current ? g_sh.texBytes : g_sh.retiredBytes;
    t = InteropTexture();
    if (b) TrackMemory("frame", -b);
    b = 0;
    InteropTexture& tg = current ? g_sh.game : g_sh.gameRetired;          // shafts-merge: the game buffer copy follows texture 8
    int64_t& bg = current ? g_sh.gameBytes : g_sh.gameRetiredBytes;
    tg = InteropTexture();
    if (bg) TrackMemory("frame", -bg);
    bg = 0;
    if (current) g_sh.dirty = false;
}
void ReleaseSet(InteropTexture* set, int64_t& bytes)
{
    for (int i = 0; i < RT_SHARED_COUNT; ++i) set[i] = InteropTexture();
    if (bytes) TrackMemory(MemGroup(Cur()), -bytes);
    bytes = 0;
}
void ReleasePrivate()
{
    Resources& r = Cur().r;
    for (int i = 0; i < P_COUNT; ++i) r.priv[i].Reset();
    if (r.privBytes) TrackMemory(MemGroup(Cur()), -r.privBytes);
    r.privBytes = 0;
}
// Retire the current shared set: C# may still hold externals wrapping it for a frame or two (it re-wraps when it
// sees the generation change), so the D3D11/D3D12 objects stay alive for kRetireFrames FRAME_BEGINs (of that view).
void RetireShared()
{
    View& v = Cur();
    const bool main = v.id == RT_VIEW_MAIN;
    if (v.retireCountdown) { ReleaseSet(v.retired, v.retiredBytes); if (main) ShaftsReleaseTex(false); }
    for (int i = 0; i < RT_SHARED_COUNT; ++i) { v.retired[i] = v.r.shared[i]; v.r.shared[i] = InteropTexture(); }
    v.retiredBytes = v.r.sharedBytes; v.r.sharedBytes = 0;
    if (main) { g_sh.retired = g_sh.tex; g_sh.retiredBytes = g_sh.texBytes; g_sh.tex = InteropTexture(); g_sh.texBytes = 0; g_sh.dirty = false;   // light shafts
                g_sh.gameRetired = g_sh.game; g_sh.gameRetiredBytes = g_sh.gameBytes; g_sh.game = InteropTexture(); g_sh.gameBytes = 0; }
    v.retireCountdown = kRetireFrames;
    { std::lock_guard<std::mutex> lk(g_sharedMu); for (auto& p : v.sharedPtr) p = nullptr; if (main) { g_shaftsPtr = nullptr; g_shaftsGamePtr = nullptr; } }
}
// A begin of this view: release its retired shared set after kRetireFrames (C# re-wrapped by then).
void RetireTick()
{
    View& v = Cur();
    if (v.retireCountdown && --v.retireCountdown == 0) { ReleaseSet(v.retired, v.retiredBytes); if (v.id == RT_VIEW_MAIN) ShaftsReleaseTex(false); }
    if (v.id == RT_VIEW_MAIN)                          // 1.4 optional shared textures: each retired one after its own countdown
        for (int i = 0; i < O_COUNT; ++i)
            if (g_opt.countdown[i] && --g_opt.countdown[i] == 0) {
                g_opt.retired[i] = InteropTexture();
                if (g_opt.retiredBytes[i]) TrackMemory("frame", -g_opt.retiredBytes[i]);
                g_opt.retiredBytes[i] = 0;
            }
}

// ---- 1.4 optional shared textures (render thread; descriptors written by the callers after a QuiesceGpu) ----
void OptPublish(int i)
{
    std::lock_guard<std::mutex> lk(g_sharedMu);
    g_opt.ptr[i] = g_opt.cur[i].t11.Get();
}
// Current -> retired (an older retired one is freed now); nothing current afterwards.
void OptRetire(int i)
{
    if (!g_opt.cur[i].r12) return;
    g_opt.retired[i] = InteropTexture();
    if (g_opt.retiredBytes[i]) TrackMemory("frame", -g_opt.retiredBytes[i]);
    g_opt.retired[i] = g_opt.cur[i]; g_opt.retiredBytes[i] = g_opt.curBytes[i];
    g_opt.cur[i] = InteropTexture(); g_opt.curBytes[i] = 0;
    g_opt.countdown[i] = kRetireFrames;
    OptPublish(i);
    if (i == O_SKINMOT && g_opt.skinMotionOn) { SkinMotionPrewarm(0u, 0u); g_opt.skinMotionOn = false; }
}
bool OptCreate(int i, uint32_t w, uint32_t h)
{
    const OptDesc& d = kOpt[i];
    if (!CreateInteropTexture(g_opt.cur[i], w, h, d.fmt, d.uav, d.name)) {
        g_opt.cur[i] = InteropTexture();
        Log("frame: %s %ux%u failed: its 1.4 feature stays off", d.name, w, h);
        return false;
    }
    g_opt.curBytes[i] = AllocBytes(g_opt.cur[i].r12.Get());
    TrackMemory("frame", g_opt.curBytes[i]);
    OptPublish(i);
    return true;
}
// Everything now (FrameRelease: GPU idle).
void OptReleaseAll(bool cloudToo)
{
    for (int i = 0; i < O_COUNT; ++i) {
        if (i == O_CLOUD && !cloudToo) continue;
        OptRetire(i);
        g_opt.retired[i] = InteropTexture();
        if (g_opt.retiredBytes[i]) TrackMemory("frame", -g_opt.retiredBytes[i]);
        g_opt.retiredBytes[i] = 0; g_opt.countdown[i] = 0;
    }
    if (cloudToo) g_opt.cloudSize = 0;
}
// The render-size textures 11 / 12 for w x h as the newest PREWARM wants them. force = the render size changed (re-create the
// ones that exist). Returns true when a texture changed (the caller rewrites the descriptors and bumps the generation).
bool OptRenderEnsure(uint32_t w, uint32_t h, bool force)
{
    bool changed = false;
    for (int i = O_SKINMOT; i <= O_SUNMASK; ++i) {   // up to O_SUNMASK
        const uint32_t bit = kOpt[i].ffBit;
        const bool want = (g_opt.want & bit) != 0u && !(g_opt.failed & bit);
        if (g_opt.cur[i].r12 && (!want || force)) { OptRetire(i); changed = true; }
        if (want && !g_opt.cur[i].r12) {
            if (!OptCreate(i, w, h)) { g_opt.failed |= bit; continue; }
            changed = true;
            if (i == O_SKINMOT) {                     // Skin.cpp decides whether the pass exists; no = the texture goes again
                g_opt.skinMotionOn = SkinMotionPrewarm(w, h);
                if (!g_opt.skinMotionOn) {
                    Log("frame: skin motion not available (SkinMotionPrewarm false): RT_SHARED_SKIN_MOTION not created");
                    OptRetire(i); g_opt.failed |= bit;
                }
            }
            if (g_opt.cur[i].r12) Log("frame: %s %ux%u created (1.4)", kOpt[i].name, w, h);
        }
    }
    return changed;
}
bool OptRenderNeedsChange()
{
    for (int i = O_SKINMOT; i <= O_SUNMASK; ++i) {   // up to O_SUNMASK
        const uint32_t bit = kOpt[i].ffBit;
        const bool want = (g_opt.want & bit) != 0u && !(g_opt.failed & bit);
        if (want != (g_opt.cur[i].r12 != nullptr)) return true;
    }
    return false;
}
// t25 in every table that has one (main + each further view's full and low-resolution tables). After a QuiesceGpu.
void CloudWriteSrvAll()
{
    ID3D12Resource* c = g_opt.cur[O_CLOUD].r12.Get();
    Srv(c, DXGI_FORMAT_R8_UNORM, Cpu(kHeapSrv + kSrvCloudCookie));
    for (int i = 1; i < RT_VIEW_COUNT; ++i) {
        const UINT hb = g_view[i].heapBase;
        if (!hb) continue;                             // view heap regions not assigned (no pipelines)
        Srv(c, DXGI_FORMAT_R8_UNORM, Cpu(hb + kHeapSrv + kSrvCloudCookie));
        Srv(c, DXGI_FORMAT_R8_UNORM, Cpu(hb + kViewLowSrv + kSrvCloudCookie));
    }
}

// t21: the area-light lookup tables as a Texture2DArray view (null array view before they exist).
void AreaLutSrv(D3D12_CPU_DESCRIPTOR_HANDLE h)
{
    D3D12_SHADER_RESOURCE_VIEW_DESC d = {};
    d.Format = DXGI_FORMAT_R16G16B16A16_FLOAT; d.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2DARRAY;
    d.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    d.Texture2DArray.MipLevels = 1; d.Texture2DArray.ArraySize = 3;
    G().d12->CreateShaderResourceView(g_area.lut.Get(), &d, h);
}
// t23: the default spot cookie as a Texture2D<uint> view (null view before it exists).
void ShaftCookieSrv(D3D12_CPU_DESCRIPTOR_HANDLE h)
{
    D3D12_SHADER_RESOURCE_VIEW_DESC d = {};
    d.Format = DXGI_FORMAT_R8_UINT; d.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
    d.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING; d.Texture2D.MipLevels = 1;
    G().d12->CreateShaderResourceView(g_cookie.tex.Get(), &d, h);
}

// u25 / u26 of the sun shafts: the map (typed) and the state (raw; a null raw view while it does not exist, so the view
// type always matches the shader's RWByteAddressBuffer).
void SunWriteUavs()
{
    Uav(g_sun.map.Get(), DXGI_FORMAT_R32_FLOAT, Cpu(kHeapUav + kUavSunMap)); Uav(g_sun.map.Get(), DXGI_FORMAT_R32_FLOAT, CpuOnly(kUavSunMap));
    D3D12_UNORDERED_ACCESS_VIEW_DESC d = {};
    d.Format = DXGI_FORMAT_R32_TYPELESS; d.ViewDimension = D3D12_UAV_DIMENSION_BUFFER;
    d.Buffer.FirstElement = 0; d.Buffer.NumElements = g_sun.state ? kSunStateBytes / 4 : 1u; d.Buffer.Flags = D3D12_BUFFER_UAV_FLAG_RAW;
    G().d12->CreateUnorderedAccessView(g_sun.state.Get(), nullptr, &d, Cpu(kHeapUav + kUavSunState));
    G().d12->CreateUnorderedAccessView(g_sun.state.Get(), nullptr, &d, CpuOnly(kUavSunState));
}

void WriteFrameDescriptors()
{
    g_capU11 = nullptr; g_capU11Gen = 0;              // + gen. u11 back to null below (callers are after a QuiesceGpu / before any list)
    for (UINT i = 0; i < kSrvCount; ++i) NullSrv(Cpu(kHeapSrv + i));
    for (UINT i = 0; i < kUavCount; ++i) { NullUav(Cpu(kHeapUav + i)); NullUav(CpuOnly(i)); }
    for (UINT i = 0; i < kExtraCount; ++i) { NullUav(Cpu(kHeapExtra + i)); NullUav(CpuOnly(kUavCount + i)); }
    StatsUav(Cpu(kHeapUav + kStatUav));               // u10: ray statistics (raw), written in every state of the heap
    LightsWriteSrv(Cpu(kHeapSrv + 16));               // t16: light rows; t17 = shared Indoor below (kShared)
    LightGridWriteUav(Cpu(kHeapUav + 13));            // u13: light grid (raw)
    ReflWriteCubeSrv(Cpu(kHeapSrv + 20));             // t20: the cube atlas (null view until the first copy)
    for (int i = 0; i < RT_SHARED_COUNT; ++i) {
        const SharedDesc& d = kShared[i];
        ID3D12Resource* r = S(i);
        if (!r) continue;
        if (d.srv >= 0) Srv(r, ViewFormat(g_r.shared[i].fmt, d.srgb), Cpu(kHeapSrv + (UINT)d.srv));
        if (d.uav >= 0) {
            DXGI_FORMAT f = ViewFormat(g_r.shared[i].fmt, false);
            Uav(r, f, Cpu(kHeapUav + (UINT)d.uav)); Uav(r, f, CpuOnly((UINT)d.uav));
        }
    }
    for (int i = 0; i < D_COUNT; ++i)                  // u14..u18: light shadows (null until created)
        if (g_dir.t[i]) { Uav(g_dir.t[i].Get(), kDir[i].fmt, Cpu(kHeapUav + kDir[i].uav)); Uav(g_dir.t[i].Get(), kDir[i].fmt, CpuOnly(kDir[i].uav)); }
    for (int i = 0; i < AR_COUNT; ++i)                 // u19..u22 (null until created)
        if (g_area.t[i]) { Uav(g_area.t[i].Get(), kArea[i].fmt, Cpu(kHeapUav + kArea[i].uav)); Uav(g_area.t[i].Get(), kArea[i].fmt, CpuOnly(kArea[i].uav)); }
    AreaLutSrv(Cpu(kHeapSrv + kAreaLutSrv));          // t21 (a null array view until the tables exist)
    SceneEmissionWriteSrv(Cpu(kHeapSrv + kSrvMaterialEmission));   // t22 (a null view without an emission table; main view only)
    ShaftCookieSrv(Cpu(kHeapSrv + kSrvShaftCookie));  // t23 (a null view until the cookie exists; main view only)
    // 1.4: t24 the material spec table (a null structured view without one), t25 / t26 Frame.cpp's (null until created), t27 / u30 Skin.cpp's
    // (null views until its pass exists); u29 stays the null view of the loop above.
    SceneSpecWriteSrv(Cpu(kHeapSrv + kSrvMaterialSpec));
    Srv(g_opt.cur[O_CLOUD].r12.Get(), DXGI_FORMAT_R8_UNORM, Cpu(kHeapSrv + kSrvCloudCookie));
    Srv(g_opt.cur[O_STENCIL].r12.Get(), DXGI_FORMAT_R8_UNORM, Cpu(kHeapSrv + kSrvStencilMask));
    Srv(g_opt.cur[O_SUNMASK].r12.Get(), DXGI_FORMAT_R8_UNORM, Cpu(kHeapSrv + kSrvSunMask));   // t28 (null until created)
    NullUavFmt(Cpu(kHeapUav + kUavSkinMotion), DXGI_FORMAT_R16G16_FLOAT); NullUavFmt(CpuOnly(kUavSkinMotion), DXGI_FORMAT_R16G16_FLOAT);
    SkinMotionWriteViews(Cpu(kHeapSrv + kSrvSkinPrevPos), Cpu(kHeapUav + kUavSkinMotion));
    if (g_sh.tex.r12) { Uav(g_sh.tex.r12.Get(), kShaftTexFmt, Cpu(kHeapUav + kShaftTexUav)); Uav(g_sh.tex.r12.Get(), kShaftTexFmt, CpuOnly(kShaftTexUav)); }   // u23
    if (g_sh.game.r12) { Uav(g_sh.game.r12.Get(), kShaftTexFmt, Cpu(kHeapUav + kUavShaftsGame)); Uav(g_sh.game.r12.Get(), kShaftTexFmt, CpuOnly(kUavShaftsGame)); }   // u28
    if (g_sh.maps) { Uav(g_sh.maps.Get(), kShaftMapFmt, Cpu(kHeapUav + kShaftMapUav)); Uav(g_sh.maps.Get(), kShaftMapFmt, CpuOnly(kShaftMapUav)); }         // u24
    SunWriteUavs();                                   // u25 / u26 (u26 is a raw view, also when null)
    for (int i = 0; i < P_COUNT; ++i) {
        const PrivDesc& d = kPriv[i];
        ID3D12Resource* r = P(i);
        Srv(r, d.fmt, Cpu(kHeapSrv + (UINT)d.srv));
        if (d.uav >= 0)   { Uav(r, d.fmt, Cpu(kHeapUav + (UINT)d.uav));     Uav(r, d.fmt, CpuOnly((UINT)d.uav)); }
        if (d.extra >= 0) { Uav(r, d.fmt, Cpu(kHeapExtra + (UINT)d.extra)); Uav(r, d.fmt, CpuOnly(kUavCount + (UINT)d.extra)); }
    }
}

// Light-shadow textures: released with the frame resources (re-created lazily at the new size).
void DirectRelease()
{
    for (auto& t : g_dir.t) t.Reset();
    if (g_dir.bytes) TrackMemory("frame", -g_dir.bytes);
    g_dir.bytes = 0; g_dir.failed = false; g_dir.histFresh = true;
}
// The textures this frame's light-shadow pass needs (deficit; with stochastic rows also the rest). Created after a QuiesceGpu
// (their descriptors live in the shared heap), once; false = the pass cannot run (logged once).
bool DirectEnsure(bool many, bool emit)
{
    if (g_dir.failed || !g_dir.formatsOk || !g_r.ok) return false;
    const bool needD = !g_dir.t[D_DEFICIT], needM = many && !g_dir.t[D_SUMB], needE = emit && !g_dir.t[D_EMIT];
    if (!needD && !needM && !needE) return true;
    if (!QuiesceGpu()) return false;
    g_d11Waited = g_lastD12;                          // CPU-idle: everything signalled so far is complete
    int64_t added = 0;
    for (int i = 0; i < D_COUNT; ++i) {
        if (!(i == D_DEFICIT ? needD : i == D_EMIT ? needE : needM)) continue;
        const uint32_t h = kDir[i].doubleH ? 2u * g_r.h : g_r.h;
        g_dir.t[i] = CreateTex(g_r.w, h, kDir[i].fmt, true, kUAV, kDir[i].name);
        if (!g_dir.t[i]) {
            Log("frame: light-shadow texture %s %ux%u failed: ray-traced light shadows off until the frame resources are re-created", kDir[i].name, g_r.w, h);
            DirectRelease(); g_dir.failed = true;
            for (int k = 0; k < D_COUNT; ++k) { NullUav(Cpu(kHeapUav + kDir[k].uav)); NullUav(CpuOnly(kDir[k].uav)); }
            return false;
        }
        const int64_t b = AllocBytes(g_dir.t[i].Get());
        g_dir.bytes += b; added += b; TrackMemory("frame", b);
        Uav(g_dir.t[i].Get(), kDir[i].fmt, Cpu(kHeapUav + kDir[i].uav)); Uav(g_dir.t[i].Get(), kDir[i].fmt, CpuOnly(kDir[i].uav));
    }
    if (needM) g_dir.histFresh = true;
    Log("frame: light-shadow textures created (%s%s, %.1f MB; total %.1f MB), t+%.1f s after INIT",
        needM ? (needD ? "exact + stochastic tier" : "stochastic tier") : needD ? "exact tier" : "", needE ? (needD || needM ? " + glow light" : "glow light") : "",
        MB(added), MB(g_dir.bytes), SinceInitS());
    return true;
}

// ---- area-light shadow resources -----------------------------------------------------------------------------------
void AreaRelease()
{
    for (auto& t : g_area.t) t.Reset();
    if (g_area.bytes) TrackMemory("frame", -g_area.bytes);
    g_area.bytes = 0; g_area.failed = false; g_area.histFresh = true;
}
// The game's lookup tables (RtSetAreaLut: half floats as the game's RGBAHalf textures) -> a 64x64x3 texture array,
// uploaded once per device with the one-shot list. Caller: after a QuiesceGpu.
bool AreaCreateLut()
{
    if (g_area.lut) return true;
    if (g_area.lutFailed || !g_areaLutSet.load(std::memory_order_acquire)) return false;
    D3D12_RESOURCE_DESC d = {};
    d.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D; d.Width = RT_AREA_LUT_SIZE; d.Height = RT_AREA_LUT_SIZE;
    d.DepthOrArraySize = 3; d.MipLevels = 1; d.Format = DXGI_FORMAT_R16G16B16A16_FLOAT; d.SampleDesc.Count = 1;
    D3D12_HEAP_PROPERTIES hp = {}; hp.Type = D3D12_HEAP_TYPE_DEFAULT;
    ComPtr<ID3D12Resource> lut;
    HRESULT hr = G().d12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &d, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&lut));
    constexpr UINT kRow = RT_AREA_LUT_SIZE * 8u;                    // 512 bytes: a multiple of D3D12_TEXTURE_DATA_PITCH_ALIGNMENT
    constexpr UINT kSlice = kRow * RT_AREA_LUT_SIZE;               // 32 KB: a multiple of the 512-byte placement alignment
    static_assert(RT_AREA_LUT_BYTES == 3u * kSlice && sizeof(g_areaLutData) == RT_AREA_LUT_BYTES, "area LUT layout");
    ComPtr<ID3D12Resource> up = SUCCEEDED(hr) ? CreateBuffer(3u * kSlice, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ,
                                                             D3D12_RESOURCE_FLAG_NONE, "area LUT upload") : nullptr;
    void* m = nullptr;
    if (FAILED(hr) || !up || FAILED(up->Map(0, nullptr, &m)) || !m) {
        Log("frame: area-light lookup tables could not be created (0x%08lx): area-light shadows off", (unsigned long)hr);
        g_area.lutFailed = true; return false;
    }
    { std::lock_guard<std::mutex> lk(g_areaLutMu); memcpy(m, g_areaLutData, RT_AREA_LUT_BYTES); }
    up->Unmap(0, nullptr);
    ID3D12GraphicsCommandList4* cl = OneShotBegin();
    if (!cl) { g_area.lutFailed = true; return false; }
    for (UINT sl = 0; sl < 3; ++sl) {
        D3D12_TEXTURE_COPY_LOCATION dst = {}, src = {};
        dst.pResource = lut.Get(); dst.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX; dst.SubresourceIndex = sl;
        src.pResource = up.Get(); src.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
        src.PlacedFootprint.Offset = (UINT64)sl * kSlice;
        src.PlacedFootprint.Footprint = { DXGI_FORMAT_R16G16B16A16_FLOAT, RT_AREA_LUT_SIZE, RT_AREA_LUT_SIZE, 1, kRow };
        cl->CopyTextureRegion(&dst, 0, 0, 0, &src, nullptr);
    }
    D3D12_RESOURCE_BARRIER b = {};
    b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION; b.Transition.pResource = lut.Get();
    b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    b.Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_DEST; b.Transition.StateAfter = kNPSR;
    cl->ResourceBarrier(1, &b);
    if (!OneShotSubmitAndWait(10000)) { Log("frame: area-light lookup table upload failed: area-light shadows off"); g_area.lutFailed = true; return false; }
    g_area.lut = lut;
    AreaLutSrv(Cpu(kHeapSrv + kAreaLutSrv));
    Log("frame: area-light lookup tables uploaded (3 x 64x64 RGBA half, the game's tables from RtSetAreaLut)");
    return true;
}
// The textures of the area pass (first frame with records; again after a resource re-create). false = the pass cannot run.
bool AreaEnsure()
{
    if (g_area.failed || !g_area.formatsOk || g_area.lutFailed || !g_r.ok) return false;
    if (g_area.t[AR_SUMB] && g_area.lut) return true;
    if (!g_area.lut && !g_areaLutSet.load(std::memory_order_acquire)) {   // no tables from the host yet: no area pass, no wait
        if (!g_areaLutWaitLogged) {
            g_areaLutWaitLogged = true;
            Log("frame: area records but no area-light lookup tables yet (RtSetAreaLut): area-light shadows off until they arrive");
        }
        return false;
    }
    if (!QuiesceGpu()) return false;
    g_d11Waited = g_lastD12;                          // CPU-idle: everything signalled so far is complete
    if (!AreaCreateLut()) return false;
    int64_t added = 0;
    const bool needTex = !g_area.t[AR_SUMB];
    for (int i = 0; i < AR_COUNT && needTex; ++i) {
        const uint32_t h = kArea[i].doubleH ? 2u * g_r.h : g_r.h;
        g_area.t[i] = CreateTex(g_r.w, h, kArea[i].fmt, true, kUAV, kArea[i].name);
        if (!g_area.t[i]) {
            Log("frame: area-shadow texture %s %ux%u failed: area-light shadows off until the frame resources are re-created", kArea[i].name, g_r.w, h);
            AreaRelease(); g_area.failed = true;
            for (int k = 0; k < AR_COUNT; ++k) { NullUav(Cpu(kHeapUav + kArea[k].uav)); NullUav(CpuOnly(kArea[k].uav)); }
            return false;
        }
        const int64_t b = AllocBytes(g_area.t[i].Get());
        g_area.bytes += b; added += b; TrackMemory("frame", b);
        if (i == AR_COUNT - 1)
            for (int k = 0; k < AR_COUNT; ++k) { Uav(g_area.t[k].Get(), kArea[k].fmt, Cpu(kHeapUav + kArea[k].uav)); Uav(g_area.t[k].Get(), kArea[k].fmt, CpuOnly(kArea[k].uav)); }
    }
    if (needTex) g_area.histFresh = true;
    if (added) Log("frame: area-shadow textures created (%.1f MB), t+%.1f s after INIT", MB(added), SinceInitS());
    return true;
}
// the map atlas (u24), on the first frame with shaft rows (after a QuiesceGpu: its descriptor lives in the shared heap).
void ShaftsRelease()
{
    g_sh.maps.Reset();
    if (g_sh.mapBytes) TrackMemory("frame", -g_sh.mapBytes);
    g_sh.mapBytes = 0; g_sh.failed = false;
}
bool ShaftsEnsure()
{
    if (g_sh.failed || !g_sh.formatsOk || !g_r.ok || !g_sh.tex.r12) return false;
    if (g_sh.maps) return true;
    if (!QuiesceGpu()) return false;
    g_d11Waited = g_lastD12;                          // CPU-idle: everything signalled so far is complete
    g_sh.maps = CreateTex(kShaftAtlas, kShaftAtlas, kShaftMapFmt, true, kUAV, "ShaftMaps");
    if (!g_sh.maps) {
        Log("frame: light-shaft map atlas %ux%u failed: light shafts off until the frame resources are re-created", kShaftAtlas, kShaftAtlas);
        g_sh.failed = true;
        NullUav(Cpu(kHeapUav + kShaftMapUav)); NullUav(CpuOnly(kShaftMapUav));
        return false;
    }
    g_sh.mapBytes = AllocBytes(g_sh.maps.Get()); TrackMemory("frame", g_sh.mapBytes);
    Uav(g_sh.maps.Get(), kShaftMapFmt, Cpu(kHeapUav + kShaftMapUav)); Uav(g_sh.maps.Get(), kShaftMapFmt, CpuOnly(kShaftMapUav));
    Log("frame: light-shaft map atlas created (%ux%u, %.1f MB), t+%.1f s after INIT", kShaftAtlas, kShaftAtlas, MB(g_sh.mapBytes), SinceInitS());
    return true;
}
// The default spot cookie (t23), on the first frame with shaft rows after the host handed it over: R8_UINT texture, uploaded
// once per device with the one-shot list (after a QuiesceGpu: its descriptor lives in the shared heap). false = the lamp-shaft
// pass cannot run (no cookie yet, or the upload failed).
bool ShaftCookieEnsure()
{
    if (g_cookie.tex) return true;
    if (g_cookie.failed || !g_r.ok) return false;
    if (!g_cookieSet.load(std::memory_order_acquire)) {
        if (!g_cookie.waitLogged) {
            g_cookie.waitLogged = true;
            Log("frame: light-shaft rows but no spot cookie yet (RtSetShaftCookie): lamp shafts off until it arrives");
        }
        return false;
    }
    if (!QuiesceGpu()) return false;
    g_d11Waited = g_lastD12;                          // CPU-idle: everything signalled so far is complete
    uint32_t w, h;
    std::vector<uint8_t> data;
    { std::lock_guard<std::mutex> lk(g_cookieMu); w = g_cookieW; h = g_cookieH; data = g_cookieData; }
    const UINT row = (w + D3D12_TEXTURE_DATA_PITCH_ALIGNMENT - 1) & ~(D3D12_TEXTURE_DATA_PITCH_ALIGNMENT - 1);
    ComPtr<ID3D12Resource> tex = CreateTex(w, h, DXGI_FORMAT_R8_UINT, false, D3D12_RESOURCE_STATE_COPY_DEST, "ShaftCookie");
    ComPtr<ID3D12Resource> up = tex ? CreateBuffer((uint64_t)row * h, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ,
                                                   D3D12_RESOURCE_FLAG_NONE, "shaft cookie upload") : nullptr;
    void* m = nullptr;
    if (!tex || !up || FAILED(up->Map(0, nullptr, &m)) || !m) {
        Log("frame: spot cookie texture %ux%u could not be created: lamp shafts off", w, h);
        g_cookie.failed = true; return false;
    }
    for (uint32_t y = 0; y < h; ++y) memcpy(static_cast<uint8_t*>(m) + (size_t)y * row, data.data() + (size_t)y * w, w);
    up->Unmap(0, nullptr);
    ID3D12GraphicsCommandList4* cl = OneShotBegin();
    if (!cl) { g_cookie.failed = true; return false; }
    D3D12_TEXTURE_COPY_LOCATION dst = {}, src = {};
    dst.pResource = tex.Get(); dst.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX; dst.SubresourceIndex = 0;
    src.pResource = up.Get(); src.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
    src.PlacedFootprint.Offset = 0;
    src.PlacedFootprint.Footprint = { DXGI_FORMAT_R8_UINT, w, h, 1, row };
    cl->CopyTextureRegion(&dst, 0, 0, 0, &src, nullptr);
    D3D12_RESOURCE_BARRIER b = {};
    b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION; b.Transition.pResource = tex.Get();
    b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    b.Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_DEST; b.Transition.StateAfter = kNPSR;
    cl->ResourceBarrier(1, &b);
    if (!OneShotSubmitAndWait(10000)) { Log("frame: spot cookie upload failed: lamp shafts off"); g_cookie.failed = true; return false; }
    g_cookie.tex = tex;
    ShaftCookieSrv(Cpu(kHeapSrv + kSrvShaftCookie));
    Log("frame: spot cookie uploaded (%ux%u R8, the game's cookie from RtSetShaftCookie)", w, h);
    return true;
}
void SunRelease()
{
    g_sun.map.Reset(); g_sun.state.Reset();
    if (g_sun.bytes) TrackMemory("frame", -g_sun.bytes);
    g_sun.bytes = 0; g_sun.n = 0; g_sun.failed = false; g_sun.fresh = true; g_sun.ranPrev = false;
}
// The sun-shaft resources for map size n (first sun frame, or a new size: after a QuiesceGpu, the descriptors are shared).
bool SunEnsure(uint32_t n)
{
    if (g_sun.failed || !g_r.ok || !g_sh.tex.r12) return false;
    if (g_sun.map && g_sun.state && g_sun.n == n) return true;
    if (!QuiesceGpu()) return false;
    g_d11Waited = g_lastD12;                          // CPU-idle: everything signalled so far is complete
    const bool resize = g_sun.map != nullptr;
    SunRelease();
    g_sun.map = CreateTex(n, n, DXGI_FORMAT_R32_FLOAT, true, kUAV, "SunMap");
    g_sun.state = CreateBuffer(kSunStateBytes, D3D12_HEAP_TYPE_DEFAULT, kCOM, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, "SunState");
    if (!g_sun.map || !g_sun.state) {
        Log("frame: sun-shaft map %ux%u failed: sun shafts off until the frame resources are re-created", n, n);
        SunRelease(); g_sun.failed = true;
        SunWriteUavs();
        return false;
    }
    g_sun.n = n;
    g_sun.bytes = AllocBytes(g_sun.map.Get()) + AllocBytes(g_sun.state.Get()); TrackMemory("frame", g_sun.bytes);
    SunWriteUavs();
    Log("frame: sun-shaft map %s (%ux%u, %.1f MB), t+%.1f s after INIT", resize ? "re-created" : "created", n, n, MB(g_sun.bytes), SinceInitS());
    return true;
}

void LogVram(const char* when)
{
    double used = 0, budget = 0;
    bool ok = VramQuery(used, budget);
    Log("frame: VRAM %s: frame %.1f MB, scene %.1f MB, rr %.1f MB; DXGI used %.0f / budget %.0f MB%s", when,
        TrackedMB("frame"), TrackedMB("scene"), TrackedMB("rr"), ok ? used : -1.0, ok ? budget : -1.0,
        ok ? "" : " (query failed)");
}

// A further view failed (allocation, interop, denoiser context): that view is off until its next prewarm; the main view and
// RT keep running.
void ViewFail(View& v, int32_t status, const char* fmt, ...)
{
    char msg[384];
    va_list ap; va_start(ap, fmt); vsnprintf(msg, sizeof(msg), fmt, ap); va_end(ap);
    if (v.status < RT_STATUS_FATAL_FIRST) Log("scope: view %d: %s: the scope view is off (status %d); the main view is unaffected", v.id, msg, (int)status);
    v.status = status;
}

// Descriptors of a further view: its full tables (as the main view's, without any main-only resource: no reflections, light
// shadows, area shadows, shafts, light grid, ray statistics or capture) and its low-resolution GI tables (the raw inputs of
// the GI trace at the GI size, the GI / AO outputs). Every slot this function does not set is a null view.
void WriteViewDescriptors(View& v)
{
    const UINT hb = v.heapBase, cb = v.cpuBase;
    const Resources& r = v.r;
    for (UINT i = 0; i < kSrvCount; ++i) { NullSrv(Cpu(hb + kHeapSrv + i)); NullSrv(Cpu(hb + kViewLowSrv + i)); }
    for (UINT i = 0; i < kUavCount; ++i) { NullUav(Cpu(hb + kHeapUav + i)); NullUav(Cpu(hb + kViewLowUav + i)); NullUav(CpuOnly(cb + i)); }
    for (UINT i = 0; i < kExtraCount; ++i) { NullUav(Cpu(hb + kHeapExtra + i)); NullUav(CpuOnly(cb + kUavCount + i)); }
    for (int s = 0; s < RT_RING; ++s) SceneWriteDescriptors(Cpu(hb + kHeapScene + kSceneSrvCount * (UINT)s), g_p.inc);
    LightsWriteSrv(Cpu(hb + kHeapSrv + 16));          // t16: the main view's light rows (read only)
    LightsWriteSrv(Cpu(hb + kViewLowSrv + 16));
    for (const UINT t : { hb + kHeapSrv, hb + kViewLowSrv }) {   // 1.4: typed null views; t25 = the (global) cloud cookie
        NullBufSrv(Cpu(t + kSrvMaterialSpec), false);
        NullBufSrv(Cpu(t + kSrvSkinPrevPos), true);
        Srv(g_opt.cur[O_CLOUD].r12.Get(), DXGI_FORMAT_R8_UNORM, Cpu(t + kSrvCloudCookie));
    }
    for (const UINT u : { hb + kHeapUav, hb + kViewLowUav }) NullUavFmt(Cpu(u + kUavSkinMotion), DXGI_FORMAT_R16G16_FLOAT);
    NullUavFmt(CpuOnly(cb + kUavSkinMotion), DXGI_FORMAT_R16G16_FLOAT);
    for (int i = 0; i < RT_SHARED_COUNT; ++i) {
        const SharedDesc& d = kShared[i];
        ID3D12Resource* t = r.shared[i].r12.Get();
        if (!t) continue;
        if (d.srv >= 0) Srv(t, ViewFormat(r.shared[i].fmt, d.srgb), Cpu(hb + kHeapSrv + (UINT)d.srv));
        if (d.uav >= 0) { DXGI_FORMAT f = ViewFormat(r.shared[i].fmt, false); Uav(t, f, Cpu(hb + kHeapUav + (UINT)d.uav)); Uav(t, f, CpuOnly(cb + (UINT)d.uav)); }
    }
    for (int i = 0; i < P_COUNT; ++i) {
        const PrivDesc& d = kPriv[i];
        ID3D12Resource* t = r.priv[i].Get();
        if (!t) continue;
        Srv(t, d.fmt, Cpu(hb + kHeapSrv + (UINT)d.srv));
        if (d.uav >= 0)   { Uav(t, d.fmt, Cpu(hb + kHeapUav + (UINT)d.uav));     Uav(t, d.fmt, CpuOnly(cb + (UINT)d.uav)); }
        if (d.extra >= 0) { Uav(t, d.fmt, Cpu(hb + kHeapExtra + (UINT)d.extra)); Uav(t, d.fmt, CpuOnly(cb + kUavCount + (UINT)d.extra)); }
    }
    if (DnScaleRawReady(v.id)) {                       // the GI trace at the GI size reads these as InDepth / InGBuffer2 / InIndoor
        ID3D12Resource *rd = nullptr, *rg = nullptr, *ri = nullptr;
        DnScaleRawTex(v.id, rd, rg, ri);
        Srv(rd, DXGI_FORMAT_R32_FLOAT, Cpu(hb + kViewLowSrv + 0));
        Srv(rg, DXGI_FORMAT_R10G10B10A2_UNORM, Cpu(hb + kViewLowSrv + 3));
        Srv(ri, DXGI_FORMAT_R16G16B16A16_FLOAT, Cpu(hb + kViewLowSrv + 17));
        Uav(r.priv[P_GI_NOISY].Get(), kPriv[P_GI_NOISY].fmt, Cpu(hb + kViewLowUav + (UINT)kPriv[P_GI_NOISY].uav));
        Uav(r.priv[P_AO_NOISY].Get(), kPriv[P_AO_NOISY].fmt, Cpu(hb + kViewLowUav + (UINT)kPriv[P_AO_NOISY].uav));
    }
}

// (Re)creates the size-dependent set. Shared textures only when the size changes (generation +1); private ones on a
// size, checkerboard or RR-debug change. Called after QuiesceGpu.
// 1.4: in four parts so that a staged size change (StageRun, main view) can spread the texture creation over
// several render events: CrBegin (plan, budget check, release of the old textures), CrShared / CrPrivate (create from an index
// on, until a deadline; deadline 0 = all) and CrFinish (sizes, descriptors, publish + generation +1, ok). CreateResources runs
// them back to back as before; the shared set is now published at the end (one render event either way).
struct CrPlan {
    uint32_t w = 0, h = 0, ctx = 0, traceW = 0, traceH = 0;
    bool rrDebug = false, refl = false, privChanged = false, sharedNew = false;
};
CrPlan CrPlanFor(uint32_t w, uint32_t h, uint32_t ctx, bool sizeChanged)
{
    View& v = Cur();
    Resources& r = v.r;
    const bool main = v.id == RT_VIEW_MAIN;
    CrPlan c;
    c.w = w; c.h = h; c.ctx = ctx;
    // GI trace size: main = W (or the checkerboard half) x H; a further view = its GI size, which also holds its denoised GI / AO
    // (RR writes Wl x Hl, the composite upsamples)
    c.traceW = main ? ((ctx & RT_FF_CHECKERBOARD) ? (w + 1) / 2 : w) : v.giW;
    c.traceH = main ? h : v.giH;
    c.rrDebug = (ctx & RT_FF_RR_DEBUG) != 0;
    c.refl = (ctx & RT_FF_REFL) != 0;
    c.privChanged = sizeChanged || !r.ok || c.traceW != r.traceW || c.traceH != r.traceH || c.rrDebug != ((r.ctx & RT_FF_RR_DEBUG) != 0) ||
                    c.refl != ((r.ctx & RT_FF_REFL) != 0);
    c.sharedNew = sizeChanged || !r.shared[0].r12;
    return c;
}
bool CrSkip(const CrPlan& c, int i) { return (i == P_RR_DEBUG && !c.rrDebug) || ((i == P_REFL_NOISY || i == P_REFL_DEN) && !c.refl); }   // optional textures
bool CrGiSized(int i) { return kPriv[i].traceWidth || (Cur().id != RT_VIEW_MAIN && (i == P_GI_DEN || i == P_AO_DEN)); }
void CrBegin(const CrPlan& c)
{
    View& v = Cur();
    Resources& r = v.r;
    const bool main = v.id == RT_VIEW_MAIN;            // light shadows, area shadows and light shafts: main view only
    // Budget check before allocating (warning only: the VRAM guard policy for the raid lives in the C# plugin).
    int64_t estimate = 0;
    if (c.sharedNew)
        for (int i = 0; i < RT_SHARED_COUNT; ++i) estimate += EstimateTex(c.w, c.h, kShared[i].fmt, kShared[i].uav >= 0);
    if (c.privChanged)
        for (int i = 0; i < P_COUNT; ++i)
            if (!CrSkip(c, i)) estimate += EstimateTex(CrGiSized(i) ? c.traceW : c.w, CrGiSized(i) ? c.traceH : c.h, kPriv[i].fmt, true);
    double used = 0, budget = 0;
    if (VramQuery(used, budget) && budget > 0 && used + MB(estimate) > budget)
        Log("frame: WARNING VRAM over budget: used %.0f + frame %.1f MB > budget %.0f MB", used, MB(estimate), budget);

    r.ok = false;
    if (main && (c.sharedNew || c.privChanged)) { DirectRelease(); AreaRelease(); }   // re-created at the new size on the next frame that needs them
    if (c.sharedNew && r.shared[0].r12) RetireShared();
    if (c.privChanged) ReleasePrivate();
}
// Shared textures from index i on (then, main view: the shafts textures and the 1.4 optional ones as index RT_SHARED_COUNT).
// Stops after the texture that passes the deadline (QPC; 0 = none). i = RT_SHARED_COUNT + 1 when done. false = failed.
bool CrShared(const CrPlan& c, int& i, LONGLONG deadline)
{
    View& v = Cur();
    Resources& r = v.r;
    const bool main = v.id == RT_VIEW_MAIN;
    const char* grp = MemGroup(v);
    if (!c.sharedNew) { i = RT_SHARED_COUNT + 1; return true; }
    for (; i < RT_SHARED_COUNT; ) {
        const bool uav = kShared[i].uav >= 0 || (!main && i == RT_SHARED_DEPTH);   // a further view masks its depth in place
        if (!CreateInteropTexture(r.shared[i], c.w, c.h, kShared[i].fmt, uav, kShared[i].name)) {
            if (main) Fail(RT_STATUS_NO_INTEROP, "frame: shared texture %s %ux%u failed", kShared[i].name, c.w, c.h);
            else ViewFail(v, RT_STATUS_NO_INTEROP, "shared texture %s %ux%u failed", kShared[i].name, c.w, c.h);
            return false;
        }
        int64_t b = AllocBytes(S(i));
        r.sharedBytes += b; TrackMemory(grp, b);
        if ((i == RT_SHARED_GBUFFER0 || i == RT_SHARED_GBUFFER1) && r.shared[i].fmt == DXGI_FORMAT_R8G8B8A8_UNORM)
            Log("frame: WARNING %s is typed UNORM (no sRGB view possible): albedo/F0 read gamma-encoded", kShared[i].name);
        ++i;
        if (deadline && Qpc() >= deadline) return true;
    }
    if (i == RT_SHARED_COUNT) {
        if (main) {   // RT_SHARED_SHAFTS at the game's half-resolution volume size (not fatal: the feature stays off)
            if (!CreateInteropTexture(g_sh.tex, std::max(c.w / 2u, 1u), std::max(c.h / 2u, 1u), kShaftTexFmt, true, "shared Shafts"))
                Log("frame: shared texture shared Shafts %ux%u failed: light shafts off", c.w / 2u, c.h / 2u);
            else {
                g_sh.texBytes = AllocBytes(g_sh.tex.r12.Get()); TrackMemory("frame", g_sh.texBytes);
                // shafts-merge: the game's volume buffer as C# copies it in before FRAME_END (same size and format)
                if (!CreateInteropTexture(g_sh.game, std::max(c.w / 2u, 1u), std::max(c.h / 2u, 1u), kShaftTexFmt, true, "shared ShaftsGame"))
                    Log("frame: shared texture shared ShaftsGame %ux%u failed: shafts-merge off", c.w / 2u, c.h / 2u);
                else { g_sh.gameBytes = AllocBytes(g_sh.game.r12.Get()); TrackMemory("frame", g_sh.gameBytes); }
            }
            g_sh.dirty = false;
            OptRenderEnsure(c.w, c.h, true);          // 1.4: RT_SHARED_SKIN_MOTION / _STENCIL at the new size (if the PREWARM wanted them)
        }
        ++i;
    }
    return true;
}
// Private textures from index i on, as CrShared (i = P_COUNT when done).
bool CrPrivate(const CrPlan& c, int& i, LONGLONG deadline)
{
    View& v = Cur();
    Resources& r = v.r;
    const bool main = v.id == RT_VIEW_MAIN;
    const char* grp = MemGroup(v);
    if (!c.privChanged) { i = P_COUNT; return true; }
    for (; i < P_COUNT; ) {
        if (CrSkip(c, i)) { ++i; continue; }                         // optional texture not needed by this context
        const uint32_t tw = CrGiSized(i) ? c.traceW : c.w, th = CrGiSized(i) ? c.traceH : c.h;
        r.priv[i] = CreateTex(tw, th, kPriv[i].fmt, true, kNPSR, kPriv[i].name);
        if (!r.priv[i]) {
            if (main) Fail(RT_STATUS_OUT_OF_MEMORY, "frame: %s %ux%u failed", kPriv[i].name, tw, th);
            else ViewFail(v, RT_STATUS_OUT_OF_MEMORY, "%s %ux%u failed", kPriv[i].name, tw, th);
            return false;
        }
        int64_t b = AllocBytes(P(i));
        r.privBytes += b; TrackMemory(grp, b);
        ++i;
        if (deadline && Qpc() >= deadline) return true;
    }
    return true;
}
void CrFinish(const CrPlan& c)
{
    View& v = Cur();
    Resources& r = v.r;
    const bool main = v.id == RT_VIEW_MAIN;
    if (c.sharedNew) {
        PublishShared();
        v.generation.fetch_add(1);
    }
    r.w = c.w; r.h = c.h; r.traceW = c.traceW; r.traceH = c.traceH; r.ctx = c.ctx;
    if (main) WriteFrameDescriptors(); else WriteViewDescriptors(v);
    r.ok = true;
    if (main)
        Log("frame: resources %ux%u (GI trace width %u%s%s): shared %.1f MB, private %.1f MB, generation %d", c.w, c.h, c.traceW,
            c.rrDebug ? ", RR debug view" : "", c.refl ? ", reflections" : "", MB(r.sharedBytes), MB(r.privBytes), (int)v.generation.load());
    else
        Log("scope: view %d resources %ux%u, GI %ux%u: shared %.1f MB, private %.1f MB, generation %d", v.id, c.w, c.h, c.traceW, c.traceH,
            MB(r.sharedBytes), MB(r.privBytes), (int)v.generation.load());
}
bool CreateResources(uint32_t w, uint32_t h, uint32_t ctx, bool sizeChanged)
{
    const CrPlan c = CrPlanFor(w, h, ctx, sizeChanged);
    CrBegin(c);
    int i = 0, k = 0;
    if (!CrShared(c, i, 0) || !CrPrivate(c, k, 0)) return false;
    CrFinish(c);
    return true;
}

// ---- 1.4: a size change of the main view over several render events --------------------------------
// Measured on an RX 9070 XT (1.4, Customs, FSR Native AA -> Quality, 3423x1433 -> 2293x960): ONE PREWARM render event
// of 181 ms (GPU idle wait, ~45 textures, the reduced-resolution RR set, two RR contexts at ~25-32 ms each). With RtPrewarm bit 30
// the host pauses ray tracing (the game's lighting shows) and repeats PREWARM every frame; each event then does one part:
//   1 begin     : a fence after the old set's last use (no CPU wait); C# records nothing any more
//   2 release   : once the GPU passed that fence: old shared set retired (C# still holds it), old private set, reduced-resolution
//                 set and RR contexts released (no QuiesceGpu: the fence proves the GPU is done with them)
//   3 textures  : shared, then private textures, until kStageBudgetMs per event
//   4 low-res   : the reduced-resolution RR set (an event of its own)
//   5 contexts  : one RR context per event (DenoiserEnsureOne)
//   6 finish    : descriptors, publish + generation +1 (the host re-wraps and draws again), residency, reservation
// A FRAME_BEGIN or an unstaged PREWARM for the same target finishes the rest at once (as before); another target abandons the
// partial set (never used by the GPU) and starts over. Main view only.
enum StageStep { ST_IDLE = 0, ST_WAIT, ST_SHARED, ST_PRIVATE, ST_LOWRES, ST_CTX, ST_FINISH, ST_COUNT };
const char* const kStageName[ST_COUNT] = { "idle", "release", "shared", "private", "low-res", "RR contexts", "finish" };
struct Stage {
    StageStep step = ST_IDLE;
    uint32_t w = 0, h = 0, flags = 0;
    float    dnS = 1.0f;
    CrPlan   plan;
    uint64_t fence = 0, lastD12 = 0;
    int      cursor = 0, events = 0, waits = 0, ctxMade = 0, maxStep = 0;
    LONGLONG t0 = 0;
    double   ms[ST_COUNT] = {}, maxEvent = 0.0, work = 0.0;
};
Stage g_stg;
double SinceInitS();
constexpr double kStageBudgetMs = 4.0;   // texture creation per render event; the low-res set and each RR context get an event each
LONGLONG QpcTicks(double ms) { static LARGE_INTEGER f = {}; if (!f.QuadPart) QueryPerformanceFrequency(&f); return (LONGLONG)(ms * (double)f.QuadPart / 1000.0); }

void StageBegin(uint32_t w, uint32_t h, uint32_t flags, float dnS)
{
    View& v = Cur();
    Log("frame: (re)creating for %ux%u flags 0x%x from the PREWARM event, staged over several render events (ray tracing pauses "
        "for them, the game's lighting shows), t+%.1f s after INIT", w, h, flags, SinceInitS());
    if (CapHot()) CapAbort("frame resources re-created (size changed)", g_lastD12);
    for (auto& s : v.slot) { s.begun = false; s.readPending = false; s.statsCopied = 0; }
    for (bool& hl : g_rays.haveLast) hl = false;     // unread copies are dropped: take a new baseline
    g_stg = Stage();
    g_stg.plan = CrPlanFor(w, h, flags & kCtxFlags, true);
    g_stg.w = w; g_stg.h = h; g_stg.flags = flags; g_stg.dnS = dnS;
    g_stg.lastD12 = g_lastD12;
    g_stg.fence = Signal12();                         // after every list of the old set (and D3D11's newest signal); no CPU wait
    g_stg.t0 = Qpc();
    g_stg.step = ST_WAIT;
    v.r.ok = false;                                   // nothing records with the old set any more
}
// What the staged build made so far (never used by the GPU: not published, no frame recorded) goes; the next FrameEnsureSize
// starts over. Before the release step the old set is untouched and stays.
void StageAbandon(const char* why)
{
    View& v = Cur();
    Log("frame: staged rebuild for %ux%u abandoned at step '%s' after %d render events (%s)", g_stg.w, g_stg.h, kStageName[g_stg.step], g_stg.events, why);
    if (g_stg.step == ST_WAIT) v.r.ok = true;         // nothing released yet: the old set is complete
    else {
        if (v.r.shared[0].r12 || v.r.sharedBytes) ReleaseSet(v.r.shared, v.r.sharedBytes);
        ShaftsReleaseTex(true);
        ReleasePrivate();
        DnScaleRelease(RT_VIEW_MAIN);
        DenoiserDropView(RT_VIEW_MAIN);
        v.r.ok = false; v.r.w = v.r.h = 0;            // any next size is a size change (full re-creation)
    }
    g_stg = Stage();
}
// One render event's part of the staged build (all = finish now, CPU-waiting for the GPU if needed). false = failed (status set).
bool StageRun(bool all)
{
    View& v = Cur();
    Stage& g = g_stg;
    const LONGLONG start = Qpc();
    const LONGLONG deadline = all ? 0 : start + QpcTicks(kStageBudgetMs);
    ++g.events;
    bool ok = true;
    int last = g.step;
    while (g.step != ST_IDLE) {
        const LONGLONG s0 = Qpc();
        const StageStep st = g.step;
        bool heavy = false;
        if ((st == ST_LOWRES || st == ST_CTX || st == ST_FINISH) && !all && QpcMs(s0 - start) > 1.0) break;   // starts an event of its own
        last = st;
        if (st == ST_WAIT) {
            if (!FenceDone12(g.fence)) {
                if (!all) { ++g.waits; break; }
                if (!WaitCpu(g.fence, 5000)) { ok = false; break; }
            }
            g_d11Waited = std::max(g_d11Waited, g.lastD12);   // the GPU passed every list of the old set
            CrBegin(g.plan);                          // old shared set retired (C# holds it until it re-wraps), old private set released
            DnScaleRelease(RT_VIEW_MAIN);
            DenoiserDropView(RT_VIEW_MAIN);           // heaps back to the pool: the new contexts are placed in them
            g.cursor = 0; g.step = ST_SHARED;
        } else if (st == ST_SHARED) {
            if (!CrShared(g.plan, g.cursor, deadline)) { ok = false; break; }
            if (g.cursor > RT_SHARED_COUNT) { g.cursor = 0; g.step = ST_PRIVATE; }
        } else if (st == ST_PRIVATE) {
            if (!CrPrivate(g.plan, g.cursor, deadline)) { ok = false; break; }
            if (g.cursor >= P_COUNT) g.step = ST_LOWRES;
        } else if (st == ST_LOWRES) {
            const DnSources src = { P(P_LINDEPTH), P(P_MOTION), P(P_NORMALS), P(P_DIFFALB), P(P_SPECALB), P(P_GI_NOISY), P(P_AO_NOISY), P(P_REFL_NOISY) };
            DnScaleEnsure(g.w, g.h, g.plan.ctx, g.dnS, src);
            g.step = ST_CTX; heavy = true;
        } else if (st == ST_CTX) {
            const int r = DenoiserEnsureOne(g.w, g.h, g.flags, RT_VIEW_MAIN);
            if (r < 0) { ok = false; break; }
            if (r > 0) { ++g.ctxMade; heavy = true; } else g.step = ST_FINISH;
        } else {                                      // ST_FINISH
            CrFinish(g.plan);                         // publish + generation +1: the host re-wraps and draws from its next frame
            for (auto& c : v.in) c = InputCache();
            ApplyFrameResidency();
            UpdateReservation("frame resources");
            LogVram("after FrameEnsureSize");
            ApplyTestPressure();
            g.step = ST_IDLE;
        }
        g.ms[st] += QpcMs(Qpc() - s0);
        if (!all && (heavy || Qpc() >= deadline)) break;
    }
    const double ev = QpcMs(Qpc() - start);
    g.work += ev;
    if (ev > g.maxEvent) { g.maxEvent = ev; g.maxStep = last; }
    if (!ok) {
        Log("frame: staged rebuild for %ux%u failed at step '%s' (status %d)", g.w, g.h, kStageName[last], (int)Status());
        g = Stage();
        return false;
    }
    if (g.step == ST_IDLE) {
        Log("frame: staged rebuild %ux%u done: %d render events (%d waited for the GPU%s), largest %.1f ms (%s), work %.1f ms over %.0f ms; "
            "release %.1f, shared %.1f, private %.1f, low-res %.1f, RR contexts %.1f (%d), finish %.1f ms",
            g.w, g.h, g.events, g.waits, all ? "; finished at once by a FRAME_BEGIN / unstaged PREWARM" : "", g.maxEvent, kStageName[g.maxStep],
            g.work, QpcMs(Qpc() - g.t0), g.ms[ST_WAIT], g.ms[ST_SHARED], g.ms[ST_PRIVATE], g.ms[ST_LOWRES], g.ms[ST_CTX], g.ctxMade, g.ms[ST_FINISH]);
        g = Stage();
    }
    return true;
}

// Native copy of one optional input. Checks the size once per pointer (cached, per view) so a mismatched texture never
// reaches CopyResource. Returns false only when the pointer is set but unusable.
bool CheckInput(int which, void* p)
{
    View& v = Cur();
    InputCache& c = v.in[which];
    if (p == c.ptr) return c.ok;
    c.ptr = p; c.ok = false;
    ComPtr<ID3D11Texture2D> t;
    if (FAILED(((IUnknown*)p)->QueryInterface(IID_PPV_ARGS(&t)))) {
        Log("frame: input for %s is not an ID3D11Texture2D", kShared[which].name);
        return false;
    }
    D3D11_TEXTURE2D_DESC d; t->GetDesc(&d);
    c.ok = d.Width == v.r.w && d.Height == v.r.h && d.SampleDesc.Count == 1;
    Log("frame: input %s: %ux%u fmt %d samples %u -> %s", kShared[which].name, d.Width, d.Height, (int)d.Format,
        d.SampleDesc.Count, c.ok ? "ok" : "REJECTED (size/MSAA mismatch)");
    return c.ok;
}

// ---- E1 recording ---------------------------------------------------------------------------------------------
// List A of a view: (main view only: scene update), prepare, sun trace, RR sun, sun apply.
void RecordA(int slot, const RtFrameParams& p, bool scene)
{
    View& v = Cur();
    const bool main = v.id == RT_VIEW_MAIN;
    ID3D12GraphicsCommandList* cl = v.list[0].Get();
    Slot& s = v.slot[slot];
    const uint32_t W = v.r.w, H = v.r.h;
    const bool sun = (p.flags & RT_FF_SUN) != 0, noDen = (p.flags & RT_FF_NO_DENOISER) != 0;
    Barriers b;
    Bind(cl, slot);

    // SCENE_UPDATE: instance updates + TLAS update/rebuild, first thing in list A, inside its own stamps. Only the main view
    // updates the scene; other views trace the TLAS as the main view left it.
    Stamp(cl, slot, RT_STAGE_SCENE_UPDATE, false);
    if (main && scene && (p.flags & RT_FF_DYNAMIC)) {
        // skinned characters: skinning and slot BLAS work first, so the TLAS update below takes this frame's poses
        if (SkinRecord(cl, slot, p)) Bind(cl, slot);
        DynamicRecord(cl, slot, p);
        s.ranStages |= 1u << RT_STAGE_SCENE_UPDATE;
    }
    if (main && scene && SceneEmissionRecord(cl, slot)) s.ranStages |= 1u << RT_STAGE_SCENE_UPDATE;   // emissive surfaces: changed rows
    if (main && scene && SceneSpecRecord(cl, slot)) s.ranStages |= 1u << RT_STAGE_SCENE_UPDATE;       // 1.4: changed spec rows
    // 1.4: character motion (pass 12), after skinning and the TLAS update of this frame, only with both switches
    if (main && scene && (p.flags & RT_FF_SKIN_MOTION) && FrameExtBit(slot, RT_EXT_SKIN_MOTION) && g_opt.skinMotionOn) {
        b.T(S(RT_SHARED_DEPTH), kCOM, kNPSR); b.Flush(cl);   // the pass reads t0 (depth) before PREPARE's SharedInputs
        if (SkinMotionRecord(cl, slot, p)) Bind(cl, slot);
        b.T(S(RT_SHARED_DEPTH), kNPSR, kCOM); b.Flush(cl);   // back to COMMON for SharedInputs
        s.ranStages |= 1u << RT_STAGE_SCENE_UPDATE;
    }
    Stamp(cl, slot, RT_STAGE_SCENE_UPDATE, true);
    Resolve(cl, slot, RT_STAGE_SCENE_UPDATE, RT_STAGE_SCENE_UPDATE);

    // PREPARE: shared inputs -> guides (a further view first masks the near plane outside its lens to sky, in its depth copy)
    Stamp(cl, slot, RT_STAGE_PREPARE, false);
    if (!main) { DnScaleDepthMaskRecord(cl, v.id); Bind(cl, slot); }
    SharedInputs(b, true);
    for (int i = P_LINDEPTH; i <= P_SPECALB; ++i) b.T(P(i), kNPSR, kUAV);
    b.Flush(cl);
    Run(cl, p.gpu.reserved0.y != 0u ? K_PREPARE_DYN : K_PREPARE, W, H);   // hint kernel only on frames with hint rows
    for (int i = P_LINDEPTH; i <= P_SPECALB; ++i) b.T(P(i), kUAV, kNPSR);
    b.T(P(P_SUN_NOISY), kNPSR, kUAV);
    b.Flush(cl);
    Stamp(cl, slot, RT_STAGE_PREPARE, true);
    s.ranStages |= 1u << RT_STAGE_PREPARE;

    // TRACE_SUN (raw InDepth/InGBuffer2 + TLAS; independent of PREPARE)
    // At "Sun shadow strength" 0 nothing reads the traced sun visibility (CSSunApply / CSSunApplySelect blend it
    // with lerp(1, v, strength) = neutral), so CSTraceSun and RR_SUN are skipped. CSSunFoliage (leaf glow) traces its own rays
    // and still runs. A view that skipped resets its sun denoiser history when the strength comes back.
    static bool s_sunSkipped[2] = {false, false};
    const bool sunUsed = p.gpu.sun.y > 0.0f;
    const bool sunTrace = sun && scene && sunUsed;
    const bool sunResume = sunTrace && s_sunSkipped[main ? 0 : 1];
    s_sunSkipped[main ? 0 : 1] = sun && scene && !sunUsed;
    if (sunTrace) { StatsToUav(b); b.Flush(cl); }
    Stamp(cl, slot, RT_STAGE_TRACE_SUN, false);
    // a further view with the checkerboard sun traces half the pixels (packed, (W + 1) / 2 x H)
    const uint32_t sunW = (!main && (p.gpu.mode.x & RT_CF_CHECKERBOARD)) ? (W + 1u) / 2u : W;
    if (sunTrace) { Run(cl, K_TRACE_SUN, sunW, H); s.ranStages |= 1u << RT_STAGE_TRACE_SUN; }
    else Clear(cl, P_SUN_NOISY);
    b.T(P(P_SUN_NOISY), kUAV, kNPSR);
    b.T(P(P_SUN_DEN), kNPSR, kUAV);
    b.Flush(cl);
    Stamp(cl, slot, RT_STAGE_TRACE_SUN, true);
    if (sunTrace) StatsCopy(cl, b, slot, SR_SUN);

    // RR_SUN (context B)
    Stamp(cl, slot, RT_STAGE_RR_SUN, false);
    bool didSun = false;
    if (sunTrace && !noDen) {   // was sun && scene
        if (main && CapHot()) g_capRr[1] = CapRrRecord(slot, 1);    // capture: Denoiser fills the dispatch record (null = off)
        if ((sunResume || (main && FrameExtBit(slot, RT_EXT_SUN_HISTORY_RESET))) && !(p.flags & RT_FF_RESET)) {   // 1.4 sun-history-reset: reset context B only (also on resume)
            static RtFrameParams s_sunReset;
            s_sunReset = p; s_sunReset.flags |= RT_FF_RESET;
            DenoiserDispatchSun(cl, Io(), s_sunReset, &didSun, v.id);
        } else
        DenoiserDispatchSun(cl, Io(), p, &didSun, v.id);
        g_capRr[1] = nullptr;
        Bind(cl, slot);                                  // ffx set its own heaps / root signature
    }
    if (didSun) s.ranStages |= 1u << RT_STAGE_RR_SUN;
    else Clear(cl, P_SUN_DEN);                           // a skipped denoise never leaves stale output
    b.T(P(P_SUN_DEN), kUAV, kNPSR);
    b.Flush(cl);
    Stamp(cl, slot, RT_STAGE_RR_SUN, true);

    // SUN_APPLY (only when the sun's mask events are attached this frame)
    Stamp(cl, slot, RT_STAGE_SUN_APPLY, false);
    if (p.flags & RT_FF_SUN_ACTIVE) {
        b.T(S(RT_SHARED_SUN_APPLY), kCOM, kUAV);
        b.Flush(cl);
        if ((p.gpu.knobs.z & RT_SUNAPPLY_MODE_MASK) == RT_SUNAPPLY_SELECT && g_p.pso[K_SUN_APPLY_SEL]) Run(cl, K_SUN_APPLY_SEL, (W + 1) / 2, (H + 1) / 2);   // 2 x 2 px per thread
        else Run(cl, K_SUN_APPLY, W, H);
        if (main && sun && scene && (g_extTailSnap[slot].x & 0x00FF0000u) && g_p.pso[K_SUN_FOLIAGE]) {   // back-facing foliage; not tied to sunTrace
            b.U(S(RT_SHARED_SUN_APPLY));                                                              //   rays + the game's mask kept there
            b.T(P(P_SUN_NOISY), kNPSR, kUAV);
            b.Flush(cl);
            Run(cl, K_SUN_FOLIAGE, W, H);
            b.T(P(P_SUN_NOISY), kUAV, kNPSR);
        }
        b.T(S(RT_SHARED_SUN_APPLY), kUAV, kCOM);
        s.ranStages |= 1u << RT_STAGE_SUN_APPLY;
    }
    SharedInputs(b, false);
    b.Flush(cl);
    Stamp(cl, slot, RT_STAGE_SUN_APPLY, true);
    Resolve(cl, slot, RT_STAGE_PREPARE, RT_STAGE_SUN_APPLY);
    if (main && CapHot() && CapSlot(slot) >= 0) { CapTimer ct(slot); CapRecordA(cl, slot, Live()); }   // capture: copies, after the stamps
}

float    g_dnReq = -1.0f;          // RR resolution scale of the newest FRAME_BEGIN (-1: none yet, use the config file)

void RecordB(int slot, const RtFrameParams& p, bool scene)
{
    ID3D12GraphicsCommandList* cl = Cur().list[1].Get();   // the main view's list B (other views record their own)
    Slot& s = Cur().slot[slot];
    const bool gi = (p.flags & RT_FF_GI) != 0, noDen = (p.flags & RT_FF_NO_DENOISER) != 0;
    const bool rrView = (p.flags & RT_FF_RR_DEBUG) && p.gpu.mode.y == 11u /*RT_DEBUG_RR_VIEW*/ && P(P_RR_DEBUG) && !noDen;
    Barriers b;
    Bind(cl, slot);

    // TRACE_GI (+AO): raw InDepth/InGBuffer2 + scene; no dependency on PREPARE (list A ran first on the queue anyway)
    Stamp(cl, slot, RT_STAGE_TRACE_GI, false);
    SharedInputs(b, true);
    b.T(P(P_GI_NOISY), kNPSR, kUAV); b.T(P(P_AO_NOISY), kNPSR, kUAV);
    const bool giTrace = gi && scene;
    if (giTrace) StatsToUav(b);
    b.Flush(cl);
    // No lights -> the kernel without lamp code; 1..8 -> the exact-loop kernel; more -> the light grid + RIS
    const uint32_t nLights = (p.gpu.mode.x & RT_CF_LAMPS) != 0u ? p.gpu.lights.x : 0u;
    // The light grid first (inside the GI trace's stamps), for the GI and the reflection kernels of this frame
    if (nLights > 8u && LightGrid() && scene && (giTrace || ((g_r.ctx & RT_FF_REFL) != 0 && g_reflOn[slot]))) {
        Run(cl, K_LIGHT_GRID, LightGridCells() * 8u, 1u);
        b.U(LightGrid());
        b.Flush(cl);
    }
    const int giK1 = nLights == 0u ? K_TRACE_GI_NL : (nLights <= 8u ? K_TRACE_GI_FEW : K_TRACE_GI);
    // 2..4 bounces -> the multi-bounce kernel of the same lamp variant (1 bounce, or a caller that leaves the field 0,
    // uses the single-bounce kernels)
    const bool mb = RT_GI_BOUNCES(p.gpu.knobs.w) >= 2u;
    const int giK = GiOneRay(!mb ? giK1 : giK1 == K_TRACE_GI_NL ? K_TRACE_GI_NL_MB : giK1 == K_TRACE_GI_FEW ? K_TRACE_GI_FEW_MB : K_TRACE_GI_MB,
                             p.gpu.knobs.x);   // 1.4: one-GI-ray twin
    if (giTrace) { Run(cl, giK, g_r.traceW, g_r.h); s.ranStages |= 1u << RT_STAGE_TRACE_GI; }
    else { Clear(cl, P_GI_NOISY); Clear(cl, P_AO_NOISY); }
    b.T(P(P_GI_NOISY), kUAV, kNPSR); b.T(P(P_AO_NOISY), kUAV, kNPSR);
    b.T(P(P_GI_DEN), kNPSR, kUAV);   b.T(P(P_AO_DEN), kNPSR, kUAV);
    b.Flush(cl);
    Stamp(cl, slot, RT_STAGE_TRACE_GI, true);
    if (giTrace) StatsCopy(cl, b, slot, SR_GI);
    // Frame capture: the GI capture variant runs in addition, after the normal kernel (same inputs, seeds and constants);
    // it writes only u11 (unclamped parts), so the denoiser's inputs stay those of the normal kernel.
    if (giTrace && CapHot() && CapSlot(slot) >= 0 && CapWantGiParts() && CapGiParts() == g_capU11 && g_capU11) {
        const int capK = mb ? (giK1 == K_TRACE_GI_NL ? K_TRACE_GI_NL_MB_CAP : giK1 == K_TRACE_GI_FEW ? K_TRACE_GI_FEW_MB_CAP : K_TRACE_GI_MB_CAP)
                            : (giK1 == K_TRACE_GI_NL ? K_TRACE_GI_NL_CAP : giK1 == K_TRACE_GI_FEW ? K_TRACE_GI_FEW_CAP : K_TRACE_GI_CAP);
        if (g_p.pso[capK]) Run(cl, capK, g_r.traceW, g_r.h);
    }

    // Reflection rays (W x H), after the GI trace; output cleared when they do not run (the denoiser / composite read it)
    const bool reflCtx = (g_r.ctx & RT_FF_REFL) != 0 && P(P_REFL_NOISY) && P(P_REFL_DEN);
    const bool reflTrace = reflCtx && g_reflOn[slot] && scene;
    if (reflCtx) {
        b.T(P(P_REFL_NOISY), kNPSR, kUAV);
        b.Flush(cl);
        Stamp(cl, slot, RT_STAGE_TRACE_REFL, false);
        int rk = nLights == 0u ? K_TRACE_REFL_NL : (nLights <= 8u ? K_TRACE_REFL_FEW : K_TRACE_REFL);
        {   // 1.4: the *Spec variant only on main-view frames with RT_EXT_SPEC_TABLE and a strength above 0
            const RtFrameExt& ex = FrameExtOf(slot); float k; memcpy(&k, &ex.extFlags.y, 4);
            const int sk = rk == K_TRACE_REFL_NL ? K_TRACE_REFL_NL_SPEC : rk == K_TRACE_REFL_FEW ? K_TRACE_REFL_FEW_SPEC : K_TRACE_REFL_SPEC;
            if (Cur().id == RT_VIEW_MAIN && (ex.extFlags.x & RT_EXT_SPEC_TABLE) && k > 0.0f && g_p.pso[sk]) rk = sk;
        }
        if (reflTrace) { Run(cl, rk, g_r.w, g_r.h); s.ranStages |= 1u << RT_STAGE_TRACE_REFL; }
        else Clear(cl, P_REFL_NOISY);
        b.T(P(P_REFL_NOISY), kUAV, kNPSR);
        b.T(P(P_REFL_DEN), kNPSR, kUAV);
        b.Flush(cl);
        Stamp(cl, slot, RT_STAGE_TRACE_REFL, true);
    }
    const bool reflInA = reflCtx && DenoiserReflInA();

    // RR_GI (context A) + RR's own debug view. The debug view rides in context A's dispatch chain, so it is selected and
    // RrDebug moved to UAV before DenoiserDispatchGi (otherwise RR writes it in NPSR state, one frame late).
    Stamp(cl, slot, RT_STAGE_RR_GI, false);
    if (rrView) {
        // knobs.w bits 0..7: 0 = overview, n = fullscreen viewport n-1 (bits 8..11 are the GI bounces)
        uint32_t vp = p.gpu.knobs.w & RT_KNOBS_W_RRVIEW_MASK;
        DenoiserDispatchDebugView(cl, P(P_RR_DEBUG), vp ? 1u : 0u, vp ? vp - 1u : 0u);
        b.T(P(P_RR_DEBUG), kNPSR, kUAV);
        b.Flush(cl);
    } else {
        DenoiserDispatchDebugView(cl, nullptr, 0u, 0u);   // disarm
    }
    bool didGi = false;
    if ((gi || reflInA) && scene && !noDen) {                 // context A also runs for the reflections alone (GI off)
        if (CapHot()) g_capRr[0] = CapRrRecord(slot, 0);
        uint32_t dnW, dnH;
        if (DnScaleActive(dnW, dnH)) {   // guides + noisy inputs -> reduced resolution (inside RR_GI's stamps)
            // checkerboard GI -> packed inputs; the traced half is the trace's own gMode.z
            DnScaleRecord(cl, reflCtx, (g_r.ctx & RT_FF_CHECKERBOARD) ? (int)(p.gpu.mode.z & 1u) : -1);
            Bind(cl, slot);
        }
        DenoiserDispatchGi(cl, Io(), p, &didGi);
        g_capRr[0] = nullptr;
        Bind(cl, slot);
    }
    if (didGi) s.ranStages |= 1u << RT_STAGE_RR_GI;
    else { Clear(cl, P_GI_DEN); Clear(cl, P_AO_DEN); }   // no stale output
    b.T(P(P_GI_DEN), kUAV, kNPSR); b.T(P(P_AO_DEN), kUAV, kNPSR);
    if (reflCtx) {                                            // reflections: context C (mode C), or the output of A's chain
        bool didRefl = reflInA && didGi;
        b.Flush(cl);
        Stamp(cl, slot, RT_STAGE_RR_REFL, false);              // stamped in both modes (mode A: empty, never "real")
        if (!reflInA) {
            if (scene && !noDen) { DenoiserDispatchRefl(cl, Io(), p, &didRefl); Bind(cl, slot); }
            if (didRefl) s.ranStages |= 1u << RT_STAGE_RR_REFL;
        }
        Stamp(cl, slot, RT_STAGE_RR_REFL, true);
        if (!didRefl) Clear(cl, P_REFL_DEN);
        b.T(P(P_REFL_DEN), kUAV, kNPSR);
    }
    if (rrView) b.T(P(P_RR_DEBUG), kUAV, kNPSR);
    b.Flush(cl);
    // RR_GI ends here: light shadows, light shafts and the shared-input barriers below have
    // their own stages, so the overlay's "RR GI" is the denoiser (+ its DnScale downscale and, in mode C, RR_REFL) only.
    Stamp(cl, slot, RT_STAGE_RR_GI, true);

    // Ray-traced light shadows (stage DIRECT): the deficit the composite subtracts (exact rows), plus the stochastic tier's
    // trace + temporal accumulation and its two filter passes. Only on frames with rows: other frames pay nothing.
    g_directRan[slot] = false;
    g_area.ran[slot] = false;
    g_emitRan[slot] = false;
    const uint32_t nExact = DirectExactRows(p), nMany = DirectManyRows(p);
    const bool runMany = nMany != 0u && g_dir.t[D_SUMB] != nullptr;
    const bool emitView = EmitView(p);                // debug view 33: the primary surface's emission (no rows needed)
    const bool runEmit = (g_emitRows[slot] != 0u || emitView) && g_dir.t[D_EMIT] != nullptr;
    const bool runDirect = (nExact != 0u || runMany || runEmit) && g_dir.t[D_DEFICIT] != nullptr;
    const bool runArea = HasAreaRows(p) && g_area.t[AR_SUMB] != nullptr && g_area.lut != nullptr;   // area-light shadows
    if ((runDirect || runArea) && scene) {
        Bind(cl, slot);                                   // RR set its own heaps / root signature
        StatsToUav(b);
        b.Flush(cl);
        Stamp(cl, slot, RT_STAGE_DIRECT, false);
      if (runDirect) {
        uint32_t z = 0u;
        if (runMany) {
            const bool hist = !g_dir.histFresh && g_dir.lastManyBegin + 1u == g_begins && !(p.flags & RT_FF_RESET);
            g_dir.parity ^= 1u;
            z = g_dir.parity | (hist ? 2u /*RT_DPASS_HISTORY*/ : 0u);
        }
        if (runEmit) z |= 4u /*RT_DPASS_EMIT*/;
        Run(cl, runMany ? K_TRACE_DIRECT_MANY : K_TRACE_DIRECT, g_r.w, g_r.h, z);
        b.U(g_dir.t[D_DEFICIT].Get());
        if (runEmit) { b.U(g_dir.t[D_EMIT].Get()); g_emitRan[slot] = true; }
        if (runMany) {
            b.U(g_dir.t[D_SUMB].Get()); b.U(g_dir.t[D_HIST].Get()); b.U(g_dir.t[D_ID].Get());
            b.Flush(cl);
            Run(cl, K_DIRECT_FILTER_A, g_r.w, g_r.h, z);
            b.U(g_dir.t[D_FILT].Get());
            b.Flush(cl);
            Run(cl, K_DIRECT_FILTER_B, g_r.w, g_r.h, z);
            b.U(g_dir.t[D_FILT].Get()); b.U(g_dir.t[D_DEFICIT].Get());
            g_dir.lastManyBegin = g_begins; g_dir.histFresh = false;
        }
        g_directRan[slot] = true;
      }
        if (runArea) {   // trace -> temporal -> two a-trous passes; list D applies the result at RT_EVENT_AREA_APPLY
            const bool hist = !g_area.histFresh && g_area.lastBegin + 1u == g_begins && !(p.flags & RT_FF_RESET);
            g_area.parity ^= 1u;
            const uint32_t z = g_area.parity | (hist ? 2u /*RT_DPASS_HISTORY*/ : 0u);
            b.Flush(cl);
            Run(cl, K_TRACE_AREA, g_r.w, g_r.h, z);
            for (auto& t : g_area.t) b.U(t.Get());
            b.Flush(cl);
            Run(cl, K_AREA_TEMPORAL, g_r.w, g_r.h, z);
            b.U(g_area.t[AR_HIST].Get());
            b.Flush(cl);
            Run(cl, K_AREA_FILTER_A, g_r.w, g_r.h, z);
            b.U(g_area.t[AR_FILT].Get());
            b.Flush(cl);
            Run(cl, K_AREA_FILTER_B, g_r.w, g_r.h, z);
            b.U(g_area.t[AR_FILT].Get());
            g_area.lastBegin = g_begins; g_area.histFresh = false;
            g_area.ran[slot] = true;
        }
        b.Flush(cl);
        Stamp(cl, slot, RT_STAGE_DIRECT, true);
        Resolve(cl, slot, RT_STAGE_DIRECT, RT_STAGE_DIRECT);
        s.ranStages |= 1u << RT_STAGE_DIRECT;
        StatsCopy(cl, b, slot, SR_DIRECT);
    }
    // light shafts (stage TRACE_SHAFTS): the rows' visibility maps (u24), then the game's in-scatter march into the shared
    // texture (u23, COMMON between lists). Frames without rows pay nothing; the first one after a frame with rows clears it.
    const uint32_t nShaft = ShaftRows(p);
    const bool lampShafts = nShaft != 0u && scene && ShaftResOk(p) && g_sh.maps && g_sh.tex.r12 && g_cookie.tex;   // + the spot cookie (t23)
    const bool mainView = Cur().id == RT_VIEW_MAIN;  // sun shafts: main-view-only input (other views never run or bind u25 / u26)
    const bool sun = mainView && SunOn(p) && scene && g_sh.tex.r12 && g_sun.map && g_sun.state && g_sun.n == SunN(p);
    if (lampShafts) {
        const uint32_t S = ShaftMapSize(p), slots = (kShaftAtlas / S) * (kShaftAtlas / S), down = ShaftDown(p);
        Bind(cl, slot);
        Stamp(cl, slot, RT_STAGE_TRACE_SHAFTS, false);
        const uint32_t pass[4] = { 9u /*RT_PASS_SHAFTS*/, 0u, S, 0u };
        cl->SetComputeRoot32BitConstants(RP_PASS_CONSTANTS, 4, pass, 0);
        cl->SetPipelineState(g_p.pso[K_SHAFT_MAPS].Get());
        cl->Dispatch((S + 7) / 8, (S + 7) / 8, std::min(nShaft, slots));
        b.U(g_sh.maps.Get());
        b.T(g_sh.tex.r12.Get(), kCOM, kUAV);
        b.Flush(cl);
        cl->SetPipelineState(g_p.pso[K_SHAFT_MARCH].Get());
        cl->Dispatch((g_r.w / down + 7) / 8, (g_r.h / down + 7) / 8, 1);
        b.T(g_sh.tex.r12.Get(), kUAV, kCOM);
        b.Flush(cl);
        if (!sun) {
            Stamp(cl, slot, RT_STAGE_TRACE_SHAFTS, true);
            Resolve(cl, slot, RT_STAGE_TRACE_SHAFTS, RT_STAGE_TRACE_SHAFTS);
        }
        s.ranStages |= 1u << RT_STAGE_TRACE_SHAFTS;
        g_sh.dirty = true;
    }
    // sun shafts (same stage, after the lamp shafts): window state, the visibility map's due cells, then the march into u23
    // (adds to this frame's lamp shafts; overwrites otherwise). Sub-times in query pairs 12 / 13 for the log line.
    if (sun) {
        const uint32_t n = g_sun.n, down = ShaftDown(p);
        const bool lampsRan = (s.ranStages & (1u << RT_STAGE_TRACE_SHAFTS)) != 0u;
        const bool debugSun = p.gpu.mode.y == RT_DEBUG_SUNSHAFTS || p.gpu.mode.y == RT_DEBUG_SUNSHAFT_VIS;
        const bool full = g_sun.fresh || !g_sun.ranPrev || g_sun.sceneGen != SceneGeneration();
        Bind(cl, slot);
        if (!lampsRan) Stamp(cl, slot, RT_STAGE_TRACE_SHAFTS, false);
        StampPair(cl, slot, kQPairSunMap, false);
        const uint32_t pass[4] = { 10u /*RT_PASS_SUNSHAFTS*/, (lampsRan && !debugSun) ? 2u /*RT_PASS_Y_SUN_ADD*/ : 0u, full ? 1u : 0u, 0u };
        cl->SetComputeRoot32BitConstants(RP_PASS_CONSTANTS, 4, pass, 0);
        cl->SetPipelineState(g_p.pso[K_SUN_STATE].Get());
        cl->Dispatch(1, 1, 1);
        b.U(g_sun.state.Get());
        b.Flush(cl);
        cl->SetPipelineState(g_p.pso[K_SUN_MAP].Get());
        cl->Dispatch((n + 7) / 8, (n + 7) / 8, 1);
        b.U(g_sun.map.Get());
        b.T(g_sh.tex.r12.Get(), kCOM, kUAV);
        b.Flush(cl);
        StampPair(cl, slot, kQPairSunMap, true);
        StampPair(cl, slot, kQPairSunMarch, false);
        cl->SetPipelineState(g_p.pso[K_SUN_MARCH].Get());
        cl->Dispatch((g_r.w / down + 7) / 8, (g_r.h / down + 7) / 8, 1);
        b.T(g_sh.tex.r12.Get(), kUAV, kCOM);
        b.Flush(cl);
        StampPair(cl, slot, kQPairSunMarch, true);
        Stamp(cl, slot, RT_STAGE_TRACE_SHAFTS, true);
        Resolve(cl, slot, RT_STAGE_TRACE_SHAFTS, RT_STAGE_TRACE_SHAFTS);
        ResolvePairs(cl, slot, kQPairSunMap, 2);
        s.ranStages |= (1u << RT_STAGE_TRACE_SHAFTS) | kRanSunShafts;
        if (full) ++g_sun.winFull;
        ++g_sun.winFrames; g_sun.lastWord = SunWord(p);
        g_sun.fresh = false; g_sun.sceneGen = SceneGeneration();
        g_sh.dirty = true;
    }
    if (mainView) g_sun.ranPrev = sun;
    if (!lampShafts && !sun && g_sh.dirty && g_sh.tex.r12) {
        // rgb 0, a = 1: a neutral texel for the game's BlitAdd (frame x a + rgb), so even a stray add of a cleared texture is a no-op
        static const float kZero[4] = { 0.0f, 0.0f, 0.0f, 1.0f };
        b.T(g_sh.tex.r12.Get(), kCOM, kUAV);
        b.Flush(cl);
        cl->ClearUnorderedAccessViewFloat(Gpu(kHeapUav + kShaftTexUav), CpuOnly(kShaftTexUav), g_sh.tex.r12.Get(), kZero, 0, nullptr);
        b.T(g_sh.tex.r12.Get(), kUAV, kCOM);
        b.Flush(cl);
        g_sh.dirty = false;
    }
    SharedInputs(b, false);
    b.Flush(cl);
    Resolve(cl, slot, RT_STAGE_TRACE_GI, RT_STAGE_RR_GI);
    if (reflCtx) Resolve(cl, slot, RT_STAGE_TRACE_REFL, RT_STAGE_RR_REFL);   // pairs 8, 9 (9 unwritten in mode A: not "real")
    if (CapHot() && CapSlot(slot) >= 0) { CapTimer ct(slot); CapRecordB(cl, slot, Live(), rrView); }
}

bool NeedListB(const RtFrameParams& p) { return (p.flags & (RT_FF_GI | RT_FF_REFL)) || p.gpu.mode.y != 0u || HasDirectRows(p) || HasAreaRows(p) ||
                                                 ShaftRows(p) != 0u || g_sh.dirty || SunOn(p); }   // + light shadows, area shadows, light / sun shafts
// shafts-merge (lights.w bit 30): C# copied the game's volume buffer into RT_SHARED_SHAFTS_GAME before FRAME_END and copies
// RT_SHARED_SHAFTS back after it, so list C must run and merge on every such frame.
bool ShaftMerge(const RtFrameParams& p) { return (p.gpu.lights.w & kLightsWShaftMerge) != 0u && ShaftResOk(p) && g_sh.tex.r12 && g_sh.game.r12; }
bool NeedListC(const RtFrameParams& p) { return (p.flags & (RT_FF_GI | RT_FF_REFL)) || p.gpu.mode.y != 0u || HasDirectRows(p); }

struct EventTimer {
    View& v; int slot; LONGLONG t0;
    explicit EventTimer(int s) : v(Cur()), slot(s), t0(Qpc()) {}
    ~EventTimer() { if (slot >= 0) v.slot[slot].cpuTicks += Qpc() - t0; }
};

// ---- diagnostics lines (render thread; one compact line each, at most every 10 s) ---------------------------------
double SinceInitS() { return g_initQpc ? QpcMs(Qpc() - g_initQpc) / 1000.0 : -1.0; }

void CfNames(uint32_t cf, char* o, size_t n)
{
    static const char* k[8] = { "CB", "SUN", "GI", "NODEN", "SUNHIT", "MVFLIPY", "DSIGN", "GAMMA" };   // higher bits print as +0x...
    size_t at = 0; o[0] = 0;
    for (int i = 0; i < 8 && at + 10 < n; ++i)
        if (cf & (1u << i)) at += (size_t)snprintf(o + at, n - at, "%s%s", at ? " " : "", k[i]);
    if (cf & ~0xFFu) snprintf(o + at, n - at, "%s+0x%x", at ? " " : "", cf & ~0xFFu);
}

// RtShadeSH9 of Bindings.hlsli on the CPU (same packing; linear, no pow): the game's sky irradiance / pi for normal n.
void ShadeSH9(const RtFrameConstants& g, float nx, float ny, float nz, float out[3])
{
    const float n1[4] = { nx, ny, nz, 1.0f }, b[4] = { nx * ny, ny * nz, nz * nz, nz * nx };
    const float q = nx * nx - ny * ny;
    const float sh6[3] = { g.sh[6].x, g.sh[6].y, g.sh[6].z };
    for (int c = 0; c < 3; ++c) {
        const RtFloat4& a = g.sh[c]; const RtFloat4& bb = g.sh[3 + c];
        float v = a.x * n1[0] + a.y * n1[1] + a.z * n1[2] + a.w * n1[3] + bb.x * b[0] + bb.y * b[1] + bb.z * b[2] + bb.w * b[3] + sh6[c] * q;
        out[c] = v > 0.0f ? v : 0.0f;
    }
}
// Unity's LinearToGammaSpace (RtLinearToGamma): what EFT's ambient pass writes for that irradiance (x albedo as stored).
float LinToGamma(float v) { v = v > 1e-10f ? v : 1e-10f; v = 1.055f * std::pow(v, 0.41666667f) - 0.055f; return v > 0.0f ? v : 0.0f; }

// What the GPU reads this frame: the bytes in the upload ring slot bound as root CBV 0 (read back from the upload heap:
// slow uncached reads, but only one constant buffer every 10 s), compared with the params C# submitted.
void LogConstants(const RtFrameParams& p, int slot, const char* why)
{
    if (!g_p.uploadPtr) return;
    const RtFrameConstants& g = *reinterpret_cast<const RtFrameConstants*>(g_p.uploadPtr + (size_t)slot * kCbStride);
    RtFrameConstants sub = p.gpu; sub.mode.x |= NativeModeBitsImpl();   // the native composite bits are expected
    const bool same = memcmp(&g, &sub, sizeof(RtFrameConstants)) == 0;
    char cf[64]; CfNames(g.mode.x, cf, sizeof(cf));
    const D3D12_GPU_VIRTUAL_ADDRESS cbv = g_p.upload->GetGPUVirtualAddress() + (UINT64)slot * kCbStride;
    Log("consts (%s, frame %u, slot %d, root CBV %d = 0x%llx, %s): RT_FF 0x%x, mode (0x%x [%s], view %u, cb %u, seed 0x%x), "
        "knobs (%u %u %u %u), size (%u %u %u %u), sunDir (%.3f %.3f %.3f | r %.4f), sunColor (%.3f %.3f %.3f | w %.2f), "
        "shAr (%.3f %.3f %.3f %.3f), shAg (%.3f %.3f %.3f %.3f), shAb (%.3f %.3f %.3f %.3f), trace (%.1f %.1f %.3f %.4f), "
        "gi (%.2f %.2f %.2f %.2f), gi2 (%.2f %.1f %.1f %.1f), sun (%.2f %.2f %.3f %.0f), cam (%.1f %.1f %.1f), TLAS 0x%llx",
        why, p.gpu.size.w, slot, (int)RP_FRAME_CBV, (unsigned long long)cbv, same ? "= submitted" : "DIFFERS from submitted",
        p.flags, g.mode.x, cf, g.mode.y, g.mode.z, g.mode.w, g.knobs.x, g.knobs.y, g.knobs.z, g.knobs.w,
        g.size.x, g.size.y, g.size.z, g.size.w,
        g.sunDir.x, g.sunDir.y, g.sunDir.z, g.sunDir.w, g.sunColor.x, g.sunColor.y, g.sunColor.z, g.sunColor.w,
        g.sh[0].x, g.sh[0].y, g.sh[0].z, g.sh[0].w, g.sh[1].x, g.sh[1].y, g.sh[1].z, g.sh[1].w,
        g.sh[2].x, g.sh[2].y, g.sh[2].z, g.sh[2].w, g.trace.x, g.trace.y, g.trace.z, g.trace.w,
        g.gi.x, g.gi.y, g.gi.z, g.gi.w, g.gi2.x, g.gi2.y, g.gi2.z, g.gi2.w, g.sun.x, g.sun.y, g.sun.z, g.sun.w,
        g.cameraPos.x, g.cameraPos.y, g.cameraPos.z, (unsigned long long)(SceneReady() ? SceneTlas() : 0));
    // What would make the trace kernels early-out or every ray miss, in words (only when something is off).
    char w[640]; size_t at = 0; w[0] = 0;
    auto add = [&](const char* t) { if (at + strlen(t) + 3 < sizeof(w)) at += (size_t)snprintf(w + at, sizeof(w) - at, "%s%s", at ? "; " : "", t); };
    if ((p.flags & RT_FF_SUN) && !(g.mode.x & RT_CF_SUN)) add("RT_FF_SUN set but RT_CF_SUN missing in mode.x: CSTraceSun early-outs");
    if ((g.mode.x & RT_CF_SUN) && !(g.sunColor.w > 0.0f)) add("sunColor.w <= 0: CSTraceSun early-outs every pixel, no sun at GI hits, SUN_APPLY neutral");
    if ((p.flags & RT_FF_SUN) && !(p.flags & RT_FF_SUN_ACTIVE)) add("RT_FF_SUN_ACTIVE not set: sun mask not attached, SUN_APPLY skipped");
    if ((p.flags & RT_FF_GI) && !(g.mode.x & RT_CF_GI)) add("RT_FF_GI set but RT_CF_GI missing in mode.x: CSTraceGi early-outs");
    const float sl = std::sqrt(g.sunDir.x * g.sunDir.x + g.sunDir.y * g.sunDir.y + g.sunDir.z * g.sunDir.z);
    if (!(std::fabs(sl - 1.0f) < 0.01f)) add("sunDir is not unit length");
    if (g.sunColor.x == 0.0f && g.sunColor.y == 0.0f && g.sunColor.z == 0.0f) add("sunColor rgb = 0");
    bool shZero = true;
    for (int i = 0; i < 7; ++i) if (g.sh[i].x != 0.0f || g.sh[i].y != 0.0f || g.sh[i].z != 0.0f || g.sh[i].w != 0.0f) shZero = false;
    if (shZero) add("all 7 SH vectors = 0: the sky (miss) and sky-at-hit terms are black whatever the sky scale");
    if (!(g.trace.x > g.sun.z)) add("GI ray tMax (trace.x) <= tMin (sun.z): no GI hits possible");
    if (!(g.trace.y > g.sun.z)) add("sun ray tMax (trace.y) <= tMin (sun.z): no sun hits possible");
    if (!(g.sun.z >= 0.0f)) add("tMin (sun.z) negative or NaN");
    if (!(g.gi2.y > 0.0f)) add("GI max view distance (gi2.y) <= 0: every GI pixel early-outs");
    if (g.size.x != p.width || g.size.y != p.height) add("size.xy differs from the render size");
    if (!SceneReady()) add("no scene ready: trace kernels not dispatched");
    // The sky term itself (linear, before the sky scales): GI misses return gi.w x this, GI hits add albedo x gi2.x x this.
    float up[3], hz[3], dn[3];
    ShadeSH9(g, 0.0f, 1.0f, 0.0f, up); ShadeSH9(g, 0.7071f, 0.0f, 0.7071f, hz); ShadeSH9(g, 0.0f, -1.0f, 0.0f, dn);
    const float skyMax = std::fmax(std::fmax(std::fmax(up[0], up[1]), up[2]), std::fmax(std::fmax(hz[0], hz[1]), hz[2]));
    if (!(skyMax > 0.005f)) add("sky SH9 (up / horizon) < 0.005: GI misses and the sky at hits are ~black (night or no SH)");
    const bool sunAtHit = (g.mode.x & RT_CF_SUN_AT_HIT) && g.sunColor.w > 0.0f && g.sun.x > 0.0f;
    if (!sunAtHit) add("no sun at GI hits (needs RT_CF_SUN_AT_HIT, sunColor.w > 0, sun.x > 0): GI hits only get the sky term");
    const bool gammaFrame = (g.mode.x & RT_CF_SH_GAMMA) != 0;   // the bit means "the frame is in gamma space"
    Log("consts sky: SH9 (linear) up (%.3f %.3f %.3f), horizon (%.3f %.3f %.3f), down (%.3f %.3f %.3f); open-sky ambient "
        "written up (%.3f %.3f %.3f) x albedo (%s); GI miss = %.2f x SH radiance, sky at hits = %.2f x SH9 x albedo; sun at hits %s",
        up[0], up[1], up[2], hz[0], hz[1], hz[2], dn[0], dn[1], dn[2],
        gammaFrame ? LinToGamma(up[0]) : up[0], gammaFrame ? LinToGamma(up[1]) : up[1], gammaFrame ? LinToGamma(up[2]) : up[2],
        gammaFrame ? "gamma frame: LinearToGammaSpace, as WriteScreenAmbient" : "linear frame", g.gi.w, g.gi2.x, sunAtHit ? "on" : "off");
    if (at) Log("consts check: %s", w);
}

void LogRays(double seconds)
{
    const uint64_t* S = g_rays.sum[SR_SUN];
    const uint64_t* Gi = g_rays.sum[SR_GI];
    const uint32_t fs = g_rays.frames[SR_SUN], fg = g_rays.frames[SR_GI];
    char a[8][24];
    auto pct = [](char* o, uint64_t num, uint64_t den) -> const char* {
        if (!den) snprintf(o, 24, "-"); else snprintf(o, 24, "%.1f%%", 100.0 * (double)num / (double)den);
        return o;
    };
    auto per = [](uint64_t v, uint32_t f) { return f ? (double)v / (double)f / 1.0e6 : 0.0; };
    Log("rays (%.1f s): sun traced %.2f M/frame hit %s (early-out %s, sky %s, back-facing %s; %u frames, %.2f M px/frame, "
        "mean blocker %.1f m, bad rays %llu), GI traced %.2f M/frame hit %s (%u frames, %.2f M px/frame: sky %s, beyond max "
        "distance %s, GI off %s; mean hit %.1f m, bad rays %llu), AO hits within radius %s of GI rays (dedicated AO rays "
        "%.2f M/frame hit %s), sun-at-hit rays %.2f M/frame blocked %s",
        seconds, per(S[ST_SUN_TRACED], fs), pct(a[0], S[ST_SUN_HIT], S[ST_SUN_TRACED]),
        pct(a[1], S[ST_SUN_SKY] + S[ST_SUN_EARLY], S[ST_SUN_PIXELS]), pct(a[2], S[ST_SUN_SKY], S[ST_SUN_PIXELS]),
        pct(a[3], S[ST_SUN_BACK], S[ST_SUN_PIXELS]), fs, per(S[ST_SUN_PIXELS], fs),
        S[ST_SUN_HIT] ? (double)S[ST_SUN_TSUM] / (double)S[ST_SUN_HIT] : 0.0, (unsigned long long)S[ST_SUN_BADRAY],
        per(Gi[ST_GI_TRACED], fg), pct(a[4], Gi[ST_GI_HIT], Gi[ST_GI_TRACED]), fg, per(Gi[ST_GI_PIXELS], fg),
        pct(a[5], Gi[ST_GI_SKY], Gi[ST_GI_PIXELS]), pct(a[6], Gi[ST_GI_FAR], Gi[ST_GI_PIXELS]),
        pct(a[7], Gi[ST_GI_OFF], Gi[ST_GI_PIXELS]),
        Gi[ST_GI_HIT] ? (double)Gi[ST_GI_TSUM] / (double)Gi[ST_GI_HIT] : 0.0, (unsigned long long)Gi[ST_GI_BADRAY],
        pct(a[0], Gi[ST_GI_AO_NEAR], Gi[ST_GI_TRACED]), per(Gi[ST_GI_AO_TRACED], fg),
        pct(a[1], Gi[ST_GI_AO_HIT], Gi[ST_GI_AO_TRACED]), per(Gi[ST_GI_SUN_RAYS], fg),
        pct(a[2], Gi[ST_GI_SUN_BLOCK], Gi[ST_GI_SUN_RAYS]));
    const uint64_t* D = g_rays.sum[SR_DIRECT];
    const uint32_t fd = g_rays.frames[SR_DIRECT];
    if (fd)   // light shadows: only logged on windows in which the pass ran
        Log("rays, light shadows (%.1f s, %u frames): exact %.2f M/frame blocked %s; stochastic %.2f M px/frame, %.1f lights/px "
            "after culling, %.2f M rays/frame blocked %s, history dropped %s of its pixels", seconds, fd,
            per(D[ST_DIR_EX_RAYS], fd), pct(a[4], D[ST_DIR_EX_BLOCK], D[ST_DIR_EX_RAYS]), per(D[ST_DIR_MANY_PX], fd),
            D[ST_DIR_MANY_PX] ? (double)D[ST_DIR_MANY_ROWS] / (double)D[ST_DIR_MANY_PX] : 0.0, per(D[ST_DIR_MANY_RAYS], fd),
            pct(a[5], D[ST_DIR_MANY_BLOCK], D[ST_DIR_MANY_RAYS]), pct(a[6], D[ST_DIR_HIST_DROP], D[ST_DIR_MANY_PX]));
    if (fd && (D[ST_AREA_PX] || g_area.winFrames))   // area-light shadows: only on windows with area records
    {
        Log("rays, area-light shadows (%.1f s): %u frames with records (mean %.1f records), %.2f M px/frame lit by panels, %.1f panels/px, "
            "%.2f M rays/frame blocked %s, history dropped %s; applied %u times (render thread %.3f ms, list D GPU %.3f ms mean)",
            seconds, g_area.winFrames, g_area.winFrames ? (double)g_area.winRecords / g_area.winFrames : 0.0, per(D[ST_AREA_PX], fd),
            D[ST_AREA_PX] ? (double)D[ST_AREA_ROWS] / (double)D[ST_AREA_PX] : 0.0, per(D[ST_AREA_RAYS], fd),
            pct(a[7], D[ST_AREA_BLOCK], D[ST_AREA_RAYS]), pct(a[0], D[ST_AREA_DROP], D[ST_AREA_PX]), g_area.winApplied,
            g_area.winApplied ? g_area.winApplyCpuMs / g_area.winApplied : 0.0, g_area.winApplyGpuN ? g_area.winApplyGpuMs / g_area.winApplyGpuN : 0.0);
    }
    g_area.winFrames = g_area.winApplied = g_area.winRecords = g_area.winApplyGpuN = 0; g_area.winApplyCpuMs = g_area.winApplyGpuMs = 0.0;
    if (Gi[ST_GI_LAMP_RAYS] || Gi[ST_GI_NONOPAQUE])   // lamp / non-opaque counters: only logged once they are non-zero
        Log("rays, lamps (%.1f s): lamp shadow rays %.2f M/frame blocked %s, non-opaque candidates %.2f M/frame",
            seconds, per(Gi[ST_GI_LAMP_RAYS], fg), pct(a[3], Gi[ST_GI_LAMP_BLOCK], Gi[ST_GI_LAMP_RAYS]), per(Gi[ST_GI_NONOPAQUE], fg));
    memset(g_rays.sum, 0, sizeof(g_rays.sum));
    memset(g_rays.frames, 0, sizeof(g_rays.frames));
}

// Sun shafts: only on windows with sun frames. map = CSSunState + CSSunMap (the max shows full re-traces), march = CSSunMarch.
void LogSunShafts(double seconds)
{
    if (g_sun.winFrames) {
        const uint32_t w = g_sun.lastWord;
        Log("[shafts] sun map %.3f ms (max %.3f), march %.3f ms (%.1f s: %u frames, %u timed, %u full re-traces; map %u^2, refresh 1/%u, %u steps)",
            g_sun.winTimed ? g_sun.winMapMs / g_sun.winTimed : 0.0, g_sun.winMapMax, g_sun.winTimed ? g_sun.winMarchMs / g_sun.winTimed : 0.0,
            seconds, g_sun.winFrames, g_sun.winTimed, g_sun.winFull, g_sun.n, 1u << ((w >> 2) & 3u), 8u + 4u * ((w >> 4) & 0xFu));
    }
    g_sun.winFrames = g_sun.winTimed = g_sun.winFull = 0; g_sun.winMapMs = g_sun.winMarchMs = g_sun.winMapMax = 0.0;
    if (g_sh.winMerged) Log("[shafts] merged with the game's volume buffer on %u frames (%.1f s)", g_sh.winMerged, seconds);
    g_sh.winMerged = 0;
}

void LogPerf(double seconds)
{
    static const char* kName[RT_STAGE_COUNT_USED] = { "prepare", "sun trace", "RR sun", "sun apply", "GI trace", "RR GI",
        "composite", "D3D12 total", "D3D11 copy-in", "D3D11 wait sun", "D3D11 wait end", "scene update", "refl trace", "RR refl",
        "light shadows", "light shafts" };
    char line[1000]; size_t at = 0; line[0] = 0;
    float rtMs;
    {
        std::lock_guard<std::timed_mutex> lk(g_statsMu);
        StageStats& t = Main().st;
        for (int i = 0; i < RT_STAGE_COUNT_USED && at + 48 < sizeof(line); ++i) {
            if (t.winN[i]) at += (size_t)snprintf(line + at, sizeof(line) - at, "%s%s %.2f/%.2f", at ? ", " : "", kName[i],
                                                  t.winSum[i] / t.winN[i], (double)t.winMax[i]);
            else at += (size_t)snprintf(line + at, sizeof(line) - at, "%s%s -", at ? ", " : "", kName[i]);
            t.winSum[i] = 0; t.winMax[i] = 0; t.winN[i] = 0;
        }
        rtMs = t.renderThreadMs;
    }
    double used = 0, budget = 0;
    const bool vram = VramQuery(used, budget);
    // The process's NON_LOCAL (shared system memory) usage: a step of about 200 MB usually means an RR heap was demoted.
    DXGI_QUERY_VIDEO_MEMORY_INFO nl = {};
    const bool nlOk = G().adapter && SUCCEEDED(G().adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL, &nl));
    Log("perf (%.1f s, t+%.0f s after INIT): GPU ms mean/max %s; render thread %.2f ms; VRAM used %.0f / budget %.0f MB "
        "(frame %.0f, scene %.0f, rr %.0f MB), non-local used %.0f MB", seconds, SinceInitS(), line, (double)rtMs, vram ? used : -1.0,
        vram ? budget : -1.0, TrackedMB("frame"), TrackedMB("scene"), TrackedMB("rr"), nlOk ? nl.CurrentUsage / 1048576.0 : -1.0);
}

// FrameBegin, after the constants are in the ring: the first frame that traces a newly READY scene gets the constants
// line + the CPU scene probe; then every 10 s the constants, rays and perf lines.
void Diagnostics(const RtFrameParams& p, int slot, bool scene)
{
    const LONGLONG now = Qpc();
    if (!g_diagLast) g_diagLast = now;
    if (scene && SceneGeneration() != g_diagGen) {
        g_diagGen = SceneGeneration();
        LogConstants(p, slot, "first frame after scene READY");
        const float cam[3] = { p.gpu.cameraPos.x, p.gpu.cameraPos.y, p.gpu.cameraPos.z };
        SceneProbe(cam);
        return;
    }
    const double ms = QpcMs(now - g_diagLast);
    if (ms < kDiagPeriodMs) return;
    g_diagLast = now;
    LogConstants(p, slot, "every 10 s");
    LogRays(ms / 1000.0);
    LogPerf(ms / 1000.0);
    LogSunShafts(ms / 1000.0);
}

} // namespace

// =================================================================================================================
namespace rt {

// Frame capture: geometry of the current frame resources (main thread, plain reads like FrameFillStats).
uint32_t FrameNativeModeBits() { return NativeModeBitsImpl(); }
bool FrameCapGeometry(uint32_t& w, uint32_t& h, uint32_t& traceW, bool& rrDebug)
{
    w = g_r.w; h = g_r.h; traceW = g_r.traceW; rrDebug = g_r.priv[P_RR_DEBUG] != nullptr;
    return g_r.ok;
}
ID3D12RootSignature* FrameRootSignature() { return g_p.rs.Get(); }
ID3D12PipelineState* FramePso(int capk)
{
    const int k = capk == CAPK_SUN_APPLY ? K_SUN_APPLY : capk == CAPK_COMPOSITE ? K_COMPOSITE : K_COMPOSITE_CAP;
    return g_p.pso[k].Get();
}

} // namespace rt
namespace {
// Allocators (per ring slot) and command lists of a view: n lists (A, B, C[, D]).
bool CreateViewLists(View& v, int n)
{
    ID3D12Device5* dev = G().d12.Get();
    HRESULT hr;
    for (int s = 0; s < RT_RING; ++s)
        for (int l = 0; l < n; ++l) {
            hr = dev->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&v.slot[s].alloc[l]));
            if (FAILED(hr)) { Fail(RT_STATUS_PIPELINE_FAILED, "frame: allocator failed 0x%08lx", (unsigned long)hr); return false; }
        }
    for (int l = 0; l < n; ++l) {
        hr = dev->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, v.slot[0].alloc[l].Get(), nullptr, IID_PPV_ARGS(&v.list[l]));
        if (FAILED(hr)) { Fail(RT_STATUS_PIPELINE_FAILED, "frame: command list failed 0x%08lx", (unsigned long)hr); return false; }
        v.list[l]->Close();
    }
    return true;
}
} // namespace
namespace rt {

bool FramePipelinesCreate()
{
    if (g_p.ok) return true;
    if (!g_statsInit) StatsInit();
    ID3D12Device5* dev = G().d12.Get();
    if (!dev || !G().queue) { Fail(RT_STATUS_PIPELINE_FAILED, "frame: no device"); return false; }

    // Kernels: expected names (TRT_SHADER_<file>_<entry>) or, in a stub build, any "<file>_<entry>".
    int idx[K_COUNT];
    for (int k = 0; k < K_COUNT; ++k) {
        idx[k] = FindKernel(k);
        if (idx[k] < 0 && k >= K_TRACE_GI_CAP) { Log("frame: optional kernel %s missing (capture / spec / debug / one-ray twin: the base kernel runs)", kKernels[k].exact); continue; }
        if (idx[k] < 0) { Fail(RT_STATUS_PIPELINE_FAILED, "frame: kernel %s missing from the DLL", kKernels[k].exact); return false; }
    }
    HRESULT hr = dev->CreateRootSignature(0, g_trt_shaders[idx[K_PREPARE]].data, g_trt_shaders[idx[K_PREPARE]].size,
                                          IID_PPV_ARGS(&g_p.rs));
    if (FAILED(hr)) { Fail(RT_STATUS_PIPELINE_FAILED, "frame: root signature from CSPrepare RTS0 failed 0x%08lx", (unsigned long)hr); return false; }
    for (int k = 0; k < K_COUNT; ++k) {
        if (idx[k] < 0) continue;                    // optional capture kernel (debug only)
        D3D12_COMPUTE_PIPELINE_STATE_DESC d = {};
        d.pRootSignature = g_p.rs.Get();
        d.CS.pShaderBytecode = g_trt_shaders[idx[k]].data;
        d.CS.BytecodeLength = g_trt_shaders[idx[k]].size;
        hr = dev->CreateComputePipelineState(&d, IID_PPV_ARGS(&g_p.pso[k]));
        if (FAILED(hr) && k >= K_TRACE_GI_CAP) { Log("frame: optional PSO %s failed 0x%08lx (RT unaffected)", kKernels[k].exact, (unsigned long)hr); g_p.pso[k].Reset(); continue; }
        if (FAILED(hr)) { Fail(RT_STATUS_PIPELINE_FAILED, "frame: PSO %s failed 0x%08lx", kKernels[k].exact, (unsigned long)hr); return false; }
    }

    // Format support: typed UAV store for every private format, typed UAV load for the in-place colour.
    D3D12_FEATURE_DATA_D3D12_OPTIONS o = {};
    dev->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS, &o, sizeof(o));
    for (int i = 0; i < P_COUNT + 2; ++i) {
        const bool color = i == P_COUNT;             // shared Color: typed UAV load + store (in-place composite)
        DXGI_FORMAT f = i < P_COUNT ? kPriv[i].fmt : color ? kShared[RT_SHARED_COLOR].fmt : kShared[RT_SHARED_SUN_APPLY].fmt;
        D3D12_FEATURE_DATA_FORMAT_SUPPORT fs = { f, D3D12_FORMAT_SUPPORT1_NONE, D3D12_FORMAT_SUPPORT2_NONE };
        if (FAILED(dev->CheckFeatureSupport(D3D12_FEATURE_FORMAT_SUPPORT, &fs, sizeof(fs))) ||
            !(fs.Support1 & D3D12_FORMAT_SUPPORT1_TYPED_UNORDERED_ACCESS_VIEW) ||
            !(fs.Support2 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_STORE)) {
            Fail(RT_STATUS_PIPELINE_FAILED, "frame: format %d has no typed UAV store", (int)f); return false;
        }
        if (color && (!o.TypedUAVLoadAdditionalFormats || !(fs.Support2 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_LOAD))) {
            Fail(RT_STATUS_PIPELINE_FAILED, "frame: R16G16B16A16_FLOAT has no typed UAV load (composite in place)"); return false;
        }
    }

    // Light-shadow textures: typed UAV load + store (not fatal: the feature stays off without them).
    g_dir.formatsOk = true;
    for (int i = 0; i < D_COUNT; ++i) {
        D3D12_FEATURE_DATA_FORMAT_SUPPORT fs = { kDir[i].fmt, D3D12_FORMAT_SUPPORT1_NONE, D3D12_FORMAT_SUPPORT2_NONE };
        if (FAILED(dev->CheckFeatureSupport(D3D12_FEATURE_FORMAT_SUPPORT, &fs, sizeof(fs))) || !o.TypedUAVLoadAdditionalFormats ||
            !(fs.Support2 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_STORE) || !(fs.Support2 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_LOAD)) {
            Log("frame: format %d has no typed UAV load/store: ray-traced light shadows unavailable", (int)kDir[i].fmt);
            g_dir.formatsOk = false;
        }
    }

    g_area.formatsOk = true;                         // the same rule for the area-shadow textures
    for (int i = 0; i < AR_COUNT; ++i) {
        D3D12_FEATURE_DATA_FORMAT_SUPPORT fs = { kArea[i].fmt, D3D12_FORMAT_SUPPORT1_NONE, D3D12_FORMAT_SUPPORT2_NONE };
        if (FAILED(dev->CheckFeatureSupport(D3D12_FEATURE_FORMAT_SUPPORT, &fs, sizeof(fs))) || !o.TypedUAVLoadAdditionalFormats ||
            !(fs.Support2 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_STORE) || !(fs.Support2 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_LOAD)) {
            Log("frame: format %d has no typed UAV load/store: area-light shadows unavailable", (int)kArea[i].fmt);
            g_area.formatsOk = false;
        }
    }

    {   // light shafts: typed UAV load + store of the map atlas format (not fatal: the feature stays off)
        D3D12_FEATURE_DATA_FORMAT_SUPPORT fs = { kShaftMapFmt, D3D12_FORMAT_SUPPORT1_NONE, D3D12_FORMAT_SUPPORT2_NONE };
        g_sh.formatsOk = SUCCEEDED(dev->CheckFeatureSupport(D3D12_FEATURE_FORMAT_SUPPORT, &fs, sizeof(fs))) && o.TypedUAVLoadAdditionalFormats &&
                         (fs.Support2 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_STORE) && (fs.Support2 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_LOAD);
        if (!g_sh.formatsOk) Log("frame: format %d has no typed UAV load/store: light shafts unavailable", (int)kShaftMapFmt);
    }
    D3D12_DESCRIPTOR_HEAP_DESC hd = {};
    hd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV; hd.NumDescriptors = kHeapTotal; hd.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
    hr = dev->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&g_p.heap));
    if (SUCCEEDED(hr)) {
        hd.NumDescriptors = kCpuTotal; hd.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_NONE;
        hr = dev->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&g_p.cpuHeap));
    }
    if (FAILED(hr)) { Fail(RT_STATUS_PIPELINE_FAILED, "frame: descriptor heap failed 0x%08lx", (unsigned long)hr); return false; }
    g_initQpc = Qpc();
    // Ray statistics: counters + per-slot readback. Not fatal: without them gPass.y stays 0 and u10 is a null raw view.
    g_p.stats = CreateBuffer(kStatBytes, D3D12_HEAP_TYPE_DEFAULT, kCOM, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, "ToastRT ray stats");
    g_p.statsReadback = CreateBuffer((uint64_t)RT_RING * kStatBytes, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST,
                                     D3D12_RESOURCE_FLAG_NONE, "ToastRT ray stats readback");
    {
        void* sm = nullptr;
        D3D12_RANGE all = { 0, (SIZE_T)RT_RING * kStatBytes };
        if (!g_p.stats || !g_p.statsReadback || FAILED(g_p.statsReadback->Map(0, &all, &sm)) || !sm) {
            Log("frame: ray statistics buffers unavailable: no 'rays' lines");
            g_p.stats.Reset(); g_p.statsReadback.Reset(); g_p.statsPtr = nullptr;
        } else g_p.statsPtr = static_cast<const uint8_t*>(sm);
    }
    g_rays = RayStats();
    g_p.inc = dev->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
    g_p.heapCpu = g_p.heap->GetCPUDescriptorHandleForHeapStart();
    g_p.heapGpu = g_p.heap->GetGPUDescriptorHandleForHeapStart();
    g_p.cpuHeapCpu = g_p.cpuHeap->GetCPUDescriptorHandleForHeapStart();
    if (!LightsCreate() || !DynamicCreate()) { Fail(RT_STATUS_PIPELINE_FAILED, "frame: light and dynamic-object buffers failed"); return false; }
    SkinCreate();                                    // skinned characters: PSOs at INIT (never fatal)
    LightGridCreate();                               // not fatal: without it the many-lights kernels sample uniformly
    WriteFrameDescriptors();                         // all null until FrameEnsureSize
    for (int s = 0; s < RT_RING; ++s) SceneWriteDescriptors(Cpu(kHeapScene + kSceneSrvCount * (UINT)s), g_p.inc);

    D3D12_QUERY_HEAP_DESC qd = {};
    qd.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP; qd.Count = kQueryTotal;
    hr = dev->CreateQueryHeap(&qd, IID_PPV_ARGS(&g_p.queries));
    if (FAILED(hr)) { Fail(RT_STATUS_PIPELINE_FAILED, "frame: query heap failed 0x%08lx", (unsigned long)hr); return false; }
    if (!G().timestampFreq) { UINT64 f = 0; if (SUCCEEDED(G().queue->GetTimestampFrequency(&f))) G().timestampFreq = f; }

    g_p.readback = CreateBuffer((uint64_t)kQueryTotal * 8, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST,
                                D3D12_RESOURCE_FLAG_NONE, "frame timestamps readback");
    g_p.upload = CreateBuffer((uint64_t)kCbCount * kCbStride, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ,
                              D3D12_RESOURCE_FLAG_NONE, "frame constants ring");
    if (!g_p.readback || !g_p.upload) { Fail(RT_STATUS_OUT_OF_MEMORY, "frame: ring buffers failed"); return false; }
    void* m = nullptr;
    D3D12_RANGE whole = { 0, (SIZE_T)kQueryTotal * 8 };
    if (FAILED(g_p.readback->Map(0, &whole, &m)) || !m) { Fail(RT_STATUS_PIPELINE_FAILED, "frame: readback Map failed"); return false; }
    g_p.readbackPtr = (const uint64_t*)m;            // persistently mapped; read only after the slot's fence completes
    D3D12_RANGE none = { 0, 0 };
    m = nullptr;
    if (FAILED(g_p.upload->Map(0, &none, &m)) || !m) { Fail(RT_STATUS_PIPELINE_FAILED, "frame: upload Map failed"); return false; }
    g_p.uploadPtr = (uint8_t*)m;
    g_p.bytes = AllocBytes(g_p.readback.Get()) + AllocBytes(g_p.upload.Get()) + AllocBytes(g_p.stats.Get()) +
                AllocBytes(g_p.statsReadback.Get());
    TrackMemory("frame", g_p.bytes);

    if (!CreateViewLists(Main(), 4)) return false;   // view 0: lists A, B, C, D
    for (int i = 1; i < RT_VIEW_COUNT; ++i) {        // further views: their regions after the main view's, lists A, B, C
        View& v = g_view[i];
        v.id = i;
        v.heapBase = kHeapCount + (UINT)(i - 1) * kViewHeapCount;
        v.cpuBase = kCpuCount * (UINT)i;
        v.cbBase = RT_RING + (UINT)(i - 1) * RT_RING * 2u; v.cbPerSlot = 2;
        v.queryBase = (UINT)i * RT_RING * kQueriesPerSlot;
        v.tlList[0] = kTlListViewA; v.tlList[1] = kTlListViewB; v.tlList[2] = kTlListViewC; v.tlList[3] = -1;
        v.status = RT_STATUS_OK;
        if (!CreateViewLists(v, 3)) return false;
        WriteViewDescriptors(v);                     // all null until its prewarm
    }
    {   // list D timestamps (not fatal: without them the apply cost is just not counted)
        D3D12_QUERY_HEAP_DESC aq = {}; aq.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP; aq.Count = RT_RING * 2;
        g_area.readback = CreateBuffer((uint64_t)RT_RING * 2 * 8, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST,
                                       D3D12_RESOURCE_FLAG_NONE, "area apply timestamps readback");
        void* am = nullptr;
        D3D12_RANGE ar = { 0, (SIZE_T)RT_RING * 2 * 8 };
        if (FAILED(dev->CreateQueryHeap(&aq, IID_PPV_ARGS(&g_area.queries))) || !g_area.readback || FAILED(g_area.readback->Map(0, &ar, &am)) || !am) {
            g_area.queries.Reset(); g_area.readback.Reset(); g_area.readbackPtr = nullptr;
        } else g_area.readbackPtr = static_cast<const uint64_t*>(am);
    }
    g_p.ok = true;
    Log("frame: pipelines ready (root signature from %s, %d PSOs incl. 7 capture-only variants, heap %u descriptors (scope view %u), %u timestamps, ts freq %llu Hz)",
        g_trt_shaders[idx[K_PREPARE]].name, (int)K_COUNT, kHeapTotal, kViewHeapCount, kQueryTotal, (unsigned long long)G().timestampFreq);
    return true;
}

bool FrameEnsureSize(uint32_t w, uint32_t h, uint32_t frameFlags)
{
    View& v = Enter(RT_VIEW_MAIN);
    const bool prewarm = w == 0 || h == 0;
    float pwDn = -1.0f;                              // 1.4: dyn.w the host gave with RtPrewarm (-1: none)
    bool staged = false;                             // 1.4: RtPrewarm bit 30
    if (prewarm) {                                   // PREWARM: the caller passes 0,0,0 = the values stored by RtPrewarm
        std::lock_guard<std::mutex> lk(g_prewarmMu);
        w = v.prewarmW; h = v.prewarmH; frameFlags = v.prewarmFlags;
        pwDn = g_prewarmDn;                          // 1.4
        staged = v.prewarmStaged;                    // 1.4
    }
    if (prewarm) {                                   // 1.4: the optional render-size textures follow the PREWARM flags only
        g_opt.want = frameFlags & (RT_FF_STENCIL | RT_FF_SKIN_MOTION | RT_FF_SUN_MASK);   // + RT_FF_SUN_MASK
        g_opt.failed = 0;                            // a PREWARM retries a texture whose creation failed
    }
    if (!g_p.ok) { Fail(RT_STATUS_PIPELINE_FAILED, "frame: FrameEnsureSize before pipelines"); return false; }
    if (w == 0 || h == 0 || w > 16384 || h > 16384) { Log("frame: FrameEnsureSize ignored, size %ux%u", w, h); return false; }
    const uint32_t ctx = frameFlags & kCtxFlags;
    float dnS = g_dnReq >= 0.0f ? g_dnReq : DnScaleWanted(nullptr);   // RR resolution scale
    if (pwDn >= 0.0f) {                              // 1.4: PREWARM with the host's scale = what DnScaleWanted
        RtFrameParams hp = {};                       // 1.4: makes of the first frame's dyn.w, so that frame
        hp.gpu.dyn.w = pwDn;                         // 1.4: finds context A and the low-res set already built
        dnS = DnScaleWanted(&hp);                    // 1.4
    }
    // 1.4: a staged size change in progress: the same target continues (one part per staged PREWARM; a
    // FRAME_BEGIN or an unstaged PREWARM finishes it at once), another target abandons it.
    if (g_stg.step != ST_IDLE) {
        if (w == g_stg.w && h == g_stg.h && ctx == g_stg.plan.ctx && dnS == g_stg.dnS &&
            (!prewarm || (frameFlags & (RT_FF_STENCIL | RT_FF_SKIN_MOTION | RT_FF_SUN_MASK)) == (g_stg.flags & (RT_FF_STENCIL | RT_FF_SKIN_MOTION | RT_FF_SUN_MASK))))
            return StageRun(!(prewarm && staged));
        StageAbandon(prewarm ? "a PREWARM with another size or flags" : "a FRAME_BEGIN with another size or flags");
    }
    if (pwDn >= 0.0f) Log("frame: PREWARM RR resolution scale %.3f (host dyn.w %.3f given with RtPrewarm)", (double)dnS, (double)pwDn);   // 1.4
    const bool sizeChanged = w != g_r.w || h != g_r.h;   // after a possible abandon (it clears the size)
    const bool dnChanged = DnScaleChanged(w, h, ctx, dnS);
    if (g_r.ok && !sizeChanged && OptRenderNeedsChange()) {   // 1.4: RT_FF_STENCIL / RT_FF_SKIN_MOTION changed at the same size
        if (!QuiesceGpu()) return false;
        g_d11Waited = g_lastD12;
        if (OptRenderEnsure(w, h, false)) {
            WriteFrameDescriptors();
            v.generation.fetch_add(1);               // C# re-wraps (RtGetSharedTexture 11 / 12 changed)
            Log("frame: 1.4 optional textures for prewarm flags 0x%x: skin motion %s, stencil %s, sun mask %s, generation %d", frameFlags,   // + sun mask
                g_opt.cur[O_SKINMOT].r12 ? "on" : "off", g_opt.cur[O_STENCIL].r12 ? "on" : "off", g_opt.cur[O_SUNMASK].r12 ? "on" : "off", (int)v.generation.load());
        }
    }
    if (g_r.ok && !sizeChanged && ctx == g_r.ctx && !dnChanged) return true;
    if (g_r.ok && !sizeChanged && (ctx & kResFlags) == (g_r.ctx & kResFlags) && !dnChanged) {
        // Only SUN / GI switched: no QuiesceGpu, no new resources; a context that exists is kept / reused, a missing one
        // is created (DenoiserEnsure destroys nothing here).
        Log("frame: sun/GI switched (flags 0x%x -> 0x%x) from %s: frame resources kept, t+%.1f s after INIT", g_r.ctx, ctx,
            prewarm ? "the PREWARM event" : "FRAME_BEGIN", SinceInitS());
        if (!DenoiserEnsure(w, h, frameFlags)) return false;
        g_r.ctx = ctx;
        ApplyFrameResidency();
        UpdateReservation("sun/GI switched");
        return true;
    }
    if (prewarm && staged && sizeChanged) {          // the host repeats PREWARM: build over several render events
        StageBegin(w, h, frameFlags, dnS);
        return true;
    }
    Log("frame: (re)creating for %ux%u flags 0x%x from %s, t+%.1f s after INIT", w, h, frameFlags,
        prewarm ? "the PREWARM event" : "FRAME_BEGIN (size / context flags changed in a frame)", SinceInitS());
    if (CapHot()) CapAbort("frame resources re-created (size / context flags changed)", g_lastD12);
    const LONGLONG q0 = Qpc();                        // where the time of a one-event re-creation goes (one log line)
    if (!QuiesceGpu()) return false;
    const LONGLONG q1 = Qpc();
    for (auto& s : v.slot) { s.begun = false; s.readPending = false; s.statsCopied = 0; }
    for (bool& h : g_rays.haveLast) h = false;      // unread copies were dropped: take a new baseline
    g_d11Waited = g_lastD12;                          // CPU-idle: everything signalled so far is complete
    if (!CreateResources(w, h, ctx, sizeChanged)) return false;
    for (auto& c : v.in) c = InputCache();
    const LONGLONG q2 = Qpc();
    {   // the reduced-resolution set before DenoiserEnsure (context A is created at its size)
        const DnSources src = { P(P_LINDEPTH), P(P_MOTION), P(P_NORMALS), P(P_DIFFALB), P(P_SPECALB), P(P_GI_NOISY), P(P_AO_NOISY), P(P_REFL_NOISY) };
        DnScaleEnsure(w, h, ctx, dnS, src);
    }
    const LONGLONG q3 = Qpc();
    if (!DenoiserEnsure(w, h, frameFlags)) return false;
    const LONGLONG q4 = Qpc();
    ApplyFrameResidency();
    UpdateReservation("frame resources");
    LogVram("after FrameEnsureSize");
    if (prewarm) ApplyTestPressure();
    const LONGLONG q5 = Qpc();
    Log("frame: re-created in one render event: %.1f ms (GPU idle wait %.1f, textures %.1f, low-res set %.1f, RR contexts %.1f, "
        "residency + reservation %.1f ms)", QpcMs(q5 - q0), QpcMs(q1 - q0), QpcMs(q2 - q1), QpcMs(q3 - q2), QpcMs(q4 - q3), QpcMs(q5 - q4));
    return true;
}

// E1 (camera BeforeLighting). C# has already CopyTexture'd the inputs whose pointers are NULL.
void FrameBegin(int slot)
{
    slot &= RT_RING - 1;
    View& v = Enter(RT_VIEW_MAIN);
    Slot& s = v.slot[slot];
    s.cpuTicks = 0;                                   // new use: E1 + E2 + E3 of this frame accumulate here
    EventTimer et(slot);
    if (!g_p.ok) return;
    const RtFrameParams& p0 = FrameSlot(slot);
    // A context the self-check lost runs its signal without the denoiser (noisy, RT stays on) instead of going black.
    static RtFrameParams s_lost;
    const bool lost = DenoiserLost(p0.flags);
    if (lost) { s_lost = p0; s_lost.flags |= RT_FF_NO_DENOISER; s_lost.gpu.mode.x |= RT_CF_NO_DENOISER; }
    const RtFrameParams& p = lost ? s_lost : p0;
    ExtTake(slot, p);                                 // 1.4: this frame's ext block (all zero without RtSubmitFrameExt)

    // Retired shared set: release after a few frames (C# re-wrapped by then).
    RetireTick();

    // An E1 whose previous E3 never came (camera skipped): its slot is just "done" at its last signal.
    for (auto& o : v.slot) o.begun = false;

    // Size / context flag change: re-create. A size change skips this frame (C#'s externals are the old set).
    g_dnReq = DnScaleWanted(&p);                      // RR resolution scale requested by this frame
    if (!g_r.ok || p.width != g_r.w || p.height != g_r.h || (p.flags & kCtxFlags) != g_r.ctx ||
        DnScaleChanged(p.width, p.height, p.flags & kCtxFlags, g_dnReq)) {   // or an RR resolution change
        bool sizeChange = !g_r.ok || p.width != g_r.w || p.height != g_r.h;
        if (!FrameEnsureSize(p.width, p.height, p.flags) || sizeChange) return;
    }
    if (!p.texDepth) { if (Once(1)) Log("frame: params.texDepth is NULL: frames skipped"); return; }
    if (p.gpu.size.z != g_r.traceW && Once(2))
        Log("frame: WARNING gpu.size.z = %u but the GI trace width is %u", p.gpu.size.z, g_r.traceW);

    // Ring slot reuse: CPU-wait for its previous use (normally long complete), then read its timestamps.
    if (s.done && !WaitCpu(s.done, kSlotWaitMs)) return;
    const bool pending = s.readPending;
    float rrSun, rrGi;
    ReadSlotTimings(slot, rrSun, rrGi);
    TlFrameSlot(slot);                               // timeline: after the slot's previous timings were read
    DenoiserObserve(p.flags, rrSun, rrGi);           // slow-state self-check (may QuiesceGpu + re-create one context)
    if (!Healthy()) return;
    UpdateReservation("frame");                      // cheap unless our total moved by > 32 MB (scene READY)
    if (pending) ReadSlotStats(slot); else s.statsCopied = 0;
    for (auto& a : s.alloc) if (FAILED(a->Reset())) { Fail(RT_STATUS_DISPATCH_FAILED, "frame: allocator Reset failed"); return; }
    s.ranStages = 0; s.lists = 0; s.sunWaited = false; s.s1 = 0; s.sLast = 0;
    g_directRan[slot] = false;
    g_emitRan[slot] = false;
    g_area.ran[slot] = false;
    ++g_begins;
    if (g_lightReaders[slot] > s.done && !WaitCpu(g_lightReaders[slot], kSlotWaitMs)) return;   // a scope frame still reads them
    LightsBegin(slot);                                // this slot's light rows (the GPU is done with them)
    g_emitRows[slot] = DirectExactRows(p) != 0u      // emissive surfaces: glow rows in this frame's exact block
        ? LightsCountFlag(slot, p.gpu.lights.x + p.gpu.reserved0.y, DirectExactRows(p), RT_LIGHTF_EMIT_ADD) : 0u;
    if (CapHot()) {                                   // frame capture: is this frame recorded?
        CapTimer ct(slot);
        CapFrameBegin(slot, p, Live(), g_lastD12);
        if (ID3D12Resource* gp = CapGiParts()) CapU11(gp);   // u11 = the GI parts array (never nulled while lists may run:
    }                                                 // stale = unused; WriteFrameDescriptors nulls it after a QuiesceGpu)

    memcpy(g_p.uploadPtr + (size_t)CbIndex(v, slot) * kCbStride, &p.gpu, sizeof(RtFrameConstants));
    reinterpret_cast<RtFrameConstants*>(g_p.uploadPtr + (size_t)CbIndex(v, slot) * kCbStride)->mode.x |= NativeModeBitsImpl();   // native composite bits
    ExtWriteCb(g_p.uploadPtr + (size_t)CbIndex(v, slot) * kCbStride, g_extSnap[slot]);   // 1.4: cb 944..1023
    ExtWriteTail(g_p.uploadPtr + (size_t)CbIndex(v, slot) * kCbStride, slot);              // cb 1008
    {   // one line whenever the frame-relative game-match bound (C# hideout / Hideout Siege rows) switches on or off
        static uint32_t s_matchFrame = 0;
        const uint32_t mf = p.gpu.mode.x & RT_CF_MATCH_FRAME;
        if (mf != s_matchFrame) {
            s_matchFrame = mf;
            Log("composite: game-match bound %s (strength %.2f, brightest %.2f)", mf ? "frame-relative (only adds light; RT_CF_MATCH_FRAME)" : "ambient-based (raid)",
                p.gpu.reserved1.x, p.gpu.reserved1.z);
        }
    }
    SceneWriteDescriptors(Cpu(kHeapScene + kSceneSrvCount * (UINT)slot), g_p.inc);   // rewritten every frame: 4 views
    const bool scene = SceneReady() && SceneTlas() != 0;
    Diagnostics(p, slot, scene);

    // Native input copies (D3D11), timed.
    if (!CheckInput(RT_SHARED_DEPTH, p.texDepth)) return;
    ID3D11DeviceContext4* c11 = G().ctx11.Get();
    TlMark(TLM_E1_BEGIN);
    D11TimerBegin(slot, RT_STAGE_D3D11_COPY_IN);
    c11->CopyResource(g_r.shared[RT_SHARED_DEPTH].t11.Get(), (ID3D11Resource*)p.texDepth);
    void* const gb[3] = { p.texGBuffer0, p.texGBuffer1, p.texGBuffer2 };
    for (int i = 0; i < 3; ++i)
        if (gb[i] && CheckInput(RT_SHARED_GBUFFER0 + i, gb[i]))
            c11->CopyResource(g_r.shared[RT_SHARED_GBUFFER0 + i].t11.Get(), (ID3D11Resource*)gb[i]);
    D11TimerEnd(slot, RT_STAGE_D3D11_COPY_IN);
    TlMark(TLM_E1_COPIED);

    SyncD11ToD12();                                   // only queues a wait after a skipped E3
    {   // reflections: the slot's record + the game's cubemap copy (D3D11, behind the wait above: no list still reads the copy)
        uint8_t* cb = g_p.uploadPtr + (size_t)slot * kCbStride;
        g_reflOn[slot] = ReflBegin(slot, p, (g_r.ctx & RT_FF_REFL) != 0);   // also copies the cube for specular occlusion alone
        if (ReflDescriptorsDirty()) { if (!QuiesceGpu()) return; ReflWriteCubeSrv(Cpu(kHeapSrv + 20)); g_d11Waited = g_lastD12; }
        ReflConstants(slot, cb);
        if (!g_reflOn[slot]) reinterpret_cast<RtFrameConstants*>(cb)->mode.x &= ~RT_CF_REFL;
    }
    if (SceneEmissionNeedsPrepare()) {                // emissive surfaces: a built scene's emission table (t22), once per scene
        if (!QuiesceGpu()) return;
        g_d11Waited = g_lastD12;
        SceneEmissionPrepare();
        SceneEmissionWriteSrv(Cpu(kHeapSrv + kSrvMaterialEmission));
    }
    if (SceneSpecNeedsPrepare()) {                    // 1.4: a built scene's material spec table (t24), once per scene
        if (!QuiesceGpu()) return;
        g_d11Waited = g_lastD12;
        SceneSpecPrepare();
        SceneSpecWriteSrv(Cpu(kHeapSrv + kSrvMaterialSpec));
    }
    {
        const bool emit = g_emitRows[slot] != 0u || EmitView(p);
        if ((HasDirectRows(p) || emit) && !DirectEnsure(DirectManyRows(p) != 0u, emit) && !Healthy()) return;   // light-shadow textures (first use)
    }
    if (HasAreaRows(p) && !AreaEnsure() && !Healthy()) return;                                // area-shadow textures + tables
    if (HasAreaRows(p)) { ++g_area.winFrames; g_area.winRecords += AreaRows(p); }
    if (ShaftRows(p) != 0u && !ShaftsEnsure() && !Healthy()) return;                         // map atlas (first use)
    if (ShaftRows(p) != 0u && !ShaftCookieEnsure() && !Healthy()) return;                    // spot cookie (first use after the host's hand-over)
    if (SunOn(p) && !SunEnsure(SunN(p)) && !Healthy()) return;                                 // sun-shaft map + state (first use / new size)
    if (!SunOn(p)) g_sun.ranPrev = false;             // a gap (also without list B): the next sun frame re-traces every cell
    const bool async = AsyncListsReady(v);            // lists A/B on the compute queue
    if (!Healthy()) return;
    uint64_t v0 = Signal11();
    if (async) Wait12Q(g_aq.q.Get(), g_aq.waited, v0);
    else Wait12(v0);

    if (!BeginList(0, slot)) return;
    RecordA(slot, p, scene);
    uint64_t s1 = SubmitList(0);
    if (!s1) return;
    s.lists |= 1; s.s1 = s1; s.sLast = s1; s.done = s1;
    s.readPending = true; s.begun = true;

    if (NeedListB(p)) {
        if (!BeginList(1, slot)) return;
        RecordB(slot, p, scene);
        uint64_t s2 = SubmitList(1);
        if (!s2) { s.begun = false; return; }
        s.lists |= 2; s.sLast = s2; s.done = s2;
    }
    if (CapHot()) CapListsDone(slot, s.lists, g_lastD12);
    TlMark(TLM_E1_END);
    { std::lock_guard<std::timed_mutex> lk(g_statsMu); v.st.lastFrameIndex = p.gpu.size.w; }
}

// E2 (sun light AfterScreenspaceMask): D3D11 waits for list A (sun apply) before C# blits it into the masks.
void FrameSunWait(int slot)
{
    slot &= RT_RING - 1;
    View& v = Enter(RT_VIEW_MAIN);
    EventTimer et(slot);
    Slot& s = v.slot[slot];
    if (!s.begun || !s.s1 || s.sunWaited) return;
    TlMark(TLM_E2_BEGIN);
    D11TimerBegin(slot, RT_STAGE_D3D11_WAIT_SUN);
    if (s.s1 > g_d11Waited) { Wait11(s.s1); g_d11Waited = s.s1; }
    D11TimerEnd(slot, RT_STAGE_D3D11_WAIT_SUN);
    TlMark(TLM_E2_END);
    s.sunWaited = true;
}

// E3 (camera AfterLighting): colour in, list C (composite in place), D3D11 waits, colour out.
void FrameEnd(int slot)
{
    slot &= RT_RING - 1;
    View& v = Enter(RT_VIEW_MAIN);
    Slot& s = v.slot[slot];
    {
        EventTimer et(slot);
        if (!s.begun) return;
        s.begun = false;
        const RtFrameParams& p = FrameSlot(slot);
        ID3D11DeviceContext4* c11 = G().ctx11.Get();
        TlMark(TLM_E3_BEGIN);
        D11TimerBegin(slot, RT_STAGE_D3D11_WAIT_END);
        SyncD11ToD12();                               // waits for S2 (or S1): the fence-order rule; this is the exposed GI cost
        // The indoor mask is final only at AfterLighting, so it is copied here, at the start of E3 (behind the wait for
        // list B: B of this frame has read the previous copy). List C uses it this frame; list B of the next frame reads
        // this copy (one frame old for the GI sky term).
        if ((p.flags & RT_FF_INDOOR) && p.texIndoor && CheckInput(RT_SHARED_INDOOR, p.texIndoor))
            c11->CopyResource(g_r.shared[RT_SHARED_INDOOR].t11.Get(), (ID3D11Resource*)p.texIndoor);
        const bool compose = NeedListC(p) || g_directRan[slot] || FrameExtBit(slot, RT_EXT_SUNPBR), merge = ShaftMerge(p);   // + the sun relight
        if (compose || merge) {
            const bool nativeColor = compose && p.texColor && CheckInput(RT_SHARED_COLOR, p.texColor);
            if (nativeColor) c11->CopyResource(g_r.shared[RT_SHARED_COLOR].t11.Get(), (ID3D11Resource*)p.texColor);
            uint64_t v1 = Signal11();
            Wait12(v1);
            if (BeginList(2, slot)) {
                ID3D12GraphicsCommandList* cl = v.list[2].Get();
                Barriers b;
                Bind(cl, slot);
                const bool capC = compose && CapHot() && CapSlot(slot) >= 0;
                if (compose) {
                if (capC) { CapTimer ct(slot); CapRecordCBefore(cl, slot, Live()); }   // in.color / in.indoor before the composite
                Stamp(cl, slot, RT_STAGE_COMPOSITE, false);
                SharedInputs(b, true);
                b.T(S(RT_SHARED_COLOR), kCOM, kUAV);
                const bool shaftView = (p.gpu.mode.y == RT_DEBUG_SHAFTS || p.gpu.mode.y == RT_DEBUG_SUNSHAFTS ||
                                        p.gpu.mode.y == RT_DEBUG_SUNSHAFT_VIS) && g_sh.tex.r12;   // debug views 23 / 30 / 31 read u23
                if (shaftView) b.T(g_sh.tex.r12.Get(), kCOM, kUAV);
                b.Flush(cl);
                Run(cl, CompositeKernel(g_directRan[slot], p.gpu.mode.y, FrameExtBit(slot, RT_EXT_SUNPBR)), g_r.w, g_r.h,   // + sunPbr
                    g_directRan[slot] && g_emitRan[slot] ? 4u /*RT_DPASS_EMIT*/ : 0u);   // light-shadow code only when list B wrote the deficit (+ the glow light); 1.4: CompositeKernel
                b.T(S(RT_SHARED_COLOR), kUAV, kCOM);
                if (shaftView) b.T(g_sh.tex.r12.Get(), kUAV, kCOM);
                SharedInputs(b, false);
                b.Flush(cl);
                Stamp(cl, slot, RT_STAGE_COMPOSITE, true);
                Resolve(cl, slot, RT_STAGE_COMPOSITE, RT_STAGE_COMPOSITE);
                if (capC) { CapTimer ct(slot); CapRecordCAfter(cl, slot, Live()); }    // out.final
                s.ranStages |= 1u << RT_STAGE_COMPOSITE;
                }
                if (merge) {   // shafts-merge: texture 8 = the game's volume buffer + this frame's shafts (none: the game's alone)
                    const uint32_t down = ShaftDown(p);
                    const bool ours = (s.ranStages & (1u << RT_STAGE_TRACE_SHAFTS)) != 0u;
                    b.T(g_sh.tex.r12.Get(), kCOM, kUAV);
                    b.T(g_sh.game.r12.Get(), kCOM, kUAV);
                    b.Flush(cl);
                    const uint32_t pass[4] = { 9u /*RT_PASS_SHAFTS*/, 0u, ours ? 1u : 0u, 0u };
                    cl->SetComputeRoot32BitConstants(RP_PASS_CONSTANTS, 4, pass, 0);
                    cl->SetPipelineState(g_p.pso[K_SHAFT_MERGE].Get());
                    cl->Dispatch((g_r.w / down + 7) / 8, (g_r.h / down + 7) / 8, 1);
                    b.T(g_sh.tex.r12.Get(), kUAV, kCOM);
                    b.T(g_sh.game.r12.Get(), kUAV, kCOM);
                    b.Flush(cl);
                    ++g_sh.winMerged;
                }
                uint64_t s3 = SubmitList(2);
                if (s3) {                             // never queue a D3D11 wait after a failed submit
                    s.lists |= 4; s.done = s3;
                    if (capC) CapListsDone(slot, 4, s3);
                    Wait11(s3); g_d11Waited = s3;
                    if (nativeColor) c11->CopyResource((ID3D11Resource*)p.texColor, g_r.shared[RT_SHARED_COLOR].t11.Get());
                }
            }
        }
        TlMark(TLM_E3_END);
        D11TimerEnd(slot, RT_STAGE_D3D11_WAIT_END);
        if (CapHot()) CapFrameEnd(slot, g_lastD12);
    }
    std::lock_guard<std::timed_mutex> lk(g_statsMu);
    ++v.st.framesRendered;
    v.st.renderThreadMs = (float)QpcMs(s.cpuTicks);
}

// area-light shadows E4 = RT_EVENT_AREA_APPLY (C#: the first buffer at BeforeForwardAlpha, after every game area-light buffer): colour in,
// list D (CSAreaApply: colour = max(colour - f x sum(w B), 0) and debug views 24 / 28 / 29), D3D11 waits for it, colour out.
// Only for a slot whose list B ran the area pass this frame; anything else returns at once (the colour stays the game's).
void FrameAreaApply(int slot)
{
    slot &= RT_RING - 1;
    View& v = Enter(RT_VIEW_MAIN);
    if (!g_p.ok || !g_r.ok || !g_area.ran[slot] || !g_area.t[AR_SUMB] || !g_p.pso[K_AREA_APPLY]) return;
    g_area.ran[slot] = false;                         // once per frame
    Slot& s = v.slot[slot];
    const LONGLONG t0 = Qpc();
    const RtFrameParams& p = FrameSlot(slot);
    ID3D11DeviceContext4* c11 = G().ctx11.Get();
    const bool nativeColor = p.texColor && CheckInput(RT_SHARED_COLOR, p.texColor);
    SyncD11ToD12();                                   // the fence-order rule (normally already waited at E3)
    if (nativeColor) c11->CopyResource(g_r.shared[RT_SHARED_COLOR].t11.Get(), (ID3D11Resource*)p.texColor);
    const uint64_t v11 = Signal11();
    Wait12(v11);
    if (!BeginList(3, slot)) return;
    ID3D12GraphicsCommandList* cl = v.list[3].Get();
    Barriers b;
    Bind(cl, slot);
    if (g_area.queries) cl->EndQuery(g_area.queries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, (UINT)slot * 2u);
    b.T(S(RT_SHARED_COLOR), kCOM, kUAV);
    b.Flush(cl);
    Run(cl, K_AREA_APPLY, g_r.w, g_r.h);
    b.T(S(RT_SHARED_COLOR), kUAV, kCOM);
    b.Flush(cl);
    if (g_area.queries) {
        cl->EndQuery(g_area.queries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, (UINT)slot * 2u + 1u);
        cl->ResolveQueryData(g_area.queries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, (UINT)slot * 2u, 2u, g_area.readback.Get(), (UINT64)slot * 16u);
    }
    const uint64_t sD = SubmitList(3);
    if (sD) {                                         // never queue a D3D11 wait after a failed submit
        s.done = sD;
        Wait11(sD); g_d11Waited = sD;
        if (nativeColor) c11->CopyResource((ID3D11Resource*)p.texColor, g_r.shared[RT_SHARED_COLOR].t11.Get());
        g_area.applied[slot] = g_area.queries != nullptr;
    }
    ++g_area.winApplied;
    g_area.winApplyCpuMs += QpcMs(Qpc() - t0);
}

} // namespace rt

// =================================================================================================================
// Further views (the scope view, RT_VIEW_SCOPE): ring, prewarm, VIEW_BEGIN / VIEW_SUN_WAIT / VIEW_END.
// A view reuses the scene (TLAS as the main view left it), the main view's light rows (read only) and the PSOs; it owns its
// resources, ring slots, lists, constants, queries, denoiser contexts and statistics. It never updates the scene, never writes
// light rows and never runs reflections, light / area shadows, shafts, the light grid, ray statistics or capture.
namespace {
std::mutex    g_vRingMu;
RtFrameParams g_vRing[RT_VIEW_COUNT][RT_RING];      // RtViewSubmit (main thread) under g_vRingMu
uint32_t      g_vSeq[RT_VIEW_COUNT][RT_RING] = {}, g_vUsed[RT_VIEW_COUNT][RT_RING] = {};
float         g_vNewestScale[RT_VIEW_COUNT] = {};    // gpu.dyn.w of the newest submit (0 = none)
RtFrameParams g_vFrame[RT_VIEW_COUNT][RT_RING];     // render thread: the masked params of the slot's current use

bool FurtherView(int view) { return view > RT_VIEW_MAIN && view < RT_VIEW_COUNT; }
float GiScaleOf(float s) { return (std::isfinite(s) && s >= 0.1875f && s <= 1.0f) ? s : 0.25f; }
void GiSizeOf(uint32_t w, uint32_t h, float s, uint32_t& gw, uint32_t& gh)
{
    if (!DnScaleLoFor(w, h, 0u, s, gw, gh)) { gw = w; gh = h; }   // >= 0.99 or a tiny view: GI at the view size
}

// What native forces for a further view (ToastRT.h scope block): no scene update, reflections, RR debug / validation or
// checkerboard; no main-only rows or words; light rows of the named main slot, read only, at most 8.
// RT_FF_CHECKERBOARD means "checkerboard sun" in a further view (its GI is never checkerboarded): kept only with the sun on and
// the denoiser running (the noisy sun readers use the full layout); native then sets RT_CF_CHECKERBOARD in the view-size constants.
void ViewMask(const RtFrameParams& in, RtFrameParams& p)
{
    p = in;
    p.flags &= ~(uint32_t)(RT_FF_DYNAMIC | RT_FF_REFL | RT_FF_RR_DEBUG | RT_FF_RR_VALIDATION);
    if (!(p.flags & RT_FF_SUN) || (p.flags & RT_FF_NO_DENOISER)) p.flags &= ~(uint32_t)RT_FF_CHECKERBOARD;
    RtFrameConstants& g = p.gpu;
    g.mode.x = (g.mode.x & ~(uint32_t)(RT_CF_CHECKERBOARD | RT_CF_REFL)) | RT_CF_VIEW_SCOPE;
    if (p.flags & RT_FF_CHECKERBOARD) { g.mode.x |= RT_CF_CHECKERBOARD; g.mode.z &= 1u; }
    const uint32_t dv = g.mode.y;
    if (!((dv >= 1u && dv <= 10u) || dv == 12u || dv == 13u)) g.mode.y = 0u;   // other debug views: the normal picture
    g.reserved0.y = g.reserved0.z = g.reserved0.w = 0u;
    g.lights.w = 0u;
    g.knobs.w &= 0xFFFu;
    g.ray.z &= 0xFFFFu;
    g.size.z = p.width;                                // GI trace width: the GI is never checkerboarded
    const uint32_t z = g.lights.z;
    if ((p.flags & RT_FF_LIGHTS) && z % RT_MAX_LIGHTS == 0u && z / RT_MAX_LIGHTS < (uint32_t)RT_RING)
        g.lights.x = std::min(std::min(g.lights.x, 8u), LightsRows((int)(z / RT_MAX_LIGHTS)));
    else { g.lights.x = 0u; g.lights.z = 0u; }
}

void ViewResidency(View& v)
{
    if (ResidencyDisabled()) return;
    ID3D12Pageable* objs[P_COUNT + RT_SHARED_COUNT];
    UINT n = 0;
    for (auto& t : v.r.priv) if (t) objs[n++] = t.Get();
    for (auto& t : v.r.shared) if (t.r12) objs[n++] = t.r12.Get();
    SetMaxResidency(objs, n);
}

// Releases a further view's resources and contexts (the main view untouched). Render thread; Cur() == v.
void ViewReleaseRes(View& v)
{
    if (G().queue && Healthy()) QuiesceGpu();
    g_d11Waited = g_lastD12;
    DenoiserReleaseView(v.id);
    DnScaleRelease(v.id);
    ReleasePrivate();
    if (v.r.sharedBytes || v.r.shared[0].r12) ReleaseSet(v.r.shared, v.r.sharedBytes);
    ReleaseSet(v.retired, v.retiredBytes);
    v.retireCountdown = 0;
    { std::lock_guard<std::mutex> lk(g_sharedMu); for (auto& p : v.sharedPtr) p = nullptr; }
    const bool had = v.r.ok;
    v.r = Resources();
    v.giW = v.giH = 0; v.giScale = 0.0f;
    v.generation.fetch_add(1);
    for (auto& s : v.slot) { s.begun = false; s.readPending = false; s.statsCopied = 0; }
    for (auto& c : v.in) c = InputCache();
    if (g_p.ok) WriteViewDescriptors(v);
    if (had) Log("scope: view %d released (scope textures now %.1f MB, scope RR %.1f MB)", v.id, TrackedMB("scope"), DenoiserViewMB(v.id));
}

// (Re)creates a further view for w x h, flags (SUN / GI) and GI scale. Returns 1 = re-created at a new size (the caller skips
// this frame), 0 = ready, -1 = failed (the view is off).
int ViewEnsure(View& v, uint32_t w, uint32_t h, uint32_t ff, float scale, const char* from)
{
    if (v.status >= RT_STATUS_FATAL_FIRST) return -1;
    if (w == 0 || h == 0 || w > 8192 || h > 8192) { ViewFail(v, RT_STATUS_BAD_PARAMS, "size %ux%u", w, h); return -1; }
    const uint32_t ctx = ff & (RT_FF_SUN | RT_FF_GI | RT_FF_CHECKERBOARD);   // checkerboard: the sun's (context SB)
    uint32_t gw, gh;
    GiSizeOf(w, h, scale, gw, gh);
    const bool sizeChanged = !v.r.ok || w != v.r.w || h != v.r.h || gw != v.giW || gh != v.giH;
    if (!sizeChanged && ctx == v.r.ctx) return 0;
    if (!sizeChanged) {                                // SUN / GI only switch contexts (no QuiesceGpu, nothing re-created)
        if (!DenoiserEnsure(w, h, ff, v.id)) { ViewFail(v, RT_STATUS_CONTEXT_FAILED, "denoiser contexts at %ux%u", w, h); return -1; }
        v.r.ctx = ctx;
        Log("scope: view %d sun / GI / checkerboard sun switched (flags 0x%x) from %s", v.id, ctx, from);
        return 0;
    }
    Log("scope: view %d (re)creating for %ux%u, GI %ux%u (scale %.3f), flags 0x%x from %s, t+%.1f s after INIT", v.id, w, h, gw, gh,
        (double)scale, ff, from, SinceInitS());
    if (!QuiesceGpu()) return -1;
    g_d11Waited = g_lastD12;                           // CPU-idle: everything signalled so far is complete
    for (auto& s : v.slot) { s.begun = false; s.readPending = false; s.statsCopied = 0; }
    const bool resize = !v.r.ok || w != v.r.w || h != v.r.h;
    v.giW = gw; v.giH = gh; v.giScale = scale;
    if (!CreateResources(w, h, ctx, resize)) { if (v.status < RT_STATUS_FATAL_FIRST) ViewFail(v, RT_STATUS_OUT_OF_MEMORY, "resources"); return -1; }
    for (auto& c : v.in) c = InputCache();
    {   // guides + raw inputs at the GI size (released when the GI is traced at the view size)
        DnSources src = { P(P_LINDEPTH), P(P_MOTION), P(P_NORMALS), P(P_DIFFALB), P(P_SPECALB), nullptr, nullptr, nullptr };
        src.rawDepth = S(RT_SHARED_DEPTH); src.rawGb2 = S(RT_SHARED_GBUFFER2); src.rawIndoor = S(RT_SHARED_INDOOR);
        DnScaleEnsure(w, h, 0u, scale, src, v.id);
        if (!DnScaleDepthMaskBind(v.id, S(RT_SHARED_DEPTH), w, h)) Log("scope: view %d depth mask unavailable: pixels outside the lens are traced", v.id);
        uint32_t wl, hl;
        if (gw < w && (!DnScaleActive(wl, hl, v.id) || wl != gw || hl != gh || !DnScaleRawReady(v.id))) {
            ViewFail(v, RT_STATUS_OUT_OF_MEMORY, "GI set %ux%u", gw, gh); return -1;
        }
        WriteViewDescriptors(v);
    }
    if (!DenoiserEnsure(w, h, ff, v.id)) { ViewFail(v, RT_STATUS_CONTEXT_FAILED, "denoiser contexts at %ux%u", w, h); return -1; }
    ViewResidency(v);
    UpdateReservation("scope view");
    Log("scope: view %d prepared %ux%u, GI %ux%u: textures %.1f MB, RR %.1f MB, generation %d", v.id, w, h, gw, gh,
        TrackedMB("scope"), DenoiserViewMB(v.id), (int)v.generation.load());
    return resize ? 1 : 0;
}

// List B of a further view: (GI below the view size) guides + raw inputs at the GI size, GI trace (no-lamp / few-lamp
// kernels only), RR SA.
void RecordViewB(int slot, const RtFrameParams& p, bool scene)
{
    View& v = Cur();
    ID3D12GraphicsCommandList* cl = v.list[1].Get();
    Slot& s = v.slot[slot];
    const bool gi = (p.flags & RT_FF_GI) != 0 && scene, noDen = (p.flags & RT_FF_NO_DENOISER) != 0;
    uint32_t wl = 0, hl = 0;
    const bool lo = DnScaleActive(wl, hl, v.id) && DnScaleRawReady(v.id) && wl == v.giW && hl == v.giH;
    Barriers b;
    Bind(cl, slot);
    Stamp(cl, slot, RT_STAGE_TRACE_GI, false);
    SharedInputs(b, true);
    b.Flush(cl);
    if (gi && lo) {                                    // guides from list A's prepare output, raw trace inputs from the shared set
        DnScaleRecord(cl, false, -1, v.id);
        DnScaleRawRecord(cl, v.id);
    }
    b.T(P(P_GI_NOISY), kNPSR, kUAV); b.T(P(P_AO_NOISY), kNPSR, kUAV);
    b.Flush(cl);
    const uint32_t nLights = (p.gpu.mode.x & RT_CF_LAMPS) != 0u ? p.gpu.lights.x : 0u;   // <= 8 (ViewMask)
    const bool mb = RT_GI_BOUNCES(p.gpu.knobs.w) >= 2u;
    const int giK = GiOneRay(nLights == 0u ? (mb ? K_TRACE_GI_NL_MB : K_TRACE_GI_NL) : (mb ? K_TRACE_GI_FEW_MB : K_TRACE_GI_FEW),
                             p.gpu.knobs.x);   // 1.4: one-GI-ray twin

    if (gi) {
        if (lo) {                                      // the low-resolution tables and the GI-size constants
            ID3D12DescriptorHeap* heaps[] = { g_p.heap.Get() };
            cl->SetDescriptorHeaps(1, heaps);
            cl->SetComputeRootSignature(g_p.rs.Get());
            cl->SetComputeRootConstantBufferView(RP_FRAME_CBV, g_p.upload->GetGPUVirtualAddress() + (UINT64)(CbIndex(v, slot) + 1u) * kCbStride);
            cl->SetComputeRootShaderResourceView(RP_TLAS, SceneTlas());
            cl->SetComputeRootDescriptorTable(RP_SRV_TABLE, Gpu(v.heapBase + kViewLowSrv));
            cl->SetComputeRootDescriptorTable(RP_UAV_TABLE, Gpu(v.heapBase + kViewLowUav));
            cl->SetComputeRootDescriptorTable(RP_SCENE_TABLE, Gpu(v.heapBase + kHeapScene + kSceneSrvCount * (UINT)slot));
        }
        Run(cl, giK, lo ? wl : v.r.w, lo ? hl : v.r.h);
        s.ranStages |= 1u << RT_STAGE_TRACE_GI;
        if (lo) Bind(cl, slot);
    } else { Clear(cl, P_GI_NOISY); Clear(cl, P_AO_NOISY); }
    b.T(P(P_GI_NOISY), kUAV, kNPSR); b.T(P(P_AO_NOISY), kUAV, kNPSR);
    b.T(P(P_GI_DEN), kNPSR, kUAV);   b.T(P(P_AO_DEN), kNPSR, kUAV);
    b.Flush(cl);
    Stamp(cl, slot, RT_STAGE_TRACE_GI, true);

    Stamp(cl, slot, RT_STAGE_RR_GI, false);
    bool didGi = false;
    if (gi && !noDen) { DenoiserDispatchGi(cl, Io(), p, &didGi, v.id); Bind(cl, slot); }
    if (didGi) s.ranStages |= 1u << RT_STAGE_RR_GI;
    else { Clear(cl, P_GI_DEN); Clear(cl, P_AO_DEN); }
    b.T(P(P_GI_DEN), kUAV, kNPSR); b.T(P(P_AO_DEN), kUAV, kNPSR);
    b.Flush(cl);
    Stamp(cl, slot, RT_STAGE_RR_GI, true);
    SharedInputs(b, false);
    b.Flush(cl);
    Resolve(cl, slot, RT_STAGE_TRACE_GI, RT_STAGE_RR_GI);
}

// The 10 s perf line of a further view (only while it renders).
void ViewDiagnostics(View& v)
{
    const LONGLONG now = Qpc();
    if (!v.diagLast) { v.diagLast = now; return; }
    const double ms = QpcMs(now - v.diagLast);
    if (ms < kDiagPeriodMs) return;
    v.diagLast = now;
    static const int kSt[] = { RT_STAGE_PREPARE, RT_STAGE_TRACE_SUN, RT_STAGE_RR_SUN, RT_STAGE_SUN_APPLY, RT_STAGE_TRACE_GI, RT_STAGE_RR_GI,
                               RT_STAGE_COMPOSITE, RT_STAGE_D3D12_TOTAL, RT_STAGE_D3D11_COPY_IN, RT_STAGE_D3D11_WAIT_SUN, RT_STAGE_D3D11_WAIT_END };
    static const char* kNm[] = { "prepare", "sun trace", "RR sun", "sun apply", "GI trace", "RR GI", "composite", "D3D12 total",
                                 "D3D11 copy-in", "D3D11 wait sun", "D3D11 wait end" };
    char line[700]; size_t at = 0; line[0] = 0;
    uint32_t frames;
    {
        std::lock_guard<std::timed_mutex> lk(g_statsMu);
        StageStats& t = v.st;
        frames = t.winN[RT_STAGE_PREPARE];
        for (int i = 0; i < (int)(sizeof(kSt) / sizeof(kSt[0])) && at + 48 < sizeof(line); ++i) {
            const int k = kSt[i];
            if (t.winN[k]) at += (size_t)snprintf(line + at, sizeof(line) - at, "%s%s %.3f/%.3f", at ? ", " : "", kNm[i], t.winSum[k] / t.winN[k], (double)t.winMax[k]);
            else at += (size_t)snprintf(line + at, sizeof(line) - at, "%s%s -", at ? ", " : "", kNm[i]);
        }
        for (int k = 0; k < RT_STAGE_COUNT; ++k) { t.winSum[k] = 0; t.winMax[k] = 0; t.winN[k] = 0; }
    }
    Log("scope: perf (%.1f s, %u frames, %ux%u, GI %ux%u): GPU ms mean/max %s; scope textures %.0f MB, scope RR %.0f MB", ms / 1000.0,
        frames, v.r.w, v.r.h, v.giW, v.giH, line, TrackedMB("scope"), DenoiserViewMB(v.id));
}
} // namespace

namespace rt {

void FrameViewPrewarm(int view)
{
    if (!FurtherView(view) || !g_p.ok) return;
    View& v = Enter(view);
    uint32_t w, h, ff;
    { std::lock_guard<std::mutex> lk(g_prewarmMu); w = v.prewarmW; h = v.prewarmH; ff = v.prewarmFlags; }
    v.status = RT_STATUS_OK;                           // a prewarm request retries a view that failed
    if (!w || !h) { ViewReleaseRes(v); return; }
    RtFrameParams tmp = {};
    tmp.flags = ff; tmp.width = w; tmp.height = h;
    RtFrameParams p; ViewMask(tmp, p);
    float sc;
    { std::lock_guard<std::mutex> lk(g_vRingMu); sc = GiScaleOf(g_vNewestScale[view]); }
    ViewEnsure(v, w, h, p.flags, sc, "VIEW_PREWARM");
    LogVram("after the scope view prewarm");
}

void FrameViewBegin(int view, int slot)
{
    if (!FurtherView(view)) return;
    slot &= RT_RING - 1;
    View& v = Enter(view);
    Slot& s = v.slot[slot];
    s.cpuTicks = 0;
    EventTimer et(slot);
    if (!g_p.ok || v.status >= RT_STATUS_FATAL_FIRST) return;
    RtFrameParams in;
    {
        std::lock_guard<std::mutex> lk(g_vRingMu);
        if (g_vSeq[view][slot] == g_vUsed[view][slot]) return;   // no RtViewSubmit since this slot's last use
        in = g_vRing[view][slot];
        g_vUsed[view][slot] = g_vSeq[view][slot];
    }
    RtFrameParams& p = g_vFrame[view][slot];
    ViewMask(in, p);
    if (!p.width || !p.height || !p.texDepth) return;
    if (DenoiserLost(p.flags, view)) {               // noisy signals: the full sun layout (no checkerboard sun)
        p.flags |= RT_FF_NO_DENOISER; p.gpu.mode.x |= RT_CF_NO_DENOISER;
        p.flags &= ~(uint32_t)RT_FF_CHECKERBOARD; p.gpu.mode.x &= ~(uint32_t)RT_CF_CHECKERBOARD;
    }
    RetireTick();
    for (auto& o : v.slot) o.begun = false;
    const int e = ViewEnsure(v, p.width, p.height, p.flags, GiScaleOf(p.gpu.dyn.w), "VIEW_BEGIN");
    if (e != 0) return;                                // failed, or re-created at a new size (C# re-wraps the new set)
    if (s.done && !WaitCpu(s.done, kSlotWaitMs)) return;
    float rrSun, rrGi;
    ReadSlotTimings(slot, rrSun, rrGi);
    DenoiserObserve(p.flags, rrSun, rrGi, view);
    if (!Healthy()) return;
    for (int l = 0; l < 3; ++l) if (FAILED(s.alloc[l]->Reset())) { Fail(RT_STATUS_DISPATCH_FAILED, "scope: allocator Reset failed"); return; }
    s.ranStages = 0; s.lists = 0; s.sunWaited = false; s.s1 = 0; s.sLast = 0;

    // Constants: the view size, and (GI below the view size) a copy at the GI size for the GI trace.
    uint8_t* cb0 = g_p.uploadPtr + (size_t)CbIndex(v, slot) * kCbStride;
    memset(cb0, 0, kCbStride);                         // no reflection / specular-occlusion constants (bytes 880..)
    memcpy(cb0, &p.gpu, sizeof(RtFrameConstants));
    reinterpret_cast<RtFrameConstants*>(cb0)->mode.x |= NativeModeBitsImpl();
    {   // 1.4: view 1 gets the cloud rows and CLOUD bits of the newest main-view block only, else 0
        RtFrameExt e = {};
        if (CloudOk() && (g_extNewest.extFlags.x & RT_EXT_VIEW1_MASK)) {
            e.cloud = g_extNewest.cloud; e.cloudU = g_extNewest.cloudU; e.cloudV = g_extNewest.cloudV;
            e.extFlags.x = g_extNewest.extFlags.x & RT_EXT_VIEW1_MASK;
        }
        if (SceneShadowOnlyInstances()) e.extFlags.x |= 0x40u | (SceneShadowOnlyMask() << 24);   // RT_EXT_SHADOW_ONLY (0x40) in view 1 too (same TLAS); + masks
        memcpy(cb0 + RT_FRAME_EXT_CB_OFFSET, &e, sizeof(e));
    }
    uint8_t* cb1 = cb0 + kCbStride;
    memcpy(cb1, cb0, kCbStride);
    RtFrameConstants& lc = *reinterpret_cast<RtFrameConstants*>(cb1);
    lc.size.x = v.giW; lc.size.y = v.giH; lc.size.z = v.giW;
    lc.mode.x &= ~(uint32_t)RT_CF_CHECKERBOARD;        // the GI trace is never checkerboarded (the bit is the sun's here)
    SceneWriteDescriptors(Cpu(v.heapBase + kHeapScene + kSceneSrvCount * (UINT)slot), g_p.inc);
    const bool scene = SceneReady() && SceneTlas() != 0;

    if (!CheckInput(RT_SHARED_DEPTH, p.texDepth)) return;
    ID3D11DeviceContext4* c11 = G().ctx11.Get();
    TlMark(kTlMarkScopeFirst + 0);
    D11TimerBegin(slot, D11Stage(RT_STAGE_D3D11_COPY_IN));
    c11->CopyResource(v.r.shared[RT_SHARED_DEPTH].t11.Get(), (ID3D11Resource*)p.texDepth);
    void* const gb[3] = { p.texGBuffer0, p.texGBuffer1, p.texGBuffer2 };
    for (int i = 0; i < 3; ++i)
        if (gb[i] && CheckInput(RT_SHARED_GBUFFER0 + i, gb[i]))
            c11->CopyResource(v.r.shared[RT_SHARED_GBUFFER0 + i].t11.Get(), (ID3D11Resource*)gb[i]);
    D11TimerEnd(slot, D11Stage(RT_STAGE_D3D11_COPY_IN));
    SyncD11ToD12();
    const uint64_t v0 = Signal11();
    Wait12(v0);

    if (!BeginList(0, slot)) return;
    RecordA(slot, p, scene);
    const uint64_t s1 = SubmitList(0);
    if (!s1) return;
    s.lists |= 1; s.s1 = s1; s.sLast = s1; s.done = s1;
    s.readPending = true; s.begun = true;
    if (p.flags & RT_FF_GI) {
        if (!BeginList(1, slot)) return;
        RecordViewB(slot, p, scene);
        const uint64_t s2 = SubmitList(1);
        if (!s2) { s.begun = false; return; }
        s.lists |= 2; s.sLast = s2; s.done = s2;
    }
    if (p.gpu.lights.x) g_lightReaders[p.gpu.lights.z / RT_MAX_LIGHTS] = s.done;   // the main view rewrites those rows only after this
    TlMark(kTlMarkScopeFirst + 1);
    { std::lock_guard<std::timed_mutex> lk(g_statsMu); v.st.lastFrameIndex = p.gpu.size.w; }
    ViewDiagnostics(v);
}

void FrameViewSunWait(int view, int slot)
{
    if (!FurtherView(view)) return;
    slot &= RT_RING - 1;
    View& v = Enter(view);
    EventTimer et(slot);
    Slot& s = v.slot[slot];
    if (!s.begun || !s.s1 || s.sunWaited) return;
    D11TimerBegin(slot, D11Stage(RT_STAGE_D3D11_WAIT_SUN));
    if (s.s1 > g_d11Waited) { Wait11(s.s1); g_d11Waited = s.s1; }
    D11TimerEnd(slot, D11Stage(RT_STAGE_D3D11_WAIT_SUN));
    s.sunWaited = true;
}

void FrameViewEnd(int view, int slot)
{
    if (!FurtherView(view)) return;
    slot &= RT_RING - 1;
    View& v = Enter(view);
    Slot& s = v.slot[slot];
    {
        EventTimer et(slot);
        if (!s.begun) return;
        s.begun = false;
        const RtFrameParams& p = g_vFrame[view][slot];
        ID3D11DeviceContext4* c11 = G().ctx11.Get();
        TlMark(kTlMarkScopeFirst + 2);
        D11TimerBegin(slot, D11Stage(RT_STAGE_D3D11_WAIT_END));
        SyncD11ToD12();
        if ((p.flags & RT_FF_INDOOR) && p.texIndoor && CheckInput(RT_SHARED_INDOOR, p.texIndoor))
            c11->CopyResource(v.r.shared[RT_SHARED_INDOOR].t11.Get(), (ID3D11Resource*)p.texIndoor);
        if ((p.flags & RT_FF_GI) || p.gpu.mode.y != 0u) {   // sun only: the sun is applied through the mask (list A), no list C
            const bool nativeColor = p.texColor && CheckInput(RT_SHARED_COLOR, p.texColor);
            if (nativeColor) c11->CopyResource(v.r.shared[RT_SHARED_COLOR].t11.Get(), (ID3D11Resource*)p.texColor);
            const uint64_t v1 = Signal11();
            Wait12(v1);
            if (BeginList(2, slot)) {
                ID3D12GraphicsCommandList* cl = v.list[2].Get();
                Barriers b;
                Bind(cl, slot);
                Stamp(cl, slot, RT_STAGE_COMPOSITE, false);
                SharedInputs(b, true);
                b.T(S(RT_SHARED_COLOR), kCOM, kUAV);
                b.Flush(cl);
                Run(cl, CompositeKernel(false, p.gpu.mode.y), v.r.w, v.r.h);   // 1.4
                b.T(S(RT_SHARED_COLOR), kUAV, kCOM);
                SharedInputs(b, false);
                b.Flush(cl);
                Stamp(cl, slot, RT_STAGE_COMPOSITE, true);
                Resolve(cl, slot, RT_STAGE_COMPOSITE, RT_STAGE_COMPOSITE);
                s.ranStages |= 1u << RT_STAGE_COMPOSITE;
                const uint64_t s3 = SubmitList(2);
                if (s3) {
                    s.lists |= 4; s.done = s3;
                    Wait11(s3); g_d11Waited = s3;
                    if (nativeColor) c11->CopyResource((ID3D11Resource*)p.texColor, v.r.shared[RT_SHARED_COLOR].t11.Get());
                }
            }
        }
        D11TimerEnd(slot, D11Stage(RT_STAGE_D3D11_WAIT_END));
        TlMark(kTlMarkScopeFirst + 3);
    }
    std::lock_guard<std::timed_mutex> lk(g_statsMu);
    ++v.st.framesRendered;
    v.st.renderThreadMs = (float)QpcMs(s.cpuTicks);
}

void FrameRelease()
{
    View& v = Enter(RT_VIEW_MAIN);
    if (g_stg.step != ST_IDLE) { Log("frame: staged rebuild for %ux%u dropped by the release", g_stg.w, g_stg.h); g_stg = Stage(); }
    // The RELEASE_SCENE handler already called QuiesceGpu; repeat it cheaply in case of another caller.
    if (CapHot()) CapAbort("frame resources released", g_lastD12);
    if (G().queue && Healthy()) QuiesceGpu();
    ReleasePrivate();
    DirectRelease();
    for (bool& d : g_directRan) d = false;
    AreaRelease();                                   // area-light shadows
    for (bool& d : g_area.ran) d = false;
    DnScaleRelease();                                // reduced-resolution RR inputs
    if (g_r.sharedBytes || g_r.shared[0].r12) ReleaseSet(g_r.shared, g_r.sharedBytes);
    ReleaseSet(v.retired, v.retiredBytes);
    ShaftsReleaseTex(true); ShaftsReleaseTex(false); ShaftsRelease(); SunRelease();   // light shafts, sun shafts
    OptReleaseAll(true);                             // 1.4: cloud cookie, skin motion (SkinMotionPrewarm(0, 0)), stencil
    for (auto& e : g_extSnap) e = RtFrameExt();
    for (auto& t : g_extTailSnap) t = RtUInt4{};
    g_extNewest = RtFrameExt();
    v.retireCountdown = 0;
    { std::lock_guard<std::mutex> lk(g_sharedMu); for (auto& p : v.sharedPtr) p = nullptr; g_shaftsPtr = nullptr; }
    v.generation.fetch_add(1);                       // C# drops its externals (RtGetSharedTexture now returns NULL)
    g_r = Resources();
    for (auto& s : v.slot) { s.begun = false; s.readPending = false; s.statsCopied = 0; }
    for (bool& h : g_rays.haveLast) h = false;
    for (auto& c : v.in) c = InputCache();
    ReflRelease();                                   // the game's cubemap of the next raid is another texture
    for (bool& r : g_reflOn) r = false;
    if (g_p.ok) WriteFrameDescriptors();
    Log("frame: resources released (frame group now %.1f MB)", TrackedMB("frame"));
    for (int i = 1; i < RT_VIEW_COUNT; ++i) { ViewReleaseRes(Enter(i)); g_view[i].status = RT_STATUS_OK; }   // every view goes at SHUTDOWN
    for (uint64_t& r : g_lightReaders) r = 0;
    Enter(RT_VIEW_MAIN);
}

void FramePipelinesRelease()
{
    TlShutdown();                                    // a running timeline recording stops (device about to go)
    FrameRelease();
    g_aq.q.Reset(); g_aq.dev = nullptr; g_aq.waited = 0;   // async-lists queue before the device
    CapShutdown();                                   // frame capture worker joined before the device goes
    if (!g_pressure.empty()) { Log("debug-vram-pressure.txt: TEST pressure freed (%zu buffers)", g_pressure.size()); g_pressure.clear(); }
    if (g_reservedMB > 0 && G().adapter) { G().adapter->SetVideoMemoryReservation(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, 0); g_reservedMB = 0; }
    if (g_p.bytes) TrackMemory("frame", -g_p.bytes);
    LightsRelease();
    DynamicRelease();
    SkinRelease();                                   // skinned characters: meshes, slots, PSOs (GPU idle at SHUTDOWN)
    DnScaleShutdown();                               // its PSO / root signature / heap before the device
    g_area = AreaRes();                              // tables + list D timestamps
    g_cookie = CookieRes();                          // the spot cookie texture (the host's data stays for the next device)
    for (View& v : g_view) {                         // allocators and lists of every view
        for (auto& s : v.slot) s = Slot();
        for (auto& l : v.list) l.Reset();
    }
    g_p = Pipelines();
}

const RtFrameExt& FrameExtOf(int slot) { return g_extSnap[slot & (RT_RING - 1)]; }
ID3D12Resource* FrameSkinMotionShared() { return g_opt.cur[O_SKINMOT].r12.Get(); }

// RT_EVENT_CLOUD_PREWARM (1.4 "cloud-shadows"): RT_SHARED_CLOUD at the side RtSetCloudCookie stored (0 = release). The old texture
// is retired (C# may still wrap it), t25 is rewritten in every table after a QuiesceGpu, and the generation moves (C# re-wraps).
void FrameCloudPrewarm()
{
    Enter(RT_VIEW_MAIN);
    if (!g_p.ok) { Log("cloud: RT_EVENT_CLOUD_PREWARM before the pipelines: ignored"); return; }
    int32_t n; uint32_t f;
    { std::lock_guard<std::mutex> lk(g_cloudMu); n = g_cloudReqSize; f = g_cloudReqFmt; }
    if ((uint32_t)n == g_opt.cloudSize && (n == 0) == !CloudOk()) return;   // unchanged
    if (!QuiesceGpu()) return;
    g_d11Waited = g_lastD12;
    OptRetire(O_CLOUD);
    g_opt.cloudSize = 0;
    if (n > 0 && f == RT_CLOUD_FMT_R8 && OptCreate(O_CLOUD, (uint32_t)n, (uint32_t)n)) g_opt.cloudSize = (uint32_t)n;
    CloudWriteSrvAll();
    Main().generation.fetch_add(1);
    Log("cloud: cookie texture %s (%dx%d R8), generation %d", g_opt.cloudSize ? "created" : "released", n, n, (int)Main().generation.load());
}

void FrameFillStats(RtStats& s)
{
    std::unique_lock<std::timed_mutex> lk(g_statsMu, std::defer_lock);
    if (!lk.try_lock_for(std::chrono::milliseconds(20))) return;   // render thread busy (or faulted holding it): skip one poll
    const StageStats& t = Main().st;
    for (int i = 0; i < RT_STAGE_COUNT; ++i) {
        s.gpuMs[i] = g_statsInit ? t.lastMs[i] : -1.0f;
        float sum = 0; int n = g_statsInit ? t.histN[i] : 0, valid = 0;
        for (int k = 0; k < n; ++k) if (t.hist[i][k] >= 0.0f) { sum += t.hist[i][k]; ++valid; }
        s.gpuMsAvg[i] = valid ? sum / (float)valid : -1.0f;   // frames the stage ran, within the last 60 frames
    }
    s.framesRendered = t.framesRendered;
    s.lastFrameIndex = t.lastFrameIndex;
    s.renderThreadMs = t.renderThreadMs;
    s.texturesMB = TrackedMB("frame");
    s.width = g_r.w; s.height = g_r.h;               // plain reads of two uint32 (render thread writes rarely)
}

} // namespace rt

// =================================================================================================================
// Main-thread exports (never touch D3D)
extern "C" {

RT_API int32_t RtPrewarm(int32_t width, int32_t height, uint32_t frameFlags)
{
    if (width <= 0 || height <= 0 || width > 16384 || height > 16384) return RT_STATUS_BAD_PARAMS;
    std::lock_guard<std::mutex> lk(g_prewarmMu);
    View& v = Main();
    v.prewarmW = (uint32_t)width; v.prewarmH = (uint32_t)height;
    v.prewarmFlags = frameFlags & ~(kPrewarmDnGiven | kPrewarmDnMask | kPrewarmStaged);   // 1.4 (was: = frameFlags); + bit 30
    v.prewarmStaged = (frameFlags & kPrewarmStaged) != 0;                                   // 1.4
    g_prewarmDn = (frameFlags & kPrewarmDnGiven) ? (float)((frameFlags & kPrewarmDnMask) >> kPrewarmDnShift) / 1000.0f : -1.0f;   // 1.4
    return RT_STATUS_OK;
}

RT_API void* RtGetSharedTexture(int32_t which)
{
    for (int i = 0; i < O_COUNT; ++i)                  // 1.4: 10 cloud, 11 skin motion, 12 stencil (NULL while absent)
        if (which == kOpt[i].which) { std::lock_guard<std::mutex> lk(g_sharedMu); return g_opt.ptr[i]; }
    if (which == kSharedShaftsGame) { std::lock_guard<std::mutex> lk(g_sharedMu); return g_shaftsGamePtr; }   // shafts-merge
    if (which == RT_SHARED_SHAFTS) { std::lock_guard<std::mutex> lk(g_sharedMu); return g_shaftsPtr; }   // light shafts
    if (which < 0 || which >= RT_SHARED_COUNT) return nullptr;
    std::lock_guard<std::mutex> lk(g_sharedMu);
    return Main().sharedPtr[which];
}

RT_API int32_t RtGetSharedGeneration(void) { return Main().generation.load(); }

// The game's area-light lookup tables (feature "area-lut"): copied under g_areaLutMu; the render thread uploads them at the
// first frame with area records (AreaEnsure). The first valid tables stay for the process; the same data again is a no-op.
RT_API int32_t RtSetAreaLut(const uint16_t* data, uint32_t bytes)
{
    if (!data || bytes != RT_AREA_LUT_BYTES) {
        Log("RtSetAreaLut: %s%u bytes (expected %u): refused", data ? "" : "no data, ", bytes, (unsigned)RT_AREA_LUT_BYTES);
        return -RT_STATUS_BAD_PARAMS;
    }
    std::lock_guard<std::mutex> lk(g_areaLutMu);
    if (g_areaLutSet.load(std::memory_order_acquire)) {
        if (memcmp(g_areaLutData, data, RT_AREA_LUT_BYTES) == 0) return RT_STATUS_OK;
        Log("RtSetAreaLut: different tables after the first ones: ignored (the first tables stay)");
        return -2;
    }
    memcpy(g_areaLutData, data, RT_AREA_LUT_BYTES);
    g_areaLutSet.store(true, std::memory_order_release);
    Log("RtSetAreaLut: area-light lookup tables received (%u bytes)", bytes);
    return RT_STATUS_OK;
}

// The default spot cookie of the lamp shafts (feature "shaft-cookie"): copied under g_cookieMu; the render thread uploads it at
// the first frame with shaft rows (ShaftCookieEnsure). The first valid cookie stays for the process; the same data again is a no-op.
RT_API int32_t RtSetShaftCookie(const void* data, uint32_t width, uint32_t height, uint32_t format)
{
    if (!data || format != kShaftCookieFmtA8 || width == 0 || height == 0 || width > kShaftCookieMax || height > kShaftCookieMax) {
        Log("RtSetShaftCookie: %s%ux%u, format %u (expected 1 .. %u per side, format %u): refused", data ? "" : "no data, ", width, height,
            format, kShaftCookieMax, kShaftCookieFmtA8);
        return -RT_STATUS_BAD_PARAMS;
    }
    const size_t n = (size_t)width * height;
    std::lock_guard<std::mutex> lk(g_cookieMu);
    if (g_cookieSet.load(std::memory_order_acquire)) {
        if (width == g_cookieW && height == g_cookieH && memcmp(g_cookieData.data(), data, n) == 0) return RT_STATUS_OK;
        Log("RtSetShaftCookie: a different cookie after the first one: ignored (the first cookie stays)");
        return -2;
    }
    g_cookieData.assign(static_cast<const uint8_t*>(data), static_cast<const uint8_t*>(data) + n);
    g_cookieW = width; g_cookieH = height;
    g_cookieSet.store(true, std::memory_order_release);
    Log("RtSetShaftCookie: spot cookie received (%ux%u, %zu bytes)", width, height, n);
    return RT_STATUS_OK;
}

// ---- 1.4 (feature "frame-ext"): export 52, the ext block of ring slot (0..3), read at that slot's next FRAME_BEGIN ----
RT_API int32_t RtSubmitFrameExt(int32_t slot, const RtFrameExt* ext)
{
    if (!ext || slot < 0 || slot >= RT_RING) return -RT_STATUS_BAD_PARAMS;
    std::lock_guard<std::mutex> lk(g_extMu);
    g_extRing[slot] = *ext;
    g_extTail[slot] = (ext->extFlags.x & RT_EXT_SUNPBR) ? reinterpret_cast<const RtFrameExtSunPbr*>(ext)->sunPbr : RtUInt4{};   // 16 more bytes only with the bit
    g_extFresh[slot] = true;
    return RT_STATUS_OK;
}

// ---- 1.4 (feature "cloud-shadows"): export 54, stores the cookie side / format; RT_EVENT_CLOUD_PREWARM applies it ----
RT_API int32_t RtSetCloudCookie(int32_t size, uint32_t format)
{
    if (size < 0 || size > RT_CLOUD_MAX || (size > 0 && format != RT_CLOUD_FMT_R8)) {
        Log("RtSetCloudCookie: size %d, format %u (expected 0 .. %d, format %u): refused", size, format, RT_CLOUD_MAX, RT_CLOUD_FMT_R8);
        return -RT_STATUS_BAD_PARAMS;
    }
    std::lock_guard<std::mutex> lk(g_cloudMu);
    g_cloudReqSize = size; g_cloudReqFmt = size ? format : 0u;
    return RT_STATUS_OK;
}

// ---- further views (feature "scope-view") ----
RT_API int32_t RtViewPrewarm(int32_t view, int32_t width, int32_t height, uint32_t frameFlags)
{
    if (!FurtherView(view)) return RT_STATUS_BAD_PARAMS;
    const bool release = width == 0 && height == 0;
    if (!release && (width <= 0 || height <= 0 || width > 8192 || height > 8192)) return RT_STATUS_BAD_PARAMS;
    std::lock_guard<std::mutex> lk(g_prewarmMu);
    View& v = g_view[view];
    v.prewarmW = release ? 0u : (uint32_t)width; v.prewarmH = release ? 0u : (uint32_t)height; v.prewarmFlags = release ? 0u : frameFlags;
    return RT_STATUS_OK;
}

RT_API int32_t RtViewSubmit(int32_t view, int32_t slot, const RtFrameParams* p)
{
    if (!FurtherView(view) || !p || p->structSize != sizeof(RtFrameParams)) return RT_STATUS_BAD_PARAMS;
    const int s = slot & (RT_RING - 1);
    std::lock_guard<std::mutex> lk(g_vRingMu);
    g_vRing[view][s] = *p;
    ++g_vSeq[view][s];
    g_vNewestScale[view] = p->gpu.dyn.w;
    return RT_STATUS_OK;
}

RT_API void* RtViewGetSharedTexture(int32_t view, int32_t which, int32_t* generation)
{
    if (view < 0 || view >= RT_VIEW_COUNT) { if (generation) *generation = 0; return nullptr; }
    View& v = g_view[view];
    if (generation) *generation = v.generation.load();
    if (view == RT_VIEW_MAIN && which == RT_SHARED_SHAFTS) { std::lock_guard<std::mutex> lk(g_sharedMu); return g_shaftsPtr; }
    if (view == RT_VIEW_MAIN && which >= RT_SHARED_CLOUD && which <= RT_SHARED_SUN_MASK) return RtGetSharedTexture(which);   // 1.4 (view 1: NULL); + 13
    if (which < 0 || which >= RT_SHARED_COUNT) return nullptr;
    std::lock_guard<std::mutex> lk(g_sharedMu);
    return v.sharedPtr[which];
}

RT_API int32_t RtViewGetStats(int32_t view, RtViewStats* out)
{
    if (!out || out->structSize != sizeof(RtViewStats) || view < 0 || view >= RT_VIEW_COUNT) return RT_STATUS_BAD_PARAMS;
    const View& v = g_view[view];
    RtViewStats s = {};
    s.structSize = sizeof(RtViewStats);
    s.status = view == RT_VIEW_MAIN ? Status() : (v.status != RT_STATUS_OK ? v.status : Status());
    s.width = v.r.w; s.height = v.r.h;               // plain reads (render thread writes rarely)
    s.giWidth = view == RT_VIEW_MAIN ? v.r.traceW : v.giW; s.giHeight = view == RT_VIEW_MAIN ? v.r.h : v.giH;
    s.generation = (uint32_t)v.generation.load();
    for (int i = 0; i < RT_STAGE_COUNT; ++i) { s.gpuMs[i] = -1.0f; s.gpuMsAvg[i] = -1.0f; }
    {
        std::unique_lock<std::timed_mutex> lk(g_statsMu, std::defer_lock);
        if (lk.try_lock_for(std::chrono::milliseconds(20)) && g_statsInit) {
            const StageStats& t = v.st;
            for (int i = 0; i < RT_STAGE_COUNT; ++i) {
                s.gpuMs[i] = t.lastMs[i];
                float sum = 0; int valid = 0;
                for (int k = 0; k < t.histN[i]; ++k) if (t.hist[i][k] >= 0.0f) { sum += t.hist[i][k]; ++valid; }
                s.gpuMsAvg[i] = valid ? sum / (float)valid : -1.0f;
            }
            s.framesRendered = t.framesRendered;
        }
    }
    s.rrMB = DenoiserViewMB(view);
    s.texturesMB = TrackedMB(view == RT_VIEW_MAIN ? "frame" : "scope");
    *out = s;
    return RT_STATUS_OK;
}

} // extern "C"

// Kernel blobs for DnScale.cpp (the table is static in toastrt_shaders.h, so it exists once, in this file).
namespace rt {
const void* FrameShaderBlob(const char* name, size_t* size)
{
    for (int i = 0; i < (int)TRT_SHADER_COUNT; ++i)
        if (strcmp(g_trt_shaders[i].name, name) == 0) { if (size) *size = g_trt_shaders[i].size; return g_trt_shaders[i].data; }
    return nullptr;
}
} // namespace rt
