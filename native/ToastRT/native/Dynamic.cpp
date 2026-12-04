// Dynamic.cpp - per-frame updates of dynamic instances (characters, corpses, doors) and the TLAS refit / rebuild.
//
//   RtSceneUpdateInstances (main thread): stages updates, the latest per instance wins (TRANSFORM and MASK merge
//     separately, so a mask-only update after a transform keeps the transform). -22 bad arguments, -1 an index outside the
//     committed hand-over (nothing staged then).
//   DynamicRecord (render thread, list A inside the RT_STAGE_SCENE_UPDATE stamps, only with a READY scene and RT_FF_DYNAMIC):
//     takes <= RT_MAX_DYN_UPDATES staged updates (the rest wait for the next frame), applies them to the scene's CPU mirror of
//     the instance descs (kept by Scene.cpp), copies the changed rows (runs; gaps of <= kGap unchanged rows are copied along to
//     save CopyBufferRegion calls) through this slot's UPLOAD ring region into instDescs, then refits the TLAS in place
//     (PERFORM_UPDATE) or rebuilds it into the same buffer. Rebuild when:
//       - gpu.dyn.y = N > 0 frames passed since the last rebuild and anything changed since (host setting "TLAS rebuild
//         every N frames"),
//       - gpu.dyn.z > 0.5 (requested by the host, e.g. after the big first door catch-up),
//       - N > 0 and an instance moved more than kDriftM from where it was at the last (re)build: refits keep the BVH's
//         topology, so far-travelling proxies bloat its boxes and slow every trace down; characters walking 0.1 m/frame
//         then cause a rebuild about every 10 frames,
//       - more than kManyRows DOOR rows (mask RT_MASK_DOOR) changed this frame: a big jump of world geometry such as the
//         first-frame door catch-up after DoorRandomizer (characters move a little every frame: refits are right there),
//       - an instance whose mask was 0 at the last (re)build gets a non-zero mask ("unhide"): drivers may treat mask-0
//         instances as inactive at build time, and an update cannot re-activate an inactive instance. Costs one rebuild
//         when a character enters the pool.
//     Records nothing when nothing changed and no rebuild is due.
//   DynamicSceneReset: RtSceneBegin (main thread) and SceneRelease (render thread): drops the staging under its lock; the
//     render-side state follows SceneGeneration() (a new READY re-initialises it).
//   Skinned characters: Skin.cpp sets its slot rows through DynamicSkinRow (transform, mask, BLAS address) right before
//     DynamicRecord of the same frame; a changed BLAS address forces a rebuild ("skin" in the log line), and DynamicSkinRefit
//     asks for a TLAS update in a frame where only a slot BLAS changed (refitted in place).
#include "RtInternal.h"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <mutex>
#include <vector>

