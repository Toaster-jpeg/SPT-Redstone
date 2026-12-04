// RtInternal.h - internal interface between the native modules (device/interop, scene, denoiser, frame, lights, dynamic
// updates, reflections). Each function below is defined in exactly one source file (named in its section) and may be called
// from any. Private helpers belong in their own .cpp (static / anonymous namespace), not here.
// Build: build/build.sh compiles native/*.cpp with -I native -I gen -I third_party/compat -I <ffx api/denoiser include>.
// Include "RtInternal.h" (which includes "include/ToastRT.h"); "toastrt_shaders.h" is used by Frame.cpp only,
// "rt_d3d12_extra.h" by Device.cpp only, "ffx_api.h" / "dx12/ffx_api_dx12.h" by Denoiser.cpp and Fsr.cpp, "ffx_denoiser.h"
// by Denoiser.cpp only and "ffx_upscale.h" by Fsr.cpp only. Only MinGW-w64's own <d3d12.h> may be on the include path.
#pragma once
#ifndef TOASTRT_BUILD
#define TOASTRT_BUILD 1
#endif
#define TRT_VERSION "1.5.0"      // release version (logged by RtInit; build/build.sh puts it into BUILDINFO.txt)
#include <windows.h>
#include <d3d11_4.h>
#include <d3d12.h>
#include <dxgi1_4.h>
#include <wrl/client.h>
#include <stdint.h>
#include "include/ToastRT.h"

