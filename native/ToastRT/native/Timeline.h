// Timeline.h - internal hooks of the GPU timeline recorder (Timeline.cpp), a debug tool that records D3D11/D3D12 fence and
// timestamp events for offline analysis.
// Every hook starts with TlHot() (one relaxed atomic load) and returns at once unless a recording is armed / running / draining:
// nothing is created, queried or written while idle. Render-thread only (except the RtDebugTimeline* exports, main thread).
#pragma once
#include "RtInternal.h"
#include <atomic>

namespace rt {

// g_tlHot bits: kTlHotRec while a recording is ARMED, RECORDING or DRAINING; kTlHotPost while the post-chain timer is on
// (1.5, RtDebugPostTimes: per-stage D3D11 timestamps of the game's post chain, window means for [stats]).
// TlHot() = any bit (Exports.cpp routes RT_EVENT_TL_MARK only then); the recorder hooks below test kTlHotRec themselves.
constexpr int kTlHotRec = 1, kTlHotPost = 2;
extern std::atomic<int> g_tlHot;
inline bool TlHot() { return g_tlHot.load(std::memory_order_relaxed) != 0; }
inline bool TlRec() { return (g_tlHot.load(std::memory_order_relaxed) & kTlHotRec) != 0; }

// Event kinds: D3D11 timestamp events carry a GPU tick, D3D12 queue operations only the CPU time.
enum TlKind : int {
    TLK_MARK = 0,       // D3D11 timestamp at a mark (host RT_EVENT_TL_MARK id, or a native TLM_* point)
    TLK_SIG11 = 1,      // D3D11 timestamp right before ctx11->Signal(fence, value)
    TLK_WAIT11_B = 2,   // D3D11 timestamp right before ctx11->Wait(fence, value)
    TLK_WAIT11_E = 3,   // D3D11 timestamp right after it (the GPU passes it once the value is signalled)
    TLK_SIG12 = 4,      // CPU: queue->Signal(fence, value) issued (GPU time = end of the list submitted before it)
    TLK_WAIT12 = 5      // CPU: queue->Wait(fence, value) issued (GPU time = begin of the next list)
};
// Native mark ids (host ids are 1..199; 1 = FRAME_END closes a frame).
enum TlNativeMark : int {
    TLM_E1_BEGIN = 200, TLM_E1_COPIED = 201, TLM_E1_END = 202,   // FRAME_BEGIN: entry, after the input copies, after lists A/B went out
    TLM_E2_BEGIN = 203, TLM_E2_END = 204,                        // SUN_WAIT: around the D3D11 wait for list A
    TLM_E3_BEGIN = 205, TLM_E3_END = 206                         // FRAME_END: entry, after the wait for list C + colour copy-out
};

// Host mark ids of the post-chain timer (1.5; RT_EVENT_TL_MARK data, also recorded by a running timeline):
// begin / end pairs, one pair per stage of RtPostTimes (ToastRT.h RT_POST_*). FSR 4 keeps the timeline's ids 10 / 11.
enum TlPostMark : int {
    TLP_FSR_BEGIN = 10, TLP_FSR_END = 11,        // FsrFrame.Upscale around FSR 4's dispatch (the timeline's fsr_before / fsr_after)
    TLP_FIRST = 20,                              // 20 post_begin (camera AfterForwardAlpha) .. 21 post_end (camera AfterImageEffects)
    TLP_LAST = 41                                // 22..41: stage pairs 2..11 (22/23 TOD_Scattering .. 34/35 SSAAImpl; 36..41 reserved)
};

void TlMarkEvent(void* data);                     // RT_EVENT_TL_MARK (Exports.cpp RenderEventEntry, under Guarded)
void TlMark(int id);                              // native marks (Frame.cpp)
void TlD11Fence(int kind, uint64_t v);            // Device.cpp: Signal11 / Wait11 (D3D11 timestamp + value)
void TlD12Fence(int kind, uint64_t v);            // Device.cpp: Signal12 / Wait12 (CPU time + value)
void TlListBegin(ID3D12GraphicsCommandList* cl, int li);   // Frame.cpp BeginList, after Reset (li 0 A, 1 B, 2 C)
void TlListEnd(ID3D12GraphicsCommandList* cl, int li);     // Frame.cpp SubmitList, before Close
void TlListSubmitted(int li, uint64_t signalValue);        // Frame.cpp SubmitList, after the signal (0 = not executed)
void TlFrameSlot(int slot);                       // Frame.cpp FrameBegin, after ReadSlotTimings: this slot's use is in the current frame
void TlSlotStages(int slot, const uint64_t* q, int nq, uint32_t ranStages, uint32_t lists);   // Frame.cpp ReadSlotTimings
void TlShutdown();                                // Frame.cpp FramePipelinesRelease (device about to go): drop everything

} // namespace rt
