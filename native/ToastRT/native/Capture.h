// Capture.h - internal interface of the debug frame capture and replay.
// Capture.cpp owns the state, the worker thread, the files and the replay; Frame.cpp calls the hooks below from the render
// thread (each hook costs one relaxed atomic load while no capture is armed); Denoiser.cpp fills the dispatch records and owns
// the replay contexts (same create path and allocation callbacks as the live contexts).
#pragma once
#include "RtInternal.h"
#include <atomic>

namespace rt {

// One Ray Regeneration dispatch exactly as passed to ffxDispatch (every scalar of the chain), plus its context's create desc.
struct RrRecord {
    uint32_t valid;                       // 1 = ffxDispatch returned OK for this frame
    uint32_t version, maxW, maxH, signals, cbSignals, createFlags;
    float    kv[8];                       // key-values configured at dispatch time, index 1..7 (< 0 = AMD default); [0] unused
    float    motionVectorScale[3];
    float    jitter[2];                   // jitterOffsets after clamping (the values RR received)
    float    cameraDelta[3];
    float    view[16], projection[16];    // memory order as memcpy'd into the desc (Unity column-major)
    float    depthMin, depthMax;          // linearDepthBounds
    uint32_t renderWidth, renderHeight, frameIndex, flags;
    uint32_t cbOriginAo, cbOriginGi, cbOriginSun;
    float    direction[3], emission[3], angularRadius;   // dominant light (context B)
    uint32_t debugOn, debugMode, debugViewport, debugW, debugH;
    uint32_t reserved[4];
};
static_assert(sizeof(RrRecord) % 8 == 0, "RrRecord packing");

// Set by Frame.cpp around DenoiserDispatchGi (0) / DenoiserDispatchSun (1) while a frame is recorded, else null.
extern RrRecord* g_capRr[2];

// ---- Denoiser.cpp: replay contexts (render thread / replay caller) ----
bool RrReplayCreate(int which, const RrRecord& r);                    // which 0 = A (GI + AO), 1 = B (sun); destroys an old one
bool RrReplayDispatch(int which, ID3D12GraphicsCommandList* cl, const RrRecord& r, const DenoiserIo& io, ID3D12Resource* debugOut);
void RrReplayDestroy();                                               // QuiesceGpu first (caller)

// ---- Frame.cpp: pipeline objects for the replay ----
enum { CAPK_SUN_APPLY = 0, CAPK_COMPOSITE = 1, CAPK_COMPOSITE_CAP = 2 };
ID3D12RootSignature* FrameRootSignature();
ID3D12PipelineState* FramePso(int capk);

// ---- Capture.cpp hooks (render thread, called by Frame.cpp) ----
extern std::atomic<int> g_capHot;                 // != 0 while a capture is armed or recording (hooks do nothing at 0)
inline bool CapHot() { return g_capHot.load(std::memory_order_relaxed) != 0; }

struct CapLive {                                  // what Frame.cpp hands the hooks (its live resources)
    ID3D12Resource* shared[RT_SHARED_COUNT];
    ID3D12Resource* linDepth, *motion, *normals, *diffAlb, *specAlb;
    ID3D12Resource* giNoisy, *aoNoisy, *sunNoisy, *giDen, *aoDen, *sunDen, *rrDebug;
    uint32_t w, h, traceW;
    ID3D12Resource* stencil;                      // RT_SHARED_STENCIL of the main view, null when absent
};
// FrameBegin, after the slot-reuse wait and before recording: decides whether this frame is recorded. Returns its capture
// index (>= 0) or -1. p = the params the lists use (after the lost-context override).
int  CapFrameBegin(int slot, const RtFrameParams& p, const CapLive& live, uint64_t lastD12);
int  CapSlot(int slot);                           // capture index of the slot's current use, -1 = not recorded
ID3D12Resource* CapGiParts();                     // traceW x H x 4 RGBA16F (UAV state) or null: u11 for the GI capture kernel
uint64_t CapGiPartsGen();                         // identity of CapGiParts() (+1 per array; 0 = none): the u11 descriptor
                                                  // is rewritten when it changes, even if a new array reuses a freed one's address
bool CapWantGiParts();
// End of each list (resources in their between-list states: shared COMMON, private NPSR); C before/after the composite.
void CapRecordA(ID3D12GraphicsCommandList* cl, int slot, const CapLive& live);
RrRecord* CapRrRecord(int slot, int which);      // storage for g_capRr of a recorded frame (null otherwise)
void CapRecordB(ID3D12GraphicsCommandList* cl, int slot, const CapLive& live, bool rrView);
void CapRecordCBefore(ID3D12GraphicsCommandList* cl, int slot, const CapLive& live);
void CapRecordCAfter(ID3D12GraphicsCommandList* cl, int slot, const CapLive& live);
void CapListsDone(int slot, uint32_t listsMask, uint64_t lastD12);   // after a submit: which lists of this frame are in
void CapFrameEnd(int slot, uint64_t lastD12);     // FrameEnd (E3) finished or was skipped for this slot
void CapAbort(const char* why, uint64_t lastD12); // size / resource change, release: stop recording (worker frees after the fence)
void CapShutdown();                               // FramePipelinesRelease: join the worker (device still alive)
void CapAddCpu(int slot, double ms);              // hook CPU time of this frame (render thread)

} // namespace rt