namespace rt {
using Microsoft::WRL::ComPtr;

// ---------------------------------------------------------------------------------------------------------------
// Device.cpp / Exports.cpp / Log.cpp / Seh.cpp
// ---------------------------------------------------------------------------------------------------------------
struct Gpu {
    ComPtr<ID3D11Device5>        d11;      // Unity's device (from the INIT resource's GetDevice)
    ComPtr<ID3D11DeviceContext4> ctx11;    // its immediate context (render thread only)
    ComPtr<ID3D12Device5>        d12;      // our own: Agility SDK 616 factory device, else the inbox one (needs SM 6.6 + DXR 1.1)
    ComPtr<ID3D12CommandQueue>   queue;    // the single direct queue: scene build, lists A/B/C, ffx
    ComPtr<ID3D12Fence>          fence12;  // the single shared fence (created by D3D12, D3D12_FENCE_FLAG_SHARED)
    ComPtr<ID3D11Fence>          fence11;  // the same fence opened in D3D11 (OpenSharedFence)
    ComPtr<IDXGIAdapter3>        adapter;  // VRAM read-out
    uint64_t                     fenceValue = 0;   // last value signalled by either side (monotonic, render thread only)
    uint64_t                     timestampFreq = 0;
    bool                         agility = false;
    char                         adapterName[128] = {};
};
Gpu& G();

void Log(const char* fmt, ...);            // queued for RtNextLogLine (prefix "[ToastRT] " added), bounded queue (drop oldest)
void LogV(const char* fmt, ...);           // only while verbose
void Fail(int32_t status, const char* fmt, ...);  // first fatal status wins; logs once; RtGetStatusText returns the text
int32_t Status();
bool Healthy();                            // Status() < RT_STATUS_FATAL_FIRST && device present && not removed
bool DeviceHealthy();                      // device present && not removed, whatever RT's status (FSR on the shared device)
bool CheckDeviceLost();                    // GetDeviceRemovedReason; on loss: DRED report to Log, Fail(DEVICE_LOST); returns true if lost

// Fence helpers (render thread). Values come from G().fenceValue (incremented per signal). There is one shared fence whose
// values are monotonic across both devices: Signal11 and Signal12 draw from the same counter (D3D11 is ordered behind the
// newest D3D12 signal).
uint64_t Signal11();                       // ctx11->Signal(fence11, ++v); ctx11->Flush(); returns v
void     Wait12(uint64_t v);               // queue->Wait(fence12, v)
uint64_t Signal12();                       // queue->Signal(fence12, ++v); returns v
void     Wait11(uint64_t v, bool deviceOnly = false);   // ctx11->Wait(fence11, v)   (GPU-side; never enqueue for a value that will
                                           // not come: skipped when !Healthy(), or with deviceOnly when !DeviceHealthy())
uint64_t Signal12Q(ID3D12CommandQueue* q, uint64_t& waitedQ);   // Signal12 on a second queue of our device (async
void     Wait12Q(ID3D12CommandQueue* q, uint64_t& waitedQ, uint64_t v); // lists); waitedQ = that queue's highest waited value
bool     WaitCpu(uint64_t v, DWORD timeoutMs);   // SetEventOnCompletion; false on timeout (=> Fail(DEVICE_LOST)) or loss
bool     QuiesceGpu(DWORD timeoutMs = 5000); // Signal12 + WaitCpu

// D3D11 timestamp pair (disjoint query) per ring slot, for the RT_STAGE_D3D11_* stages. Resolved 3 frames late.
void     D11TimerBegin(int slot, int stage);
void     D11TimerEnd(int slot, int stage);
float    D11TimerResultMs(int slot, int stage);  // -1 if not ready

// Resources. Every shared texture takes one documented path (Device.cpp InteropPairCreate, no retries): a committed DEFAULT-heap
// texture with D3D12_HEAP_FLAG_SHARED and ALLOW_RENDER_TARGET | ALLOW_SIMULTANEOUS_ACCESS (+ UAV), created in state COMMON, an NT
// handle from CreateSharedHandle opened in D3D11 with OpenSharedResource1; the NT handle is closed right after opening. Shared textures are
// in D3D12_RESOURCE_STATE_COMMON at every command-list boundary (Frame.cpp must keep this).
struct InteropTexture {
    ComPtr<ID3D12Resource>  r12;
    ComPtr<ID3D11Texture2D> t11;
    uint32_t w = 0, h = 0;
    DXGI_FORMAT fmt = DXGI_FORMAT_UNKNOWN;   // resource format (may be TYPELESS)
};
bool CreateInteropTexture(InteropTexture& out, uint32_t w, uint32_t h, DXGI_FORMAT fmt, bool uav, const char* name);
ComPtr<ID3D12Resource> CreateTex(uint32_t w, uint32_t h, DXGI_FORMAT fmt, bool uav, D3D12_RESOURCE_STATES init, const char* name);
ComPtr<ID3D12Resource> CreateBuffer(uint64_t bytes, D3D12_HEAP_TYPE heap, D3D12_RESOURCE_STATES init,
                                    D3D12_RESOURCE_FLAGS flags, const char* name);
void     TrackMemory(const char* group, int64_t bytes);  // + on create, - on release; groups "scene","frame","rr"; logged at INFO
float    TrackedMB(const char* group);
bool     VramQuery(double& usedMB, double& budgetMB);    // DXGI_MEMORY_SEGMENT_GROUP_LOCAL of our adapter

// One-shot command list for scene build / uploads (render thread). Begin resets one allocator+list; SubmitAndWait executes
// on G().queue and CPU-waits (bounded); false = timeout/loss (Fail already called).
ID3D12GraphicsCommandList4* OneShotBegin();
bool OneShotSubmitAndWait(DWORD timeoutMs = 10000);

// SEH: the event dispatcher runs every event body through this (compat seh_guard_x64.S, SehGuardCall). Returns false when an
// SEH exception was caught; it then calls Fail(RT_STATUS_CRASHED). C++ destructors in the faulting frames do not run.
typedef void (*GuardedFn)(void* ctx);
bool Guarded(GuardedFn fn, void* ctx);

const RtFrameParams& FrameSlot(int slot);    // ring copy written by RtSubmitFrame (render thread reads; mutex inside)
const wchar_t* PluginDir();                  // from RtInit
const wchar_t* AgilityDir();
const char*    AgilityDirA();                // ANSI / 8.3 form for CreateDeviceFactory, "" = OS runtime
uint32_t       InitFlags();                  // RtInit flags (RT_INIT_*)

// Device.cpp: a second, independent D3D12 device on the adapter of a D3D11 device (FSR's own device, Fsr.cpp). Shader model 6.6
// required, no DXR; DRED and the opt-in debug layer as for ours. Returns RT_STATUS_OK or the RT_STATUS_* it misses (logged with
// the prefix who). Nothing of G() is touched.
struct SecondDevice {
    ComPtr<ID3D12Device5> d12;
    ComPtr<IDXGIAdapter3> adapter;
    ComPtr<IUnknown>      infoQueue;         // ID3D12InfoQueue1 with the log callback (debug layer only)
    DWORD                 infoCookie = 0;
    bool                  agility = false, debugOn = false;
};
int32_t CreateSecondDevice(ID3D11Device* d11, const char* agilityDirA, bool dred, const char* who, SecondDevice& out);
void    ReleaseSecondDevice(SecondDevice& d);

// Fsr.cpp: the FSR 4 upscaling path (feature "fsr-upscale"). Its events run outside the RT Healthy() gate under their own SEH
// guard and never change RT's status.
void FsrOnEvent(int id, void* data);         // RT_EVENT_FSR_INIT .. RT_EVENT_FSR_RELEASE (render thread)
void FsrShutdown();                          // RT_EVENT_SHUTDOWN, before RT's own release and the device (render thread)
// 1.4: characters' motion from ray tracing merged into FSR's D3D12 motion copy.
// Fsr.cpp calls record(cl, motion, w, h) on its own command list before the upscale dispatch, only while FSR runs on ToastRT's
// device (shared mode). motion = Fsr's R16G16_FLOAT copy of the game's motion (UAV-capable, in UNORDERED_ACCESS on entry and on
// return), w x h = the frame's render size (the texture may be larger: dynamic resolution). record writes RT_SHARED_SKIN_MOTION's
// value where it holds one (not RT_SKM_NONE) and returns true when it recorded anything (false: no skin motion this frame).
// The pointer is null until Skin.cpp sets it (static init or SkinMotionPrewarm). Render thread only.
using SkinMotionMergeFn = bool (*)(ID3D12GraphicsCommandList* cl, ID3D12Resource* motion, uint32_t w, uint32_t h);
extern SkinMotionMergeFn g_skinMotionMerge;   // defined in Fsr.cpp (nullptr)

// Event dispatcher order (render thread, each under Guarded; once !Healthy() only RELEASE/SHUTDOWN run):
//   INIT          : create Gpu (d11 from data), DredEnable, device, queue, fence -> FramePipelinesCreate() -> DenoiserProbe()
//   BUILD_SCENE   : SceneBuild()
//   PREWARM       : FrameEnsureSize(prewarm w,h,flags)   (FrameEnsureSize calls DenoiserEnsure)
//   FRAME_BEGIN   : FrameBegin(slot)    SUN_WAIT: FrameSunWait(slot)    FRAME_END: FrameEnd(slot)
//   RELEASE_SCENE : QuiesceGpu; FrameRelease(); DenoiserRelease(); SceneRelease()
//   SHUTDOWN      : RELEASE_SCENE + pipelines + device

// ---------------------------------------------------------------------------------------------------------------
// Frame.cpp  (resources per size, descriptor heap, root signature + 5 PSOs, ring, lists A/B/C, timestamps, stats)
// Per-view state (Frame.cpp struct View): resources, ring slots, lists, input cache, retired shared set, heap / constant /
// query regions, stage statistics. View 0 (RT_VIEW_MAIN) is the game's FPS camera and the only view the functions below
// act on; other views have their own entry points and reuse the scene, light rows and PSOs read-only.
// ---------------------------------------------------------------------------------------------------------------
// Root parameter indices (= RT_ROOTSIG in shaders/Bindings.hlsli; keep both in step).
enum RootParam { RP_FRAME_CBV = 0, RP_PASS_CONSTANTS = 1, RP_TLAS = 2, RP_SRV_TABLE = 3, RP_UAV_TABLE = 4, RP_SCENE_TABLE = 5 };
constexpr UINT kSrvCount = 29;     // 1.5: 28 -> 29 (t28 SunMask); t0..t28  space0 (t16 Lights, t17 InIndoor, t18 ReflNoisy, t19 ReflDenoised, t20 ReflCube, t21 area LUT, t22 material emission, t23 shaft cookie,
                                   //                  1.4: t24 MaterialSpec, t25 CloudCookie, t26 StencilMask, t27 SkinPrevPos)
constexpr UINT kUavCount = 31;     // u0..u30  space0 (u12 ReflNoisyOut, u13 light grid, u14..u18 light shadows, u19..u22 area shadows, u23 / u24 light shafts, u25 / u26 sun shafts, u27 glow light,
                                   //                  u28 shafts-merge, u29 reserved (null), 1.4: u30 SkinMotionOut)
// 1.4 registers. Null views until written: t24 = SceneSpecWriteSrv (Scene.cpp,
// structured stride 16), t27 / u30 = SkinMotionWriteViews (Skin.cpp, raw / RG16F), t25 / t26 = Frame.cpp (RT_SHARED_CLOUD / _STENCIL).
// View 1 (scope): all five are null views of the declared type (Frame.cpp WriteViewDescriptors).
constexpr UINT kSrvMaterialSpec = 24;       // t24 StructuredBuffer<float4> (material-spec)
constexpr UINT kSrvCloudCookie  = 25;       // t25 Texture2D<float> R8_UNORM N x N, sampled wrap + bilinear (s2) (cloud-shadows)
constexpr UINT kSrvStencilMask  = 26;       // t26 Texture2D<float> R8_UNORM render size (stencil-mask)
constexpr UINT kSrvSkinPrevPos  = 27;       // t27 ByteAddressBuffer (skin-motion)
constexpr UINT kUavReserved29   = 29;       // u29 reserved, unused (a null view)
constexpr UINT kUavSkinMotion   = 30;       // u30 RWTexture2D<float2> RG16F render size (skin-motion)
constexpr UINT kSrvSunMask      = 28;       // 1.5: t28 Texture2D<float> R8_UNORM render size (RT_SHARED_SUN_MASK, main view; null otherwise)
static_assert(kSrvCount == kSrvSunMask + 1 && kSrvSunMask == kSrvSkinPrevPos + 1 && kUavCount == kUavSkinMotion + 1, "1.4 / 1.5 register counts");
constexpr UINT kSceneSrvCount = 4; // t1..t4   space1
// 1.3 register assignments (internal, not ABI). kSrvCount / kUavCount = the highest register in use + 1
// (gaps get null views); whoever changes a count also checks Frame.cpp's
// kPriv table, Clear() and Capture.cpp's kR table. u28 = shafts-merge (game volume buffer copy); u29 is reserved, unused (dropped GI bounce budget).
constexpr UINT kSrvMaterialEmission = 22;   // t22 emissive surfaces: MaterialEmission (float4 per material row)
constexpr UINT kUavSunMap = 25;             // u25 sun shafts: SunMap R32_FLOAT N x N
constexpr UINT kUavSunState = 26;           // u26 sun shafts: SunState RWByteAddressBuffer 64 B
constexpr UINT kUavEmitAdd = 27;            // u27 emissive surfaces: EmitAdd RGBA16F W x H
// shafts-merge: u28 = RT_SHARED_SHAFTS_GAME, the game's volume buffer copied in by C#;
// shared index 9, lights.w bit 30. The ToastRT.h names (RT_SHARED_SHAFTS_GAME, RT_LIGHTS_W_SHAFT_MERGE, RT_FEATURE_SHAFTS_MERGE)
// are in ToastRT.h; these constants equal them (static_assert below).
constexpr UINT     kUavShaftsGame = 28;
constexpr int32_t  kSharedShaftsGame = 9;
constexpr uint32_t kLightsWShaftMerge = 0x40000000u;
static_assert(kSharedShaftsGame == RT_SHARED_SHAFTS_GAME && kLightsWShaftMerge == RT_LIGHTS_W_SHAFT_MERGE, "shafts-merge: RtInternal.h constants = ToastRT.h");
// shaft-cookie: t23 = the default spot cookie of the lamp shafts (R8_UINT W x H), handed
// over by the host with RtSetShaftCookie; no cookie data in the DLL. Until it arrives the lamp-shaft pass does not run (sun shafts
// do not use it). ToastRT.h carries the names (RT_FEATURE_SHAFT_COOKIE, RT_SHAFT_COOKIE_FMT_A8, RT_SHAFT_COOKIE_MAX, the
// RtSetShaftCookie declaration); these constants equal them (static_assert below).
constexpr UINT     kSrvShaftCookie = 23;
constexpr uint32_t kShaftCookieFmtA8 = 1u;      // one byte per texel, row y at y x width, row 0 = v 0
constexpr uint32_t kShaftCookieMax = 2048u;     // width and height 1 .. 2048
static_assert(kShaftCookieFmtA8 == RT_SHAFT_COOKIE_FMT_A8 && kShaftCookieMax == RT_SHAFT_COOKIE_MAX, "shaft-cookie: RtInternal.h constants = ToastRT.h");
// D3D12 timestamp query pairs (Frame.cpp kQueriesPerSlot grows 24 -> 28 with the sun shafts): pairs 12 / 13 = sun map / sun march
// sub-times inside stage RT_STAGE_TRACE_SHAFTS (log line only; the stage itself stays pair 11). Scope view 1 owns its own range
// RT_RING x kQueriesPerSlot; FSR uses its own query heap (Fsr.cpp). No new RtStage in 1.3 (a 17th needs ABI v4).
constexpr UINT kQPairSunMap = 12, kQPairSunMarch = 13;
// Timeline (Timeline.cpp, internal): TlListBegin li 0 A, 1 B, 2 C, 3 D (area apply), 4 F (FSR), 5 / 6 / 7 = view-1 A / B / C (scope).
// Native marks: 200..206 shipped (TLM_E*), 210..219 scope (TLM_V1_*), 220..229 FSR. Host marks: 1..13 shipped, 20..29 scope,
// 30..39 FSR. Whoever adds a list, pair or mark updates the timeline reader's names and RtTimeline.MarkNames.
constexpr int kTlListF = 4, kTlListViewA = 5, kTlListViewB = 6, kTlListViewC = 7;
constexpr int kTlMarkScopeFirst = 210, kTlMarkScopeLast = 219, kTlMarkFsrFirst = 220, kTlMarkFsrLast = 229;

bool FramePipelinesCreate();       // at INIT: root signature (from the CSPrepare blob's RTS0), 5 PSOs, heaps, query heap, ring
bool FrameEnsureSize(uint32_t w, uint32_t h, uint32_t frameFlags);  // (re)create on size/flag change; QuiesceGpu first; bumps generation
                                   // FrameEnsureSize(0, 0, 0) = use the size + flags stored by RtPrewarm (PREWARM event)
void FrameBegin(int slot);         // E1: copy inputs, lists A + B, signals S1 (A) and S2 (B); no D3D11 wait
void FrameSunWait(int slot);       // E2: Wait11(S1) (timed)
void FrameEnd(int slot);           // E3: colour in, list C after S2, Wait11(S3), colour out (timed)
void FrameAreaApply(int slot);     // area-light shadows E4 (RT_EVENT_AREA_APPLY): colour in, list D (area-shadow apply), Wait11, colour out
void FrameCloudPrewarm();          // 1.4 RT_EVENT_CLOUD_PREWARM: RT_SHARED_CLOUD at the RtSetCloudCookie size (0 = release); QuiesceGpu, generation +1
void FrameRelease();               // SHUTDOWN: every view
// Further views (RT_VIEW_SCOPE; events RT_EVENT_VIEW_*, data (view << 8) | slot; VIEW_PREWARM data = view). Render thread.
void FrameViewPrewarm(int view);   // apply RtViewPrewarm: create / re-create / release (size 0) that view only
void FrameViewBegin(int view, int slot);
void FrameViewSunWait(int view, int slot);
void FrameViewEnd(int view, int slot);
void FramePipelinesRelease();      // SHUTDOWN (called before the device is released): root signature, PSOs, heaps, query heap, ring
// The *FillStats functions (Frame, Scene, Denoiser) run on the main thread (RtQueryStats), also before INIT: each locks its own
// data and handles "not created". Memory is reported once, by the owning group (no double counting).
void FrameFillStats(RtStats& s);

// ---------------------------------------------------------------------------------------------------------------
// Scene.cpp  (staging lists, AddRef/Release, readback, conversion, BLAS batches <= 64 MB, compaction, TLAS, tables)
// ---------------------------------------------------------------------------------------------------------------
bool SceneBuild();                 // render thread, one event, seconds. Uses G().ctx11 for staging copies, OneShot* for D3D12
void SceneRelease();
bool SceneReady();
D3D12_GPU_VIRTUAL_ADDRESS SceneTlas();   // 0 if none
// Writes kSceneSrvCount SRVs (space1 t1..t4: instances, geometries, triangle normals, materials) at dst, dst+inc, ...
// Null SRV descriptors (structured, stride as declared) when there is no scene.
void SceneWriteDescriptors(D3D12_CPU_DESCRIPTOR_HANDLE dst, UINT increment);
void SceneFillStats(RtStats& s);
// ---- TLAS update support (used by Dynamic.cpp) ----
struct SceneTlasIo { ID3D12Resource* tlas; ID3D12Resource* instDescs; ID3D12Resource* updateScratch; uint32_t numDescs; };
bool    SceneTlasIoGet(SceneTlasIo& io);          // render thread; false without a READY scene. instDescs: DEFAULT heap, state
                                                  // NON_PIXEL_SHADER_RESOURCE between uses; updateScratch sized at build
                                                  // (max(UpdateScratchDataSizeInBytes, ScratchDataSizeInBytes))
int32_t SceneRowOfInstance(int32_t instance);     // render thread; TLAS row of a global instance index, -1 = dropped by the plan
void    DynamicSceneReset();                      // defined in Dynamic.cpp; Scene.cpp calls it in RtSceneBegin + SceneRelease

// ---------------------------------------------------------------------------------------------------------------
// Scene.cpp: emissive surfaces (t22 MaterialEmission, RtSceneSetEmission). Render thread, main view only.
bool SceneEmissionNeedsPrepare();                 // FrameBegin: the table's GPU copy must be (re)created or dropped (call Prepare after a QuiesceGpu)
void SceneEmissionPrepare();                      // after a QuiesceGpu: one DEFAULT buffer per built scene with a table; then rewrite t22
bool SceneEmissionRecord(ID3D12GraphicsCommandList* cl, int slot);   // list A, SCENE_UPDATE: copy the dirty rows (true = copied)
void SceneEmissionWriteSrv(D3D12_CPU_DESCRIPTOR_HANDLE h);           // t22: structured SRV stride 16, or a null view
bool SceneEmissionReady();                        // the built scene has an emission table on the GPU
// Scene.cpp: material spec table (1.4, feature "material-spec"; t24 MaterialSpec, RtSceneSetMaterialSpec). Same pattern as
// SceneEmission*: render thread, main view only. Without a table nothing is prepared or recorded and t24 is a null view;
// the call sites are in Frame.cpp.
bool SceneSpecNeedsPrepare();                     // FrameBegin: the table's GPU copy must be (re)created or dropped (call Prepare after a QuiesceGpu)
void SceneSpecPrepare();                          // after a QuiesceGpu: one DEFAULT buffer per built scene with a table; then rewrite t24
bool SceneSpecRecord(ID3D12GraphicsCommandList* cl, int slot);   // list A, SCENE_UPDATE: copy the dirty rows (true = copied)
void SceneSpecWriteSrv(D3D12_CPU_DESCRIPTOR_HANDLE h);           // t24: structured SRV stride 16, or a null view (reads 0)
uint32_t SceneShadowOnlyInstances();               // 1.4: TLAS rows made non-opaque by RT_MAT_SHADOW_ONLY rows (Frame.cpp: > 0 -> RT_EXT_SHADOW_ONLY 0x40)
uint32_t SceneShadowOnlyMask();                    // 1.5: OR of the shadow-only instances' masks (Frame.cpp: bits 24..31 of extFlags.x)
// Lights.cpp
uint32_t LightsCountFlag(int slot, uint32_t first, uint32_t count, uint32_t flag);   // staged rows [first, first + count) of the slot with a typeFlags bit
// ---------------------------------------------------------------------------------------------------------------
bool LightsCreate();                              // FramePipelinesCreate (INIT): UPLOAD buffer RT_RING x RT_MAX_LIGHTS x 80 B, mapped
void LightsBegin(int slot);                       // FrameBegin after the slot-reuse wait: staging[slot] -> rows slot*RT_MAX_LIGHTS..
uint32_t LightsRows(int slot);                    // render thread: valid rows of the slot since its last LightsBegin (0 = none / never ran)
void LightsWriteSrv(D3D12_CPU_DESCRIPTOR_HANDLE h);   // t16: structured SRV, stride 80 (sizeof RtLightDesc), RT_RING*RT_MAX_LIGHTS elements (null SRV if none)
void LightsRelease();                             // FramePipelinesRelease
bool LightGridCreate();                            // FramePipelinesCreate: the world-space light grid (DEFAULT, 4.1 MB = 4.06 MiB, COMMON); false = none
ID3D12Resource* LightGrid();                       // null when it could not be created
uint32_t LightGridCells();                         // cells = groups of lightgrid.hlsl CSLightGrid
void LightGridWriteUav(D3D12_CPU_DESCRIPTOR_HANDLE h);   // u13: raw view (null raw view if none)

// ---------------------------------------------------------------------------------------------------------------
// Dynamic.cpp
// ---------------------------------------------------------------------------------------------------------------
bool DynamicCreate();                             // FramePipelinesCreate: UPLOAD ring RT_RING x RT_MAX_DYN_UPDATES x 64 B
// List A, first thing, inside RT_STAGE_SCENE_UPDATE stamps, only when SceneReady() && (p.flags & RT_FF_DYNAMIC). Applies staged
// updates: instance descs of the changed rows -> upload ring -> CopyBufferRegion runs into instDescs, TLAS PERFORM_UPDATE in
// place (or a full rebuild every 120 frames), UAV barrier on the TLAS. Records nothing when nothing changed. QueryInterface's
// cl to ID3D12GraphicsCommandList4 (cached). Leaves Frame's heap/root signature bound state alone (no ffx calls).
void DynamicRecord(ID3D12GraphicsCommandList* cl, int slot, const RtFrameParams& p);
void DynamicRelease();

// Where Frame.cpp calls into Lights.cpp and Dynamic.cpp:
//   FramePipelinesCreate: + LightsCreate(), DynamicCreate();  FramePipelinesRelease: + LightsRelease(), DynamicRelease()
//   WriteFrameDescriptors: t16 = LightsWriteSrv, t17 = SRV of shared RT_SHARED_INDOOR (R16G16B16A16_FLOAT)
//   FrameBegin: after the slot-reuse wait: LightsBegin(slot)
//   FrameEnd  : first (after SyncD11ToD12, inside the D3D11_WAIT_END timer): native copy of params.texIndoor (if RT_FF_INDOOR
//               && non-NULL); the indoor mask is final only at AfterLighting
//   RecordA: first: Stamp(SCENE_UPDATE) DynamicRecord(cl, slot, p) Stamp; then PREPARE
//   kCbStride = 1024; RT_SHARED_INDOOR in the shared set (srv 17, no uav, not srgb); ray-stat GI counters 13..15 logged


// ---------------------------------------------------------------------------------------------------------------
// Skinned characters: Skin.cpp (meshes, compositions, skinning, slot BLAS), with hooks in Scene.cpp and Dynamic.cpp
// ---------------------------------------------------------------------------------------------------------------
struct SceneSkinInfo {                            // Scene.cpp: the built scene's skin slot rows (RT_INST_SKIN_SLOT)
    uint32_t slots = 0;                           // slot rows in the scene (0 = none: the feature has nothing to show)
    int32_t  row[RT_SKIN_MAX_SLOTS];              // TLAS row of each slot, -1 = not in this scene
    uint32_t geomBase[RT_SKIN_MAX_SLOTS];         // first of RT_SKIN_MAX_SLOT_GEOMS reserved Geometries rows
    uint32_t matBase[RT_SKIN_MAX_SLOTS];          // first of RT_SKIN_MAX_SLOT_GEOMS reserved Materials rows
    uint32_t triBase[RT_SKIN_MAX_SLOTS];          // first of RT_SKIN_MAX_SLOT_TRIS reserved TriNormals rows
    ID3D12Resource* triNormals = nullptr;         // NON_PIXEL_SHADER_RESOURCE between uses; UAV-capable when slots > 0
    ID3D12Resource* geometries = nullptr;         // NON_PIXEL_SHADER_RESOURCE between uses (16-byte records)
    ID3D12Resource* materials = nullptr;          // NON_PIXEL_SHADER_RESOURCE between uses (float4 rows)
    D3D12_GPU_VIRTUAL_ADDRESS placeholderBlas = 0;   // a valid BLAS for a hidden slot row
    uint32_t generation = 0;                      // SceneGeneration() of this scene
};
bool SceneSkinInfoGet(SceneSkinInfo& out);        // Scene.cpp, render thread; false without a READY scene with slot rows
// Dynamic.cpp, render thread, before DynamicRecord of the same frame: set a slot row's transform (12 floats, rows 0..2),
// mask and BLAS. A new BLAS address (or showing a row that was hidden at the last TLAS build) makes that frame's TLAS
// update a rebuild. DynamicSkinRefit: a slot BLAS changed in place this frame, so the TLAS is updated even if no row did.
void DynamicSkinRow(uint32_t row, const float* transform12, uint32_t mask, D3D12_GPU_VIRTUAL_ADDRESS blas);
void DynamicSkinRefit();
void DynamicSkinRebuild();                         // a slot shows another BLAS buffer this frame (its address may be reused)
// Skin.cpp. SkinRecord: list A, inside the RT_STAGE_SCENE_UPDATE stamps, before DynamicRecord, only with a READY scene and
// RT_FF_DYNAMIC: mesh uploads, composition builds, skinning, slot BLAS builds / refits, then the slot rows via
// DynamicSkinRow. Returns true when it changed the command list's root signature (the caller re-binds its own).
bool SkinRecord(ID3D12GraphicsCommandList* cl, int slot, const RtFrameParams& p);
void SkinSceneReset(bool gpuIdle);                // RtSceneBegin (main thread, false) / SceneRelease (render thread, GPU idle)
void SkinRelease();                               // FramePipelinesRelease (SHUTDOWN): everything, meshes included
bool SkinCreate();                                // FramePipelinesCreate (INIT): root signature + PSOs, allocation worker (never fatal)
void SkinWarm();                                  // Scene.cpp, a scene with slot rows was built: the worker makes the first pools now
// Skin.cpp: character motion from the skinned BLAS (1.4, feature "skin-motion"; RT_FF_SKIN_MOTION + RT_EXT_SKIN_MOTION,
// pass 12, t27 SkinPrevPos, u30 SkinMotionOut -> RT_SHARED_SKIN_MOTION). Without the feature
// nothing is created or recorded and the views are null; the call sites are in Frame.cpp.
// SkinMotionPrewarm: render thread, at PREWARM (FrameEnsureSize) with the render size when RT_FF_SKIN_MOTION is in the prewarm
// flags, (0, 0) = release (bit cleared, FrameRelease). false = not available (never fatal: the feature stays off).
bool SkinMotionPrewarm(uint32_t w, uint32_t h);
void SkinMotionWriteViews(D3D12_CPU_DESCRIPTOR_HANDLE cpuT27, D3D12_CPU_DESCRIPTOR_HANDLE cpuU30);   // t27 raw SRV, u30 RG16F UAV (null views if none)
// list A, inside the RT_STAGE_SCENE_UPDATE stamps after SkinRecord, main view, only with RT_FF_SKIN_MOTION and RT_EXT_SKIN_MOTION.
// Returns true when it changed the command list's root signature (the caller re-binds its own), as SkinRecord.
bool SkinMotionRecord(ID3D12GraphicsCommandList* cl, int slot, const RtFrameParams& p);
// Frame.cpp: the D3D12 side of RT_SHARED_SKIN_MOTION (render size R16G16_FLOAT, UAV-capable, COMMON at every list
// boundary like every shared texture), or null while it does not exist. Valid inside SkinMotionPrewarm (true path), at
// SkinMotionWriteViews and SkinMotionRecord; it changes only at a PREWARM / size change, after a QuiesceGpu, and
// SkinMotionWriteViews is called again after every change (Skin.cpp may write u30 as a view of it, or of its own texture and copy).
ID3D12Resource* FrameSkinMotionShared();
// Frame.cpp: the 1.4 frame extension block of the main view's current frame (RtSubmitFrameExt of the slot, all zero
// without one). Render thread, valid from FRAME_BEGIN of that slot to its FRAME_END.
const RtFrameExt& FrameExtOf(int slot);
inline bool FrameExtBit(int slot, uint32_t bit) { return (FrameExtOf(slot).extFlags.x & bit) != 0u; }

// ---------------------------------------------------------------------------------------------------------------
// Denoiser.cpp  (ffx loader by full path, provider probe, contexts A (GI+AO) and B (sun), key-values, dispatch)
// ---------------------------------------------------------------------------------------------------------------
bool DenoiserLoad(const wchar_t* dir);   // RtInit: LoadLibraryW(dir\amd_fidelityfx_loader_dx12.dll) full path; 5 entry points
bool DenoiserProbe();                    // INIT: ffxQueryDescGetVersions(DENOISER, device): none -> Fail(RT_STATUS_NO_RR)
// A context whose SUN / GI bit drops is kept (re-used with a history reset when it comes back).
// (Re)create contexts when size or a (ctx) flag changes: A = INDIRECT_DIFFUSE|AO (+checkerboard flags for both if
// RT_FF_CHECKERBOARD) when RT_FF_GI; B = DOMINANT_LIGHT_VISIBILITY when RT_FF_SUN. maxRenderSize = (w,h). Logs
// ffxQueryDescDenoiserGetGPUMemoryUsage before creating, TrackMemory("rr", ...). QuiesceGpu before destroying.
bool DenoiserEnsure(uint32_t w, uint32_t h, uint32_t frameFlags, int view = RT_VIEW_MAIN);
// Views (RT_VIEW_*): every view has its own contexts and history. View 0 (main): A, B, C as above. A view without
// contexts (not created yet) skips its dispatches.

struct DenoiserIo {                      // all ID3D12Resource*; inputs in NON_PIXEL_SHADER_RESOURCE, outputs in UNORDERED_ACCESS
    ID3D12Resource* linearDepth;         // R32_FLOAT        W x H
    ID3D12Resource* motion;              // R16G16B16A16_FLOAT  rg = prevUV - curUV, b = prevLinZ - curLinZ (scale {1,1,1})
    ID3D12Resource* normals;             // R10G10B10A2_UNORM  oct rg, roughness b, material a = 0
    ID3D12Resource* diffuseAlbedo;       // R8G8B8A8_UNORM    sqrt-encoded (no NON_ENCODED flag)
    ID3D12Resource* specularAlbedo;      // R8G8B8A8_UNORM    sqrt-encoded
    ID3D12Resource* giIn;  ID3D12Resource* giOut;   // R16G16B16A16_FLOAT (in: trace width x H)
    ID3D12Resource* aoIn;  ID3D12Resource* aoOut;   // R8_UNORM (in: trace width x H)
    ID3D12Resource* sunIn; ID3D12Resource* sunOut;  // R16_FLOAT in (W x H) -> R8_UNORM out
    ID3D12Resource* debugOut;            // R8G8B8A8_UNORM W x H or null (debug view, needs RT_FF_RR_DEBUG)
    ID3D12Resource* reflIn; ID3D12Resource* reflOut;   // R16G16B16A16_FLOAT W x H (rgb radiance in the frame's space, a hit distance)
};
// Record into cl. Resource states unchanged on return. ffx sets its own descriptor heaps: the caller (Frame.cpp) re-binds its heap,
// root signature and root parameters after these calls. linearDepthBounds = {0.01, gpu.gi2.y}; jitter = gpu.jitter.xy;
// view/projection = gpu.worldToView / gpu.viewToClip (memcpy); cameraPositionDelta = gpu.cameraDelta.xyz;
// frameIndex = gpu.size.w; RESET from RT_FF_RESET; dominant light: direction = -gpu.sunDir.xyz, emission = gpu.sunColor.rgb,
// angularRadius = gpu.sunDir.w; checkerboardOrigin = gpu.mode.z for checkerboarded signals, else 0.
bool DenoiserDispatchSun(ID3D12GraphicsCommandList* cl, const DenoiserIo& io, const RtFrameParams& p,
                        bool* dispatched = nullptr, int view = RT_VIEW_MAIN);   // *dispatched = false: skipped, nothing recorded (the caller clears)
bool DenoiserDispatchGi(ID3D12GraphicsCommandList* cl, const DenoiserIo& io, const RtFrameParams& p,
                        bool* dispatched = nullptr, int view = RT_VIEW_MAIN);   // *dispatched = false: skipped, nothing recorded (the caller clears)
// Selects RR's debug view for the next dispatch (it rides in context A's chain); call before DenoiserDispatchGi, with the
// target already in UNORDERED_ACCESS. Records nothing. out = null disarms. Frame.cpp takes mode/viewport from gpu.knobs.w
// (0 = overview, n = fullscreen viewport n-1).
bool DenoiserDispatchDebugView(ID3D12GraphicsCommandList* cl, ID3D12Resource* out, uint32_t mode, uint32_t viewport);
void DenoiserRelease();
void DenoiserRaidEnd();                  // RELEASE_SCENE (contexts kept): resets the per-raid self-check counters
bool DenoiserLost(uint32_t frameFlags, int view = RT_VIEW_MAIN);  // a needed context was lost by a self-check repair: run that signal noisy (NO_DENOISER)
// Called by Frame.cpp at FRAME_BEGIN after reading a slot's timings, before recording: the resolved GPU ms of RR_SUN and
// RR_GI for that frame (-1 = did not run). Slow-state self-check: may QuiesceGpu and re-create one context.
void DenoiserObserve(uint32_t frameFlags, float rrSunMs, float rrGiMs, int view = RT_VIEW_MAIN);
void DenoiserFillStats(RtStats& s);      // rrMB
void DenoiserReleaseView(int view);      // destroys one non-main view's contexts (GPU idle); the main view is untouched
float DenoiserViewMB(int view);          // RR memory of one view's contexts (the main view's = RtStats.rrMB)
// Indirect specular (reflections). Mode "A" (default): INDIRECT_SPECULAR is added to context A (one dispatch, the
// specular chained after diffuse + AO; DenoiserDispatchGi then also needs io.reflIn/reflOut and the specular albedo).
// Mode "C" (rt\debug-refl-ctx.txt first line "C"): own context C (INDIRECT_SPECULAR only), DenoiserDispatchRefl.
bool DenoiserReflInA();                  // true = mode A (render thread; read once from the plugin folder, logged)
bool DenoiserDispatchRefl(ID3D12GraphicsCommandList* cl, const DenoiserIo& io, const RtFrameParams& p, bool* dispatched = nullptr);
// Residency (Denoiser.cpp; render thread): maximum residency priority for our pageables (false + one log line on failure;
// false without a call when debug-no-residency.txt is in the plugin folder, for A/B comparison).
bool   ResidencyDisabled();
bool   SetMaxResidency(ID3D12Pageable* const* objs, UINT n);
double PageableMB(ID3D12Pageable* p);
void   DenoiserResidency(uint32_t& count, double& mb);   // what the contexts that exist got at creation

// ---------------------------------------------------------------------------------------------------------------
// Reflect.cpp: RtSubmitReflection staging, the shared copy of the game's reflection cubemap
// ---------------------------------------------------------------------------------------------------------------
bool ReflBegin(int slot, const RtFrameParams& p, bool ctxRefl);   // FRAME_BEGIN (render thread, D3D11 side, before Signal11):
                                                    // snapshot the slot's record, copy the game's cubemap into our shared copy
                                                    // when our reflection rays (ctxRefl: the frame resources have them) or the
                                                    // specular occlusion (record knobs.z) need it. false = no reflection rays this
                                                    // frame: caller clears RT_CF_REFL (specular occlusion may still run)
void ReflConstants(int slot, uint8_t* cbSlot);      // writes gRefl / gRefl2 / gReflK / gSpecOcc at cbSlot + 880 (64 bytes; zero when none)
ID3D12Resource* ReflCube();                         // the D3D12 side of the shared cubemap copy or null
void ReflWriteCubeSrv(D3D12_CPU_DESCRIPTOR_HANDLE h);  // t20: TextureCube SRV over the copy (null cube SRV if none)
void ReflRelease();                                 // FramePipelinesRelease
bool ReflDescriptorsDirty();                        // the cube copy was (re)created since the last ReflWriteCubeSrv


// ---------------------------------------------------------------------------------------------------------------
// Camera.cpp (1.5): the camera stage, recorded by the D3D11 pass executor (D3D11Pass.cpp) for pass 0 when
// RtD3D11PassParams.op == RT_D3D11P_OP_CAMERA. Render thread, inside the executor's event: the context state is already
// saved (swap or get/set) and our outputs are unbound; Record binds what it needs, unbinds every Unity resource it bound
// and leaves the restore to the executor. false = refused (why filled): the executor turns the pass off for the session.
// ---------------------------------------------------------------------------------------------------------------
namespace cam {
bool Record(ID3D11DeviceContext1* c, ID3D11ShaderResourceView* src, const D3D11_TEXTURE2D_DESC& srcDesc, ID3D11View* dst,
            bool draw, int x, int y, int w, int h, int slot, char* why, size_t cap);
void Release();                                     // drop every D3D11 object (executor RELEASE / device change)
} // namespace cam

} // namespace rt