namespace rt {
// Defined in Scene.cpp; private to Scene.cpp and Dynamic.cpp (not part of RtInternal.h)
D3D12_RAYTRACING_INSTANCE_DESC* SceneW4cMirror(uint32_t& n);   // render thread
int32_t SceneW4cInstanceCount();                               // main thread (takes the scene lock)
uint32_t SceneGeneration();

namespace {
constexpr uint32_t kRingRows = 2u * RT_MAX_DYN_UPDATES;   // rows per ring slot (exact runs always fit: <= RT_MAX_DYN_UPDATES)
constexpr uint32_t kGap = 8;                              // unchanged rows copied along to merge two runs
constexpr uint32_t kManyRows = 256;                       // door rows changed in one frame above which we rebuild
constexpr float kDriftM = 1.0f;                           // metres an instance may travel between rebuilds
constexpr uint64_t kRowBytes = sizeof(D3D12_RAYTRACING_INSTANCE_DESC);
static_assert(kRowBytes == 64 && sizeof(RtInstanceUpdate) == 64, "row sizes");

// ---- staging (main thread writes, render thread takes; g_stMx) ----------------------------------------------------
std::mutex g_stMx;
std::vector<RtInstanceUpdate> g_pend;      // staging order
std::vector<int32_t> g_pendOf;             // instance -> index in g_pend, -1
uint32_t g_stagedPeak = 0;                 // under g_stMx

// ---- render thread ---------------------------------------------------------------------------------------------------
ComPtr<ID3D12Resource> g_ring;
uint8_t* g_ringPtr = nullptr;
int64_t g_ringBytes = 0;
ID3D12GraphicsCommandList* g_clRaw = nullptr;
ComPtr<ID3D12GraphicsCommandList4> g_cl4;
std::vector<RtInstanceUpdate> g_take;
std::vector<uint32_t> g_dirtyRows;
std::vector<uint8_t> g_dirty, g_zeroAtBuild;
std::vector<float> g_posAtBuild;           // translation of every row at the last (re)build
float g_drift2 = 0.f;                      // largest squared travel since then (rows updated since)
uint32_t g_gen = 0xFFFFFFFFu, g_rows = 0;
uint32_t g_sinceRebuild = 0;
bool g_changedSinceRebuild = false;
bool g_skinRebuild = false, g_skinRefit = false;   // skinned characters: set by DynamicSkinRow / DynamicSkinRefit this frame

struct Win {   // 10 s window for the log line
    uint32_t frames = 0, recorded = 0, updates = 0, updPeak = 0, rows = 0, runs = 0, refits = 0;
    uint32_t rbInterval = 0, rbForced = 0, rbMany = 0, rbUnhide = 0, rbDrift = 0, badIndex = 0, nonFinite = 0, deferredFrames = 0;
    uint32_t rbSkin = 0;   // skinned characters: a slot row got a new BLAS
    ULONGLONG t0 = 0;
} g_w;

inline bool Finite12(const float* t) { for (int i = 0; i < 12; ++i) if (!std::isfinite(t[i])) return false; return true; }

void Barrier(ID3D12GraphicsCommandList4* cl, ID3D12Resource* r, D3D12_RESOURCE_STATES a, D3D12_RESOURCE_STATES b)
{
    D3D12_RESOURCE_BARRIER br = {};
    br.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    br.Transition.pResource = r; br.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    br.Transition.StateBefore = a; br.Transition.StateAfter = b;
    cl->ResourceBarrier(1, &br);
}

void LogWindow(uint32_t pendingNow)
{
    const ULONGLONG now = GetTickCount64();
    if (!g_w.t0) { g_w.t0 = now; return; }
    if (now - g_w.t0 < 10000) return;
    uint32_t peakStaged;
    { std::lock_guard<std::mutex> lk(g_stMx); peakStaged = g_stagedPeak; g_stagedPeak = 0; }
    Log("dynamic: %u frames (%u recorded), %u updates applied (peak %u/frame, staged peak %u, %u pending now, %u frames "
        "deferred), %u rows copied in %u runs, %u refits, rebuilds %u interval / %u drift / %u asked / %u many / %u unhide / %u skin; "
        "%u bad index, %u non-finite", g_w.frames, g_w.recorded, g_w.updates, g_w.updPeak, peakStaged, pendingNow, g_w.deferredFrames,
        g_w.rows, g_w.runs, g_w.refits, g_w.rbInterval, g_w.rbDrift, g_w.rbForced, g_w.rbMany, g_w.rbUnhide, g_w.rbSkin, g_w.badIndex,
        g_w.nonFinite);
    g_w = Win(); g_w.t0 = now;
}

// A new READY scene: the mirror is the build's descs, every row clean, the masks as built.
void SyncGeneration(const D3D12_RAYTRACING_INSTANCE_DESC* mirror, uint32_t n)
{
    const uint32_t gen = SceneGeneration();
    if (gen == g_gen && n == g_rows) return;
    g_gen = gen; g_rows = n;
    g_dirty.assign(n, 0);
    g_zeroAtBuild.resize(n);
    g_posAtBuild.resize((size_t)n * 3);
    for (uint32_t r = 0; r < n; ++r) {
        g_zeroAtBuild[r] = mirror[r].InstanceMask == 0 ? 1 : 0;
        for (int k = 0; k < 3; ++k) g_posAtBuild[(size_t)r * 3 + k] = mirror[r].Transform[k][3];
    }
    g_drift2 = 0.f;
    g_dirtyRows.clear(); g_dirtyRows.reserve(RT_MAX_DYN_UPDATES);
    g_sinceRebuild = 0; g_changedSinceRebuild = false;
    g_skinRebuild = g_skinRefit = false;
}

} // namespace

// ---- skinned characters: slot rows set by Skin.cpp (render thread, before DynamicRecord of the same frame) ------------------
void DynamicSkinRow(uint32_t row, const float* t, uint32_t mask, D3D12_GPU_VIRTUAL_ADDRESS blas)
{
    uint32_t n = 0;
    D3D12_RAYTRACING_INSTANCE_DESC* mirror = SceneW4cMirror(n);
    if (!mirror || row >= n) return;
    SyncGeneration(mirror, n);
    D3D12_RAYTRACING_INSTANCE_DESC& d = mirror[row];
    bool changed = false;
    if (t && Finite12(t) && std::memcmp(d.Transform, t, 48) != 0) {
        std::memcpy(d.Transform, t, 48); changed = true;
        if (d.InstanceMask != 0 || mask != 0) {
            const float* b = &g_posAtBuild[(size_t)row * 3];
            const float dx = t[3] - b[0], dy = t[7] - b[1], dz = t[11] - b[2];
            g_drift2 = std::max(g_drift2, dx * dx + dy * dy + dz * dz);
        }
    }
    const UINT m = mask & 0xFFu;
    if (m != d.InstanceMask) {
        if (m != 0 && g_zeroAtBuild[row]) g_skinRebuild = true;   // as "unhide": an update cannot activate a row hidden at the build
        d.InstanceMask = m; changed = true;
    }
    if (blas && d.AccelerationStructure != blas) { d.AccelerationStructure = blas; g_skinRebuild = true; changed = true; }
    if (changed && !g_dirty[row]) { g_dirty[row] = 1; g_dirtyRows.push_back(row); }
}
void DynamicSkinRefit() { g_skinRefit = true; }
void DynamicSkinRebuild() { g_skinRebuild = true; }

bool DynamicCreate()
{
    const uint64_t bytes = (uint64_t)RT_RING * kRingRows * kRowBytes;
    g_ring = CreateBuffer(bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ, D3D12_RESOURCE_FLAG_NONE, "ToastRT dynamic ring");
    if (!g_ring) { Log("dynamic: upload ring (%.2f MB) could not be created: dynamic instances off", bytes / 1048576.0); return true; }
    void* p = nullptr; D3D12_RANGE none = {0, 0};
    if (FAILED(g_ring->Map(0, &none, &p)) || !p) { g_ring.Reset(); Log("dynamic: upload ring Map failed: dynamic instances off"); return true; }
    g_ringPtr = static_cast<uint8_t*>(p);
    g_ringBytes = (int64_t)bytes;
    TrackMemory("frame", g_ringBytes);
    return true;   // never fatal: without the ring DynamicRecord does nothing
}

void DynamicRelease()
{
    if (g_ring) { g_ring->Unmap(0, nullptr); g_ring.Reset(); TrackMemory("frame", -g_ringBytes); }
    g_ringPtr = nullptr; g_ringBytes = 0;
    g_cl4.Reset(); g_clRaw = nullptr;
    g_gen = 0xFFFFFFFFu; g_rows = 0;
    g_dirty.clear(); g_zeroAtBuild.clear(); g_dirtyRows.clear(); g_take.clear(); g_posAtBuild.clear(); g_drift2 = 0.f;
}

void DynamicSceneReset()
{
    std::lock_guard<std::mutex> lk(g_stMx);
    g_pend.clear();
    std::fill(g_pendOf.begin(), g_pendOf.end(), -1);
    g_pendOf.clear();
}

void DynamicRecord(ID3D12GraphicsCommandList* clIn, int slot, const RtFrameParams& p)
{
    ++g_w.frames;
    SceneTlasIo io;
    if (!g_ringPtr || !SceneTlasIoGet(io)) return;
    uint32_t n = 0;
    D3D12_RAYTRACING_INSTANCE_DESC* mirror = SceneW4cMirror(n);
    if (!mirror || n != io.numDescs || n == 0) return;
    if (clIn != g_clRaw) {
        g_cl4.Reset(); g_clRaw = clIn;
        if (FAILED(clIn->QueryInterface(IID_PPV_ARGS(&g_cl4)))) { g_cl4.Reset(); Log("dynamic: command list has no ID3D12GraphicsCommandList4"); }
    }
    ID3D12GraphicsCommandList4* cl = g_cl4.Get();
    if (!cl) return;

    SyncGeneration(mirror, n);

    // take <= RT_MAX_DYN_UPDATES staged updates (oldest first); the rest move to the front
    uint32_t pendingLeft = 0;
    {
        std::lock_guard<std::mutex> lk(g_stMx);
        const size_t k = std::min<size_t>(g_pend.size(), RT_MAX_DYN_UPDATES);
        g_take.assign(g_pend.begin(), g_pend.begin() + (ptrdiff_t)k);
        for (size_t i = 0; i < k; ++i) { const int32_t in = g_take[i].instance; if (in >= 0 && (size_t)in < g_pendOf.size()) g_pendOf[(size_t)in] = -1; }
        if (k) g_pend.erase(g_pend.begin(), g_pend.begin() + (ptrdiff_t)k);
        for (size_t i = 0; i < g_pend.size(); ++i) g_pendOf[(size_t)g_pend[i].instance] = (int32_t)i;
        pendingLeft = (uint32_t)g_pend.size();
    }
    if (pendingLeft) ++g_w.deferredFrames;

    bool unhide = false;
    for (const RtInstanceUpdate& u : g_take) {
        const int32_t row = SceneRowOfInstance(u.instance);
        if (row < 0 || (uint32_t)row >= n) { ++g_w.badIndex; continue; }
        D3D12_RAYTRACING_INSTANCE_DESC& d = mirror[row];
        bool changed = false;
        if (u.flags & RT_UPD_TRANSFORM) {
            if (!Finite12(u.transform)) ++g_w.nonFinite;
            else if (std::memcmp(d.Transform, u.transform, 48) != 0) {
                std::memcpy(d.Transform, u.transform, 48); changed = true;
                if (d.InstanceMask != 0) {
                    const float* b = &g_posAtBuild[(size_t)row * 3];
                    const float dx = u.transform[3] - b[0], dy = u.transform[7] - b[1], dz = u.transform[11] - b[2];
                    g_drift2 = std::max(g_drift2, dx * dx + dy * dy + dz * dz);
                }
            }
        }
        if (u.flags & RT_UPD_MASK) {
            const UINT m = u.mask & 0xFFu;
            if (m != d.InstanceMask) {
                if (m != 0 && g_zeroAtBuild[(size_t)row]) unhide = true;
                d.InstanceMask = m; changed = true;
            }
        }
        if (changed && !g_dirty[(size_t)row]) { g_dirty[(size_t)row] = 1; g_dirtyRows.push_back((uint32_t)row); }
    }
    g_w.updates += (uint32_t)g_take.size();
    g_w.updPeak = std::max(g_w.updPeak, (uint32_t)g_take.size());

    const float ny = p.gpu.dyn.y;
    const uint32_t every = (std::isfinite(ny) && ny >= 1.f) ? (uint32_t)std::min(ny, 1.0e6f) : 0u;
    const bool asked = std::isfinite(p.gpu.dyn.z) && p.gpu.dyn.z > 0.5f;
    uint32_t doorRows = 0;
    for (uint32_t r : g_dirtyRows) if (mirror[r].InstanceMask & RT_MASK_DOOR) ++doorRows;
    const bool many = doorRows > kManyRows;
    const bool interval = every > 0 && g_sinceRebuild + 1 >= every && (g_changedSinceRebuild || !g_dirtyRows.empty());
    const bool drift = every > 0 && g_drift2 > kDriftM * kDriftM;
    const bool skin = g_skinRebuild;                       // skinned characters: a slot row's BLAS address changed / unhidden
    const bool rebuild = asked || many || unhide || interval || drift || skin;
    const bool skinRefit = g_skinRefit;
    g_skinRebuild = g_skinRefit = false;
    if (g_dirtyRows.empty() && !rebuild && !skinRefit) { ++g_sinceRebuild; LogWindow(pendingLeft); return; }

    // rows -> this slot's ring region -> instDescs (runs)
    if (!g_dirtyRows.empty()) {
        std::sort(g_dirtyRows.begin(), g_dirtyRows.end());
        const uint64_t base = (uint64_t)(slot & (RT_RING - 1)) * kRingRows * kRowBytes;
        uint8_t* dst = g_ringPtr + base;
        Barrier(cl, io.instDescs, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COPY_DEST);
        uint32_t used = 0;   // ring rows written
        size_t i = 0;
        const size_t nd = g_dirtyRows.size();
        while (i < nd) {
            const uint32_t first = g_dirtyRows[i];
            uint32_t last = first;
            size_t j = i + 1;
            // extend the run: the next dirty row joins when the gap is small and the ring keeps room for every exact row left
            while (j < nd) {
                const uint32_t next = g_dirtyRows[j];
                const uint32_t span = next - first + 1;
                const uint32_t exactLeft = (uint32_t)(nd - j - 1);
                if (next - last - 1 > kGap || used + span + exactLeft > kRingRows) break;
                last = next; ++j;
            }
            const uint32_t count = last - first + 1;
            std::memcpy(dst + (uint64_t)used * kRowBytes, &mirror[first], (size_t)count * kRowBytes);
            cl->CopyBufferRegion(io.instDescs, (uint64_t)first * kRowBytes, g_ring.Get(), base + (uint64_t)used * kRowBytes, (uint64_t)count * kRowBytes);
            used += count;
            ++g_w.runs;
            i = j;
        }
        Barrier(cl, io.instDescs, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        g_w.rows += used;
        for (uint32_t r : g_dirtyRows) g_dirty[r] = 0;
    }

    D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC bd = {};
    bd.Inputs.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_TOP_LEVEL;
    bd.Inputs.Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE | D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_ALLOW_UPDATE;
    if (!rebuild) bd.Inputs.Flags |= D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PERFORM_UPDATE;
    bd.Inputs.NumDescs = n;
    bd.Inputs.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
    bd.Inputs.InstanceDescs = io.instDescs->GetGPUVirtualAddress();
    bd.DestAccelerationStructureData = io.tlas->GetGPUVirtualAddress();
    bd.SourceAccelerationStructureData = rebuild ? 0 : io.tlas->GetGPUVirtualAddress();
    bd.ScratchAccelerationStructureData = io.updateScratch->GetGPUVirtualAddress();
    cl->BuildRaytracingAccelerationStructure(&bd, 0, nullptr);
    D3D12_RESOURCE_BARRIER uav = {};
    uav.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV; uav.UAV.pResource = nullptr;   // TLAS + scratch
    cl->ResourceBarrier(1, &uav);
    ++g_w.recorded;

    if (rebuild) {
        if (asked) ++g_w.rbForced; else if (unhide) ++g_w.rbUnhide; else if (many) ++g_w.rbMany; else if (drift) ++g_w.rbDrift;
        else if (skin) ++g_w.rbSkin; else ++g_w.rbInterval;
        for (uint32_t r = 0; r < n; ++r) {
            g_zeroAtBuild[r] = mirror[r].InstanceMask == 0 ? 1 : 0;
            for (int k = 0; k < 3; ++k) g_posAtBuild[(size_t)r * 3 + k] = mirror[r].Transform[k][3];
        }
        g_drift2 = 0.f;
        g_sinceRebuild = 0; g_changedSinceRebuild = false;
    } else {
        ++g_w.refits;
        ++g_sinceRebuild; g_changedSinceRebuild = true;
    }
    g_dirtyRows.clear();
    LogWindow(pendingLeft);
}

} // namespace rt

extern "C" RT_API int32_t RtSceneUpdateInstances(const RtInstanceUpdate* u, int32_t count)
{
    if (count < 0 || (count > 0 && !u)) return -RT_STATUS_BAD_PARAMS;
    if (count == 0) return 0;
    try {   // no C++ exception may unwind into Mono
        const int32_t total = rt::SceneW4cInstanceCount();   // takes the scene lock (never nested in ours)
        for (int32_t i = 0; i < count; ++i) if (u[i].instance < 0 || u[i].instance >= total) return -1;
        std::lock_guard<std::mutex> lk(rt::g_stMx);
        if (rt::g_pendOf.size() < (size_t)total) rt::g_pendOf.resize((size_t)total, -1);
        for (int32_t i = 0; i < count; ++i) {
            const RtInstanceUpdate& x = u[i];
            int32_t& at = rt::g_pendOf[(size_t)x.instance];
            if (at < 0) { at = (int32_t)rt::g_pend.size(); rt::g_pend.push_back(x); continue; }
            RtInstanceUpdate& y = rt::g_pend[(size_t)at];   // merge: latest transform / latest mask win separately
            if (x.flags & RT_UPD_TRANSFORM) std::memcpy(y.transform, x.transform, sizeof(y.transform));
            if (x.flags & RT_UPD_MASK) y.mask = x.mask;
            y.flags |= x.flags & (RT_UPD_TRANSFORM | RT_UPD_MASK);
        }
        rt::g_stagedPeak = std::max(rt::g_stagedPeak, (uint32_t)rt::g_pend.size());
        return count;
    } catch (...) { return -1; }
}
