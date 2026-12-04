// Skin.cpp - skinned characters: real character, gear and view-model shapes in the ray-traced scene (ToastRT.h, "Skinned
// characters"). The DLL skins the meshes itself on its own D3D12 device and keeps one bottom-level acceleration structure
// (BLAS) per slot row, refitted when the pose changes.
//
//   Exports (main thread, never D3D): RtSkinAddMesh (copies the mesh into the staging), RtSkinReleaseMesh, RtSkinSetSlot
//     (stages a composition, returns its generation; n = -1 queries the slot state), RtSkinSubmitPose (this ring slot's poses).
//   SkinRecord (render thread, list A inside the RT_STAGE_SCENE_UPDATE stamps, before DynamicRecord):
//     1. takes the staging; a new scene generation drops every slot (the rows belong to the old scene)
//     2. meshes: D3D11 meshes are copied into a STAGING buffer and mapped with DO_NOT_WAIT on later frames (never blocks);
//        CPU data is converted into 32-byte vertex records + bind poses and copied into the mesh pool (one DEFAULT buffer,
//        first-fit allocator, grows by copying)
//     3. compositions whose meshes are ready get their static data (indices with the part's vertex base, part records,
//        palette) in one DEFAULT buffer, a root-space position buffer and a BLAS buffer
//     4. poses: CSSkin + CSSkinNormals (shaders/skin.hlsl) for every composition whose matrices changed (or that is new),
//        then a BLAS build (new composition, quality rebuild, test flag, unfreeze) or refit; a still RT_SKP_FREEZE_OK
//        composition is rebuilt once as a compacted non-updatable BLAS (two phases: build + compacted size this frame, the
//        compacting copy when the ring slot comes round again)
//     5. the slot rows (transform, mask, BLAS address) go to Dynamic.cpp (DynamicSkinRow); a BLAS refitted in place asks
//        for a TLAS update (DynamicSkinRefit)
//   Resources that in-flight frames may still read are retired: released kRetireFrames SkinRecord calls later (the frame
//   that used them is complete by then: FrameBegin waits for a ring slot's previous use before recording it).
//   GPU time of this pass: its own timestamp pair per ring slot, logged in the "skin:" line every 10 s.
#include "RtInternal.h"
#include "DnScale.h"   // FrameShaderBlob

#include <algorithm>
#include <atomic>
#include <condition_variable>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <vector>

namespace rt {
uint32_t SceneGeneration();   // Scene.cpp
void SkinMotionShutdown();    // below (1.4 skin motion)
bool SkinMotionCreatePsos();  // below (1.4 skin motion)

namespace {

constexpr uint32_t kVtxBytes   = 32;                    // mesh vertex record (skin.hlsl)
constexpr uint32_t kBindBytes  = 48;                    // bind pose rows 0..2
constexpr uint32_t kPartBytes  = 32;                    // part record (skin.hlsl)
constexpr uint32_t kMatBytes   = 48;                    // pose matrix rows 0..2
constexpr uint64_t kRingBytes  = 8ull << 20;            // UPLOAD per ring slot: pose matrices, mesh data, composition data
constexpr uint64_t kPoolFirst  = 16ull << 20;           // mesh pool, first size
constexpr uint64_t kPoolMax    = 512ull << 20;          // mesh pool, largest size
constexpr uint64_t kMemCap     = 768ull << 20;          // hard cap of everything this file allocates (compositions refused beyond)
constexpr uint32_t kUploadVertsPerFrame = 32768;        // mesh vertices converted + uploaded per frame (render-thread time)
constexpr uint32_t kComposePerFrame     = 1;            // compositions prepared per frame (render-thread time)
constexpr uint32_t kBuildTrisPerFrame   = 100000;       // BLAS build triangles per frame (at least one build always runs)
constexpr uint32_t kRetireFrames        = RT_RING + 2;  // SkinRecord calls before a retired resource is released
constexpr uint32_t kMaxCompact          = 8;            // freeze builds (compacted size queries) per frame
constexpr uint32_t kD3D11CopiesPerFrame = 4;            // D3D11 meshes started per frame (each creates a small STAGING buffer)
constexpr uint32_t kNewBuildsPerFrame   = 1;            // new compositions built per frame (spreads BLAS build spikes)
constexpr uint64_t kScratchFirst        = 16ull << 20;  // BLAS scratch, first size (operations beyond it wait a frame)
constexpr uint64_t kAsAlign = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BYTE_ALIGNMENT;
constexpr D3D12_RESOURCE_STATES kNPSR = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
constexpr D3D12_RESOURCE_STATES kUAV  = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
constexpr D3D12_RESOURCE_STATES kCD   = D3D12_RESOURCE_STATE_COPY_DEST;
constexpr D3D12_RESOURCE_STATES kCS   = D3D12_RESOURCE_STATE_COPY_SOURCE;
constexpr D3D12_RESOURCE_STATES kAS   = D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE;
constexpr uint32_t kPartRigid = 0x1u, kPartBind = 0x2u;   // skin.hlsl SK_PART_*
constexpr const char* kGroup = "skin";

inline uint64_t AlignUp(uint64_t v, uint64_t a) { return (v + a - 1) / a * a; }
inline double ToMB(uint64_t b) { return double(b) / 1048576.0; }
double ClockMs() { LARGE_INTEGER f, c; QueryPerformanceFrequency(&f); QueryPerformanceCounter(&c); return double(c.QuadPart) * 1000.0 / double(f.QuadPart); }
bool Finite(const float* v, int n) { for (int i = 0; i < n; ++i) if (!std::isfinite(v[i])) return false; return true; }

float HalfToFloat(uint16_t h)   // = Scene.cpp
{
    uint32_t s = (h >> 15) & 1u, e = (h >> 10) & 0x1Fu, m = h & 0x3FFu, f;
    if (e == 0) {
        if (m == 0) f = s << 31;
        else { uint32_t ee = 113; while (!(m & 0x400u)) { m <<= 1; --ee; } m &= 0x3FFu; f = (s << 31) | (ee << 23) | (m << 13); }
    } else if (e == 31) f = (s << 31) | 0x7F800000u | (m << 13);
    else f = (s << 31) | ((e + 112u) << 23) | (m << 13);
    float r; std::memcpy(&r, &f, 4); return r;
}

// ---- main-thread staging (g_mx) -------------------------------------------------------------------------------------
struct StagedMesh {
    int32_t id = -1; uint32_t flags = 0; uint32_t vc = 0; int32_t bones = 0;
    std::vector<float> pos; std::vector<uint32_t> idx; std::vector<uint8_t> bw; std::vector<float> bind;
    IUnknown* vb = nullptr; IUnknown* ib = nullptr; RtMeshDesc d11 = {}; std::vector<RtSubmeshDesc> subs;
};
struct SlotCmd { int32_t slot = -1, row = -1, gen = 0; uint32_t flags = 0; std::vector<RtSkinPart> parts; std::vector<uint16_t> pal; };
struct PoseStage { std::vector<RtSkinPose> poses; std::vector<float> mats; bool fresh = false; };

std::mutex g_mx;
std::vector<StagedMesh> g_stMeshes;
std::vector<int32_t> g_stRelease;
std::vector<SlotCmd> g_stCmds;
PoseStage g_stPose[RT_RING];
int32_t g_nextMesh = 0, g_nextGen = 0;
int32_t g_newest[RT_SKIN_MAX_SLOTS] = {};               // newest generation set per slot (0 = cleared / never set)
bool g_resetAsked = false;                              // RtSceneBegin: the render side drops its slots at the next SkinRecord
std::atomic<int32_t> g_shownGen[RT_SKIN_MAX_SLOTS];     // render thread -> query: generation in the TLAS (0 = none)
std::atomic<int32_t> g_failGen[RT_SKIN_MAX_SLOTS];      // render thread -> query: newest refused generation
std::atomic<bool> g_disabled{false};                    // the pipeline could not be created: every composition fails

// ---- render thread: resources ----------------------------------------------------------------------------------------
// No D3D12 resource is ever created on the render thread: every buffer comes from the allocation worker (below), which
// keeps headroom in each pool. A composition that finds no room waits a frame (its capsules stay), it never waits for a
// CreateCommittedResource.
struct Buf {
    ComPtr<ID3D12Resource> r; uint64_t bytes = 0; D3D12_RESOURCE_STATES st = D3D12_RESOURCE_STATE_COMMON;
    D3D12_GPU_VIRTUAL_ADDRESS Va() const { return r ? r->GetGPUVirtualAddress() : 0; }
};
std::atomic<uint64_t> g_mem{0};                         // bytes of every buffer this file owns (worker adds, render thread frees)
uint64_t g_memBlasUsed = 0;                             // BLAS bytes in use (render thread)

// First-fit byte ranges with coalescing.
struct Ranges {
    std::map<uint64_t, uint64_t> free; uint64_t used = 0, cap = 0;
    bool Alloc(uint64_t bytes, uint64_t align, uint64_t& off)
    {
        for (auto it = free.begin(); it != free.end(); ++it) {
            const uint64_t a = AlignUp(it->first, align), pad = a - it->first;
            if (it->second < pad + bytes) continue;
            const uint64_t start = it->first, size = it->second;
            free.erase(it);
            if (pad) free[start] = pad;
            if (size - pad - bytes) free[a + bytes] = size - pad - bytes;
            used += bytes; off = a;
            return true;
        }
        return false;
    }
    void Free(uint64_t off, uint64_t bytes)
    {
        if (!bytes) return;
        used -= std::min(used, bytes);
        auto it = free.emplace(off, bytes).first;
        auto nx = std::next(it);
        if (nx != free.end() && it->first + it->second == nx->first) { it->second += nx->second; free.erase(nx); }
        if (it != free.begin()) { auto pv = std::prev(it); if (pv->first + pv->second == it->first) { pv->second += it->second; free.erase(it); } }
    }
    void Add(uint64_t off, uint64_t bytes) { used += bytes; Free(off, bytes); }   // new free space (capacity grew)
    uint64_t FreeBytes() const { return cap - std::min(cap, used); }
};

// Chunked pools (positions, composition data, BLAS): DEFAULT buffers of a fixed size; a range never moves, so its GPU
// address stays valid for the composition's life. A new chunk is asked for when a pool's free space drops below its
// headroom (positions / data 2 MB of 8 MB chunks, BLAS 16 MB of 64 MB chunks: about one largest composition each), so the
// next compositions normally find room without waiting. Medium (~11 shapes of ~25k triangles) fits the first chunks.
enum WKind { W_POS = 0, W_STAT, W_AS, W_SCRATCH, W_MESH, W_FIXED, W_KINDS };
struct Chunk { Buf b; Ranges rg; };
struct SubPool {
    WKind kind; const char* name; uint64_t chunkBytes, headroom, align; D3D12_RESOURCE_STATES st0; D3D12_RESOURCE_FLAGS flags;
    std::vector<std::unique_ptr<Chunk>> ch;
};
SubPool g_posPool  = {W_POS,  "ToastRT skin positions",        8ull << 20,  2ull << 20,  256, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE,
                      D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, {}};
SubPool g_statPool = {W_STAT, "ToastRT skin composition data", 8ull << 20,  2ull << 20,  256, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE,
                      D3D12_RESOURCE_FLAG_NONE, {}};
SubPool g_asPool   = {W_AS,   "ToastRT skin BLAS",             64ull << 20, 16ull << 20, D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BYTE_ALIGNMENT,
                      D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, {}};
SubPool* const g_subPools[3] = {&g_posPool, &g_statPool, &g_asPool};
struct Sub {
    SubPool* p = nullptr; int c = -1; uint64_t off = 0, bytes = 0;
    bool Ok() const { return p && c >= 0; }
    Buf& B() const { return p->ch[(size_t)c]->b; }
    D3D12_GPU_VIRTUAL_ADDRESS Va() const { return Ok() ? B().Va() + off : 0; }
};

// ---- allocation worker ----------------------------------------------------------------------------------------------
// One thread that creates buffers (CreateCommittedResource is free-threaded) and hands them to the render thread, which
// adopts them at the start of SkinRecord. One request per kind at a time.
struct WDone { WKind kind; Buf b[5]; void* map[5] = {}; ComPtr<ID3D12QueryHeap> qh; bool ok = false; };
std::thread g_worker;
std::mutex g_wmx;
std::condition_variable g_wcv;
bool g_wquit = false;
uint64_t g_wreq[W_KINDS] = {};                          // bytes asked per kind (0 = none), under g_wmx
bool g_wbusy[W_KINDS] = {};                             // asked and not adopted yet (render thread)
std::vector<WDone> g_wdone;                             // under g_wmx
uint64_t g_frame = 0;                                   // SkinRecord calls
bool g_wfailed[W_KINDS] = {};                           // the last request of a kind failed (memory cap / out of memory)
uint64_t g_wfailFrame[W_KINDS] = {};

bool WorkerMake(Buf& b, uint64_t bytes, D3D12_HEAP_TYPE heap, D3D12_RESOURCE_STATES st, D3D12_RESOURCE_FLAGS fl, const char* name)
{
    bytes = AlignUp(std::max<uint64_t>(bytes, 256), 256);
    if (g_mem.load() + bytes > kMemCap) { Log("skin: %s (%.0f MB) not created: skin memory cap %.0f MB", name, ToMB(bytes), ToMB(kMemCap)); return false; }
    b.r = CreateBuffer(bytes, heap, st, fl, name);
    if (!b.r) return false;
    b.bytes = bytes; b.st = st;
    g_mem += bytes;
    TrackMemory(kGroup, (int64_t)bytes);
    return true;
}
void WorkerBody(WKind k, uint64_t bytes, WDone& d)
{
    d.kind = k;
    switch (k) {
    case W_POS: case W_STAT: case W_AS: {
        SubPool& p = *g_subPools[k];
        d.ok = WorkerMake(d.b[0], std::max(p.chunkBytes, bytes), D3D12_HEAP_TYPE_DEFAULT, p.st0, p.flags, p.name);
        break;
    }
    case W_SCRATCH:
        d.ok = WorkerMake(d.b[0], bytes, D3D12_HEAP_TYPE_DEFAULT, kUAV, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, "ToastRT skin BLAS scratch");
        break;
    case W_MESH:
        d.ok = WorkerMake(d.b[0], bytes, D3D12_HEAP_TYPE_DEFAULT, kCD, D3D12_RESOURCE_FLAG_NONE, "ToastRT skin mesh pool");
        break;
    case W_FIXED: {   // upload ring, timestamp readback + query heap, compacted-size postbuild + readback
        ID3D12Device5* dev = G().d12.Get();
        D3D12_RANGE none = {0, 0};
        d.ok = dev && WorkerMake(d.b[0], kRingBytes * RT_RING, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ, D3D12_RESOURCE_FLAG_NONE, "ToastRT skin upload ring") &&
               SUCCEEDED(d.b[0].r->Map(0, &none, &d.map[0])) && d.map[0];
        if (!d.ok) break;
        D3D12_QUERY_HEAP_DESC qd = {}; qd.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP; qd.Count = RT_RING * 2;
        if (SUCCEEDED(dev->CreateQueryHeap(&qd, IID_PPV_ARGS(&d.qh))) &&
            WorkerMake(d.b[1], RT_RING * 16, D3D12_HEAP_TYPE_READBACK, kCD, D3D12_RESOURCE_FLAG_NONE, "ToastRT skin timestamps")) {
            D3D12_RANGE r = {0, RT_RING * 16};
            if (FAILED(d.b[1].r->Map(0, &r, &d.map[1]))) d.map[1] = nullptr;
        }
        if (WorkerMake(d.b[2], RT_RING * kMaxCompact * 8, D3D12_HEAP_TYPE_DEFAULT, kUAV, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, "ToastRT skin postbuild") &&
            WorkerMake(d.b[3], RT_RING * kMaxCompact * 8, D3D12_HEAP_TYPE_READBACK, kCD, D3D12_RESOURCE_FLAG_NONE, "ToastRT skin postbuild readback")) {
            D3D12_RANGE r = {0, RT_RING * kMaxCompact * 8};
            if (FAILED(d.b[3].r->Map(0, &r, &d.map[3]))) d.map[3] = nullptr;
        }
        break;
    }
    default: break;
    }
}
void WorkerLoop()
{
    for (;;) {
        WKind k = W_KINDS; uint64_t bytes = 0;
        {
            std::unique_lock<std::mutex> lk(g_wmx);
            g_wcv.wait(lk, [] { if (g_wquit) return true; for (uint64_t r : g_wreq) if (r) return true; return false; });
            if (g_wquit) return;
            for (int i = 0; i < W_KINDS; ++i) if (g_wreq[i]) { k = (WKind)i; bytes = g_wreq[i]; g_wreq[i] = 0; break; }
        }
        WDone d;
        WorkerBody(k, bytes, d);
        std::lock_guard<std::mutex> lk(g_wmx);
        g_wdone.push_back(std::move(d));
    }
}
void Ask(WKind k, uint64_t bytes)   // render thread
{
    if (g_wbusy[k] || !g_worker.joinable()) return;
    if (g_wfailed[k]) { if (g_frame < g_wfailFrame[k] + 600) return; g_wfailed[k] = false; }   // retried every 600 frames
    g_wbusy[k] = true;
    { std::lock_guard<std::mutex> lk(g_wmx); g_wreq[k] = std::max<uint64_t>(bytes, 1); }
    g_wcv.notify_one();
}

// Sub-allocation from a chunked pool. false = no room: a chunk has been asked for (the caller tries again later).
bool SubAlloc(SubPool& p, uint64_t bytes, Sub& s)
{
    bytes = AlignUp(std::max<uint64_t>(bytes, 16), p.align);
    s = Sub();
    uint64_t freeAll = 0;
    for (size_t i = 0; i < p.ch.size(); ++i) {
        uint64_t off;
        if (!s.Ok() && p.ch[i]->rg.Alloc(bytes, p.align, off)) { s.p = &p; s.c = (int)i; s.off = off; s.bytes = bytes; }
        freeAll += p.ch[i]->rg.FreeBytes();
    }
    if (!s.Ok() || freeAll < p.headroom) Ask(p.kind, std::max(p.chunkBytes, bytes));
    return s.Ok();
}
void SubFreeNow(Sub& s) { if (s.Ok()) s.p->ch[(size_t)s.c]->rg.Free(s.off, s.bytes); s = Sub(); }

// Retired resources: released / handed back kRetireFrames SkinRecord calls later.
struct Garbage { uint64_t frame = 0; Buf whole; Sub sub; bool blas = false; int64_t meshOff = -1; uint64_t meshBytes = 0; };
std::vector<Garbage> g_garbage;
void RetireSub(Sub& s, bool blas = false) { if (s.Ok()) { Garbage g; g.frame = g_frame; g.sub = s; g.blas = blas; g_garbage.push_back(g); } s = Sub(); }
void RetireWhole(Buf& b) { if (b.r) { Garbage g; g.frame = g_frame; g.whole = b; g_garbage.push_back(g); } b = Buf(); }
void FreeWholeNow(Buf& b) { if (b.r) { g_mem -= std::min(g_mem.load(), b.bytes); TrackMemory(kGroup, -(int64_t)b.bytes); } b = Buf(); }

// Mesh pool: one DEFAULT buffer (the skin kernel reads every mesh through one root SRV); grows by a worker-made larger
// buffer that the render thread fills with a GPU copy of the old one.
struct MeshPool { Buf b; Ranges rg; } g_pool;
void FreeNow(Garbage& g)
{
    if (g.meshOff >= 0) g_pool.rg.Free((uint64_t)g.meshOff, g.meshBytes);
    if (g.sub.Ok()) { if (g.blas) g_memBlasUsed -= std::min(g_memBlasUsed, g.sub.bytes); SubFreeNow(g.sub); }
    FreeWholeNow(g.whole);
}
void ProcessGarbage(bool all)
{
    size_t k = 0;
    for (size_t i = 0; i < g_garbage.size(); ++i) {
        if (all || g_frame >= g_garbage[i].frame + kRetireFrames) FreeNow(g_garbage[i]);
        else g_garbage[k++] = std::move(g_garbage[i]);
    }
    g_garbage.resize(k);
}
void RetireMeshRange(uint64_t off, uint64_t bytes) { Garbage g; g.frame = g_frame; g.meshOff = (int64_t)off; g.meshBytes = bytes; g_garbage.push_back(g); }

// Meshes (render thread).
struct Mesh {
    int32_t id = -1; uint32_t flags = 0; uint32_t vc = 0, tc = 0; int32_t bones = 0;
    enum State { WAIT_D3D11, CPU_READY, READY, FAILED } st = CPU_READY;
    std::vector<float> pos; std::vector<uint32_t> idx; std::vector<uint8_t> bw; std::vector<float> bind;
    // D3D11 path
    IUnknown* vb = nullptr; IUnknown* ib = nullptr; RtMeshDesc d11 = {}; std::vector<RtSubmeshDesc> subs;
    ComPtr<ID3D11Buffer> stage11; uint64_t vbOff = 0, vbBytes = 0, ibFirst = 0, ibBytes = 0; bool copied = false;
    uint32_t frames = 0, maps = 0, blocking = 0;
    // pool
    int64_t vtxOff = -1, bindOff = -1; uint64_t vtxBytes = 0, bindBytes = 0;
    int refs = 0; bool released = false;
    // 1.4 (skin motion box): the largest |p| (rigid use: position about the part's matrix) and, per mesh bone, the largest
    // |bind x p| (or |p| without bind poses) of the finite vertices weighted to it; -1 = no vertex uses the bone (UploadMesh)
    float rigidR = 0.f; std::vector<float> boneR;
    void DropRefs() { if (vb) { vb->Release(); vb = nullptr; } if (ib) { ib->Release(); ib = nullptr; } }
};
std::unordered_map<int32_t, std::unique_ptr<Mesh>> g_meshes;

// Compositions.
struct Comp {
    int32_t gen = 0; uint32_t flags = 0, mask = RT_MASK_CHARACTER, weights = 4, maxPal = 0;
    std::vector<RtSkinPart> parts; std::vector<uint16_t> pal; std::vector<int32_t> meshRefs;
    bool failed = false, composed = false, built = false, updatable = true, frozen = false;
    uint32_t vc = 0, tc = 0, ngeo = 0, nparts = 0;
    uint32_t geoTri[RT_SKIN_MAX_SLOT_GEOMS] = {}, geoCnt[RT_SKIN_MAX_SLOT_GEOMS] = {};
    float geoCol[RT_SKIN_MAX_SLOT_GEOMS][3] = {};
    Sub stat, pos, blas, compTemp;
    uint32_t partOff = 0, palOff = 0;
    std::vector<D3D12_RAYTRACING_GEOMETRY_DESC> geo;
    D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO preUpd = {};
    // pose
    bool havePose = false, poseNew = false, matsChanged = false, freezeOk = false;
    float root[12] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0};
    uint32_t poseMask = 0;
    std::vector<float> mats, buildT;
    uint32_t still = 0;
    bool drift = false;
    int compRing = -1; uint32_t compIdx = 0;
    // 1.4 (skin motion box): per palette entry the largest vertex distance from that matrix's origin (-1 = unused;
    // Compose), the root-space box of the positions the last skin dispatch wrote (SkinBound), and that dispatch's frame
    std::vector<float> palR;
    float bmin[3] = {}, bmax[3] = {};
    bool haveBound = false;
    uint64_t skinFrame = 0;
};
struct SlotState { std::unique_ptr<Comp> cur, next; };
SlotState g_slots[RT_SKIN_MAX_SLOTS];
uint32_t g_sceneGen = 0xFFFFFFFFu;
uint32_t g_lastDriftBatch = 0;
bool g_meshesPending = false;                           // some mesh is not READY / FAILED yet (scan the map)

void DestroyMesh(Mesh& m, bool now);
void ReleaseComp(std::unique_ptr<Comp>& c, bool now)
{
    if (!c) return;
    if (c->blas.Ok()) g_memBlasUsed -= std::min(g_memBlasUsed, now ? c->blas.bytes : 0);
    if (now) { SubFreeNow(c->stat); SubFreeNow(c->pos); SubFreeNow(c->blas); SubFreeNow(c->compTemp); }
    else { RetireSub(c->stat); RetireSub(c->pos); RetireSub(c->blas, true); RetireSub(c->compTemp); }
    for (int32_t id : c->meshRefs) {
        auto it = g_meshes.find(id);
        if (it == g_meshes.end()) continue;
        Mesh& m = *it->second;
        if (--m.refs <= 0 && m.released) { DestroyMesh(m, now); g_meshes.erase(it); }
    }
    c.reset();
}
void DestroyMesh(Mesh& m, bool now)
{
    m.DropRefs();
    if (m.stage11) m.stage11.Reset();
    if (m.vtxOff >= 0) { if (now) g_pool.rg.Free((uint64_t)m.vtxOff, AlignUp(m.vtxBytes, 16)); else RetireMeshRange((uint64_t)m.vtxOff, AlignUp(m.vtxBytes, 16)); m.vtxOff = -1; }
    if (m.bindOff >= 0) { if (now) g_pool.rg.Free((uint64_t)m.bindOff, AlignUp(m.bindBytes, 16)); else RetireMeshRange((uint64_t)m.bindOff, AlignUp(m.bindBytes, 16)); m.bindOff = -1; }
}

// Pipeline + fixed resources (made by the worker).
ComPtr<ID3D12RootSignature> g_rs;
ComPtr<ID3D12PipelineState> g_psoSkin, g_psoNormals;
bool g_fixedReady = false, g_fixedFailed = false;
Buf g_ring; uint8_t* g_ringPtr = nullptr; uint64_t g_ringUsed = 0; int g_ringSlot = 0;
ComPtr<ID3D12QueryHeap> g_qheap;
Buf g_qread; const uint64_t* g_qreadPtr = nullptr; bool g_qPending[RT_RING] = {};
Buf g_post, g_postRead; const uint64_t* g_postReadPtr = nullptr;
Buf g_scratch;
ID3D12GraphicsCommandList* g_clRaw = nullptr; ComPtr<ID3D12GraphicsCommandList4> g_cl4;

// 10 s window
struct Win {
    uint32_t frames = 0, timed = 0, refits = 0, rbNew = 0, rbDrift = 0, rbUnfreeze = 0, rbDebug = 0, freezes = 0, failures = 0, waits = 0;
    double gpuSum = 0, gpuMax = 0, cpuSum = 0, cpuMax = 0, cpuSteadySum = 0, cpuSteadyMax = 0;
    uint32_t steady = 0;   // frames without a new mesh, composition or build
    ULONGLONG t0 = 0;
} g_w;
uint32_t g_builtLogs = 0;
constexpr uint32_t kBuiltLogs = 1000;                 // "built" lines per scene before they go to the verbose log

struct Bar {
    std::vector<D3D12_RESOURCE_BARRIER> v;
    void T(Buf& b, D3D12_RESOURCE_STATES to)
    {
        if (!b.r || b.st == to) return;
        D3D12_RESOURCE_BARRIER x = {};
        x.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION; x.Transition.pResource = b.r.Get();
        x.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES; x.Transition.StateBefore = b.st; x.Transition.StateAfter = to;
        v.push_back(x); b.st = to;
    }
    void T(ID3D12Resource* r, D3D12_RESOURCE_STATES a, D3D12_RESOURCE_STATES to)
    {
        if (!r || a == to) return;
        D3D12_RESOURCE_BARRIER x = {};
        x.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION; x.Transition.pResource = r;
        x.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES; x.Transition.StateBefore = a; x.Transition.StateAfter = to;
        v.push_back(x);
    }
    void U() { D3D12_RESOURCE_BARRIER x = {}; x.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV; x.UAV.pResource = nullptr; v.push_back(x); }
    void Flush(ID3D12GraphicsCommandList* cl) { if (!v.empty()) cl->ResourceBarrier((UINT)v.size(), v.data()); v.clear(); }
};

// The root signature and PSOs (SkinCreate, at INIT: the driver compiles them there, not at the first frame of a raid).
bool EnsurePsos()
{
    if (g_psoSkin && g_psoNormals) return true;
    ID3D12Device5* dev = G().d12.Get();
    size_t n1 = 0, n2 = 0;
    const void* b1 = FrameShaderBlob("skin_CSSkin", &n1);
    const void* b2 = FrameShaderBlob("skin_CSSkinNormals", &n2);
    HRESULT hr = E_FAIL;
    if (dev && b1 && b2) {
        hr = dev->CreateRootSignature(0, b1, n1, IID_PPV_ARGS(&g_rs));
        D3D12_COMPUTE_PIPELINE_STATE_DESC d = {};
        d.pRootSignature = g_rs.Get();
        if (SUCCEEDED(hr)) { d.CS.pShaderBytecode = b1; d.CS.BytecodeLength = n1; hr = dev->CreateComputePipelineState(&d, IID_PPV_ARGS(&g_psoSkin)); }
        if (SUCCEEDED(hr)) { d.CS.pShaderBytecode = b2; d.CS.BytecodeLength = n2; hr = dev->CreateComputePipelineState(&d, IID_PPV_ARGS(&g_psoNormals)); }
    }
    if (FAILED(hr)) {
        Log("skin: pipeline creation failed (0x%08lx, kernels %s): real character shapes off, capsules stay", (unsigned long)hr, (b1 && b2) ? "found" : "MISSING");
        g_rs.Reset(); g_psoSkin.Reset(); g_psoNormals.Reset();
        g_disabled.store(true);
        return false;
    }
    return true;
}

// Takes what the worker made (render thread, start of SkinRecord). The mesh pool swap records a copy into cl.
void AdoptWorker(ID3D12GraphicsCommandList* cl, std::vector<D3D12_RESOURCE_BARRIER>& pre)
{
    std::vector<WDone> done;
    { std::lock_guard<std::mutex> lk(g_wmx); done.swap(g_wdone); }
    for (WDone& d : done) {
        g_wbusy[d.kind] = false;
        if (!d.ok) {
            g_wfailed[d.kind] = true; g_wfailFrame[d.kind] = g_frame;
            for (Buf& b : d.b) FreeWholeNow(b);
            if (d.kind == W_FIXED) { g_fixedFailed = true; Log("skin: upload ring could not be created: real character shapes off, capsules stay"); g_disabled.store(true); }
            continue;
        }
        switch (d.kind) {
        case W_POS: case W_STAT: case W_AS: {
            SubPool& p = *g_subPools[d.kind];
            std::unique_ptr<Chunk> c(new Chunk());
            c->b = d.b[0]; c->rg.cap = c->b.bytes; c->rg.Add(0, c->b.bytes);
            p.ch.push_back(std::move(c));
            LogV("skin: %s chunk %zu (%.0f MB)", p.name, p.ch.size(), ToMB(d.b[0].bytes));
            break;
        }
        case W_SCRATCH: RetireWhole(g_scratch); g_scratch = d.b[0]; break;
        case W_MESH: {
            Buf nb = d.b[0];
            if (g_pool.b.r) {   // copy the old pool into the new one, then retire it
                Bar bar; bar.T(g_pool.b, kCS); bar.T(nb, kCD); bar.Flush(cl);
                cl->CopyBufferRegion(nb.r.Get(), 0, g_pool.b.r.Get(), 0, g_pool.b.bytes);
                const uint64_t oldCap = g_pool.b.bytes;
                RetireWhole(g_pool.b);
                g_pool.b = nb; g_pool.rg.cap = nb.bytes; g_pool.rg.Add(oldCap, nb.bytes - oldCap);
            } else { g_pool.b = nb; g_pool.rg = Ranges(); g_pool.rg.cap = nb.bytes; g_pool.rg.Add(0, nb.bytes); }
            break;
        }
        case W_FIXED:
            g_ring = d.b[0]; g_ringPtr = static_cast<uint8_t*>(d.map[0]);
            g_qheap = d.qh; g_qread = d.b[1]; g_qreadPtr = static_cast<const uint64_t*>(d.map[1]);
            g_post = d.b[2]; g_postRead = d.b[3]; g_postReadPtr = static_cast<const uint64_t*>(d.map[3]);
            g_fixedReady = true;
            Log("skin: resources ready (upload ring %.0f MB, timestamps %s, compaction %s); pools grow off the render thread",
                ToMB(g_ring.bytes), g_qreadPtr ? "on" : "off", g_postReadPtr ? "on" : "off");
            break;
        default: break;
        }
    }
    (void)pre;
}

// Upload ring: a linear allocator over this ring slot's region (the slot's previous use is complete when SkinRecord runs).
uint64_t RingAlloc(uint64_t bytes)   // returns the offset in g_ring, or UINT64_MAX when full
{
    bytes = AlignUp(bytes, 256);
    if (g_ringUsed + bytes > kRingBytes) return UINT64_MAX;
    const uint64_t off = (uint64_t)g_ringSlot * kRingBytes + g_ringUsed;
    g_ringUsed += bytes;
    return off;
}

// Mesh pool range; false = no room (a larger pool has been asked for).
bool MeshAlloc(uint64_t bytes, uint64_t& off)
{
    bytes = AlignUp(bytes, 16);
    if (g_pool.b.r && g_pool.rg.Alloc(bytes, 16, off)) {
        if (g_pool.rg.FreeBytes() < (8ull << 20) && g_pool.b.bytes < kPoolMax) Ask(W_MESH, std::min(kPoolMax, g_pool.b.bytes * 2));
        return true;
    }
    uint64_t want = g_pool.b.bytes ? g_pool.b.bytes * 2 : kPoolFirst;
    while (want < g_pool.b.bytes + bytes) want *= 2;
    if (want <= kPoolMax) Ask(W_MESH, want);
    return false;
}

// ---- meshes ------------------------------------------------------------------------------------------------------------
// D3D11 path, first frame: copy the position range and the index range into one STAGING buffer (released game refs after).
void D3D11Copy(Mesh& m)
{
    ID3D11Device5* d11 = G().d11.Get(); ID3D11DeviceContext4* ctx = G().ctx11.Get();
    auto fail = [&](const char* why) { Log("skin: mesh %d (D3D11) refused: %s", m.id, why); m.st = Mesh::FAILED; m.DropRefs(); };
    if (!d11 || !ctx) return fail("no D3D11 device");
    const RtMeshDesc& d = m.d11;
    D3D11_BUFFER_DESC bd = {};
    static_cast<ID3D11Buffer*>(m.vb)->GetDesc(&bd); const uint64_t vbWidth = bd.ByteWidth;
    static_cast<ID3D11Buffer*>(m.ib)->GetDesc(&bd); const uint64_t ibWidth = bd.ByteWidth;
    const uint64_t posSize = d.positionFormat == RT_POS_FLOAT32 ? 12 : 6, isz = d.indexFormat == 1 ? 4 : 2;
    m.vbOff = (uint64_t)d.positionOffset;
    const uint64_t vbEnd = m.vbOff + uint64_t(m.vc - 1) * (uint64_t)d.vertexStride + posSize;
    if (vbEnd > vbWidth) return fail("vertex range outside the buffer");
    m.vbBytes = vbEnd - m.vbOff;
    uint64_t first = UINT64_MAX, end = 0, tris = 0;
    for (const RtSubmeshDesc& s : m.subs) {
        if (s.indexStart < 0 || s.indexCount < 3) continue;
        const uint64_t e = (uint64_t)s.indexStart + (uint64_t)(s.indexCount / 3 * 3);
        if (e * isz > ibWidth) return fail("index range outside the buffer");
        first = std::min<uint64_t>(first, (uint64_t)s.indexStart); end = std::max(end, e); tris += (uint64_t)(s.indexCount / 3);
    }
    if (!tris || first == UINT64_MAX) return fail("no triangles");
    if (tris > RT_SKIN_MAX_SLOT_TRIS) return fail("more triangles than a slot holds");
    m.ibFirst = first; m.ibBytes = (end - first) * isz;
    D3D11_BUFFER_DESC sd = {};
    sd.ByteWidth = (UINT)(AlignUp(m.vbBytes, 16) + AlignUp(m.ibBytes, 16)); sd.Usage = D3D11_USAGE_STAGING; sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    ComPtr<ID3D11Buffer> st;
    if (FAILED(d11->CreateBuffer(&sd, nullptr, &st))) return fail("STAGING buffer");
    D3D11_BOX box = {}; box.top = 0; box.bottom = 1; box.front = 0; box.back = 1;
    box.left = (UINT)m.vbOff; box.right = (UINT)(m.vbOff + m.vbBytes);
    ctx->CopySubresourceRegion(st.Get(), 0, 0, 0, 0, static_cast<ID3D11Buffer*>(m.vb), 0, &box);
    box.left = (UINT)(m.ibFirst * isz); box.right = (UINT)(m.ibFirst * isz + m.ibBytes);
    ctx->CopySubresourceRegion(st.Get(), 0, (UINT)AlignUp(m.vbBytes, 16), 0, 0, static_cast<ID3D11Buffer*>(m.ib), 0, &box);
    m.stage11 = st; m.copied = true;
    m.DropRefs();   // the runtime keeps the sources alive for the queued copies
}
// D3D11 path, later frames: map without waiting; convert positions + indices into the CPU arrays.
void D3D11Map(Mesh& m)
{
    ID3D11DeviceContext4* ctx = G().ctx11.Get();
    if (!ctx || !m.stage11) { m.st = Mesh::FAILED; return; }
    D3D11_MAPPED_SUBRESOURCE ms = {};
    const double t0 = ClockMs();
    const HRESULT hr = ctx->Map(m.stage11.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &ms);
    const double dt = ClockMs() - t0;
    ++m.maps;
    if (dt > 0.5) ++m.blocking;    // DO_NOT_WAIT never waits for the GPU; count a slow call anyway
    if (hr == DXGI_ERROR_WAS_STILL_DRAWING) return;
    if (FAILED(hr) || !ms.pData) { Log("skin: mesh %d (D3D11) staging Map failed 0x%08lx", m.id, (unsigned long)hr); m.st = Mesh::FAILED; m.stage11.Reset(); return; }
    const uint8_t* base = static_cast<const uint8_t*>(ms.pData);
    const RtMeshDesc& d = m.d11;
    m.pos.resize(size_t(m.vc) * 3);
    for (uint32_t i = 0; i < m.vc; ++i) {
        const uint8_t* p = base + size_t(i) * (size_t)d.vertexStride;
        float v[3];
        if (d.positionFormat == RT_POS_FLOAT32) std::memcpy(v, p, 12);
        else { uint16_t h[3]; std::memcpy(h, p, 6); v[0] = HalfToFloat(h[0]); v[1] = HalfToFloat(h[1]); v[2] = HalfToFloat(h[2]); }
        m.pos[size_t(i) * 3] = v[0]; m.pos[size_t(i) * 3 + 1] = v[1]; m.pos[size_t(i) * 3 + 2] = v[2];
    }
    const uint8_t* ib = base + AlignUp(m.vbBytes, 16);
    const uint64_t isz = d.indexFormat == 1 ? 4 : 2;
    m.idx.clear();
    for (const RtSubmeshDesc& s : m.subs) {
        if (s.indexStart < 0 || s.indexCount < 3) continue;
        const uint32_t n = (uint32_t)(s.indexCount / 3 * 3);
        for (uint32_t k = 0; k < n; k += 3) {
            uint32_t t[3]; bool ok = true;
            for (int j = 0; j < 3; ++j) {
                const uint64_t at = (uint64_t)s.indexStart - m.ibFirst + k + (uint64_t)j;
                int64_t raw;
                if (isz == 4) { uint32_t r; std::memcpy(&r, ib + at * 4, 4); raw = r; } else { uint16_t r; std::memcpy(&r, ib + at * 2, 2); raw = r; }
                const int64_t ix = raw + s.baseVertex;
                if (ix < 0 || ix >= (int64_t)m.vc) { ok = false; break; }
                t[j] = (uint32_t)ix;
            }
            if (!ok) t[0] = t[1] = t[2] = 0;
            m.idx.insert(m.idx.end(), {t[0], t[1], t[2]});
        }
    }
    ctx->Unmap(m.stage11.Get(), 0);
    m.stage11.Reset();
    m.tc = (uint32_t)(m.idx.size() / 3);
    m.st = Mesh::CPU_READY;
}

// CPU arrays -> 32-byte vertex records + bind poses in the ring -> pool. false = try again next frame (ring / budget).
bool UploadMesh(ID3D12GraphicsCommandList* cl, Bar& bar, Mesh& m, uint32_t& vertBudget, std::vector<std::pair<uint64_t, std::pair<uint64_t, uint64_t>>>& copies)
{
    const bool rigid = (m.flags & RT_SKM_RIGID) != 0 || m.bw.empty();
    const bool bind = !rigid && m.bones > 0 && m.bind.size() >= size_t(m.bones) * 12;
    m.vtxBytes = uint64_t(m.vc) * kVtxBytes;
    m.bindBytes = bind ? uint64_t(m.bones) * kBindBytes : 0;
    const uint64_t total = AlignUp(m.vtxBytes, 16) + AlignUp(m.bindBytes, 16);
    if (m.vc > vertBudget && vertBudget < kUploadVertsPerFrame) return false;   // the first mesh of a frame always goes
    if (total > kRingBytes / 2) { m.st = Mesh::FAILED; Log("skin: mesh %d refused: %u vertices do not fit the upload ring", m.id, m.vc); return true; }
    uint64_t vo = 0, bo = 0;
    auto full = [&]() {
        if (g_pool.b.bytes >= kPoolMax || g_wfailed[W_MESH]) { m.st = Mesh::FAILED; Log("skin: mesh %d refused: mesh pool full (%.0f MB)", m.id, ToMB(g_pool.b.bytes)); return true; }
        ++g_w.waits; return false;   // a larger pool is being made: next frame
    };
    if (!MeshAlloc(m.vtxBytes, vo)) return full();
    if (m.bindBytes && !MeshAlloc(m.bindBytes, bo)) { g_pool.rg.Free(vo, AlignUp(m.vtxBytes, 16)); return full(); }
    const uint64_t ro = RingAlloc(total);
    if (ro == UINT64_MAX) { g_pool.rg.Free(vo, AlignUp(m.vtxBytes, 16)); if (m.bindBytes) g_pool.rg.Free(bo, AlignUp(m.bindBytes, 16)); return false; }
    uint8_t* dst = g_ringPtr + ro;
    uint32_t bad = 0;
    for (uint32_t i = 0; i < m.vc; ++i) {
        uint32_t rec[8] = {};
        float p[3] = {m.pos[size_t(i) * 3], m.pos[size_t(i) * 3 + 1], m.pos[size_t(i) * 3 + 2]};
        if (!Finite(p, 3)) { p[0] = std::nanf(""); p[1] = p[2] = 0.f; ++bad; }
        std::memcpy(rec, p, 12);
        if (rigid) { rec[5] = 65535u; }
        else {
            const uint8_t* b = &m.bw[size_t(i) * 32];
            float w[4]; int32_t bi[4]; std::memcpy(w, b, 16); std::memcpy(bi, b + 16, 16);
            uint32_t bu[4], wu[4];
            for (int k = 0; k < 4; ++k) {
                const bool ok = std::isfinite(w[k]) && w[k] > 0.f && bi[k] >= 0 && bi[k] < std::max(m.bones, 1) && bi[k] < 65535;
                bu[k] = ok ? (uint32_t)bi[k] : 0u;
                wu[k] = ok ? (uint32_t)std::lround(std::min(1.f, w[k]) * 65535.f) : 0u;
            }
            rec[3] = bu[0] | (bu[1] << 16); rec[4] = bu[2] | (bu[3] << 16);
            rec[5] = wu[0] | (wu[1] << 16); rec[6] = wu[2] | (wu[3] << 16);
        }
        std::memcpy(dst + size_t(i) * kVtxBytes, rec, kVtxBytes);   // sequential writes (write-combined memory)
    }
    if (m.bindBytes) std::memcpy(dst + AlignUp(m.vtxBytes, 16), m.bind.data(), m.bindBytes);
    {   // 1.4: radii for the skin motion box (exactly the vertices / bones skin.hlsl can use; see Mesh::boneR)
        float rig2 = 0.f;
        std::vector<float> b2(rigid ? 1u : (size_t)std::max(m.bones, 1), -1.f);
        for (uint32_t i = 0; i < m.vc; ++i) {
            const float p[3] = {m.pos[size_t(i) * 3], m.pos[size_t(i) * 3 + 1], m.pos[size_t(i) * 3 + 2]};
            if (!Finite(p, 3)) continue;
            const float pp = p[0] * p[0] + p[1] * p[1] + p[2] * p[2];
            rig2 = std::max(rig2, pp);
            if (rigid) { b2[0] = std::max(b2[0], pp); continue; }
            const uint8_t* b = &m.bw[size_t(i) * 32];
            float w[4]; int32_t bi[4]; std::memcpy(w, b, 16); std::memcpy(bi, b + 16, 16);
            for (int k = 0; k < 4; ++k) {
                if (!(std::isfinite(w[k]) && w[k] > 0.f && bi[k] >= 0 && bi[k] < std::max(m.bones, 1) && bi[k] < 65535)) continue;
                float q2 = pp;
                if (bind) {
                    const float* B = &m.bind[size_t(bi[k]) * 12];
                    const float q[3] = {B[0] * p[0] + B[1] * p[1] + B[2] * p[2] + B[3], B[4] * p[0] + B[5] * p[1] + B[6] * p[2] + B[7],
                                        B[8] * p[0] + B[9] * p[1] + B[10] * p[2] + B[11]};
                    q2 = q[0] * q[0] + q[1] * q[1] + q[2] * q[2];
                }
                if (!std::isfinite(q2)) q2 = 1.0e30f;   // a broken bind pose: no box for the bone's matrix (see SkinBound)
                b2[(size_t)bi[k]] = std::max(b2[(size_t)bi[k]], q2);
            }
        }
        m.rigidR = std::sqrt(rig2);
        m.boneR.resize(b2.size());
        for (size_t k = 0; k < b2.size(); ++k) m.boneR[k] = b2[k] < 0.f ? -1.f : std::sqrt(b2[k]);
    }
    copies.push_back({vo, {ro, m.vtxBytes}});
    if (m.bindBytes) copies.push_back({bo, {ro + AlignUp(m.vtxBytes, 16), m.bindBytes}});
    m.vtxOff = (int64_t)vo; m.bindOff = m.bindBytes ? (int64_t)bo : -1;
    m.tc = (uint32_t)(m.idx.size() / 3);
    m.pos.clear(); m.pos.shrink_to_fit(); m.bw.clear(); m.bw.shrink_to_fit(); m.bind.clear(); m.bind.shrink_to_fit();
    m.st = Mesh::READY;
    vertBudget = vertBudget > m.vc ? vertBudget - m.vc : 0;
    Log("skin: mesh %d (%s) ready after %u frames: %u vertices, %u triangles, %u blocking maps%s", m.id, (m.flags & RT_SKM_D3D11) ? "D3D11" : "CPU",
        m.frames, m.vc, m.tc, m.blocking, bad ? " (non-finite vertices dropped)" : "");
    (void)bar;
    return true;
}

// ---- compositions ------------------------------------------------------------------------------------------------------
std::unique_ptr<Comp> NewComp(const SlotCmd& c)
{
    std::unique_ptr<Comp> k(new Comp());
    k->gen = c.gen; k->flags = c.flags; k->parts = c.parts; k->pal = c.pal;
    k->mask = (c.flags & RT_SKS_MASK_MASK) ? (c.flags & RT_SKS_MASK_MASK) : RT_MASK_CHARACTER;
    const uint32_t w = (c.flags >> RT_SKS_WEIGHTS_SHIFT) & 0xFu;
    k->weights = (w == 1u || w == 2u) ? w : 4u;
    uint32_t mx = 0;
    for (uint16_t v : k->pal) if (v != RT_SKIN_PALETTE_DROP) mx = std::max<uint32_t>(mx, (uint32_t)v + 1u);
    k->maxPal = mx;
    for (const RtSkinPart& p : k->parts) {
        auto it = g_meshes.find(p.mesh);
        if (it == g_meshes.end() || it->second->released) { k->failed = true; continue; }
        ++it->second->refs; k->meshRefs.push_back(p.mesh);
    }
    return k;
}

// Prepares a composition's static data and buffers (meshes ready). 1 = done, 0 = not yet (meshes / ring), -1 = refused.
int Compose(ID3D12GraphicsCommandList* cl, Bar& bar, Comp& k, uint32_t slot, std::vector<std::pair<Sub*, std::pair<uint64_t, uint64_t>>>& statCopies)
{
    auto refuse = [&](const char* why) { Log("skin: slot %u refused: %s (generation %d)", slot, why, k.gen); k.failed = true; return -1; };
    if (k.failed) return refuse("a mesh of the composition is unknown or released");
    if (k.maxPal == 0 || k.parts.empty()) return refuse("empty palette or no parts");
    // meshes ready?
    for (const RtSkinPart& p : k.parts) {
        auto it = g_meshes.find(p.mesh);
        if (it == g_meshes.end()) return refuse("unknown mesh");
        if (it->second->st == Mesh::FAILED) return refuse("a mesh could not be read");
        if (it->second->st != Mesh::READY) return 0;
    }
    // parts within the caps, in order
    struct PartRec { uint32_t vtxBase, vtxCount, meshOff, bindOff, palFirst, palCount, flags, meshBones; };
    std::vector<PartRec> recs; std::vector<const Mesh*> pm; std::vector<uint32_t> ptri; std::vector<const RtSkinPart*> kept;
    uint32_t vc = 0, tc = 0, dropped = 0;
    for (const RtSkinPart& p : k.parts) {
        const Mesh& m = *g_meshes[p.mesh];
        const bool rigid = (m.flags & RT_SKM_RIGID) != 0;
        if (p.paletteOffset < 0 || p.boneCount < 1 || (size_t)p.paletteOffset + (size_t)p.boneCount > k.pal.size()) return refuse("a part's palette range is outside the palette");
        if (tc + m.tc > RT_SKIN_MAX_SLOT_TRIS) { ++dropped; continue; }
        PartRec r = {};
        r.vtxBase = vc; r.vtxCount = m.vc; r.meshOff = (uint32_t)m.vtxOff; r.bindOff = m.bindOff >= 0 ? (uint32_t)m.bindOff : 0u;
        r.palFirst = (uint32_t)p.paletteOffset; r.palCount = (uint32_t)p.boneCount;
        r.flags = (rigid ? kPartRigid : 0u) | (m.bindOff >= 0 ? kPartBind : 0u);
        r.meshBones = (uint32_t)std::max(m.bones, 1);
        if (p.flags & RT_SKPART_FLIP_WINDING) r.flags |= 0x100u;   // CPU only (index order), masked off before the upload
        recs.push_back(r); pm.push_back(&m); ptri.push_back(m.tc); kept.push_back(&p);
        vc += m.vc; tc += m.tc;
    }
    if (recs.empty() || tc == 0) return refuse("no part fits the triangle cap");
    // 1.4: palette entry radii for the skin motion box (skin.hlsl: a rigid part follows its palette entry 0 without bind
    // poses; a skinned vertex follows palette entries palFirst + bone for its bones < palCount and < meshBones)
    k.palR.assign(k.maxPal, -1.f);
    for (size_t i = 0; i < recs.size(); ++i) {
        const Mesh& m = *pm[i];
        auto use = [&](uint32_t pe, float r) {
            if (pe >= k.pal.size() || r < 0.f) return;
            const uint32_t e = k.pal[pe];
            if (e < k.maxPal) k.palR[e] = std::max(k.palR[e], r);
        };
        if (recs[i].flags & kPartRigid) { use(recs[i].palFirst, m.rigidR); continue; }
        const uint32_t nb = std::min<uint32_t>(std::min(recs[i].palCount, recs[i].meshBones), (uint32_t)m.boneR.size());
        for (uint32_t b = 0; b < nb; ++b) use(recs[i].palFirst + b, m.boneR[b]);
    }
    if (dropped) Log("skin: slot %u: %u part(s) beyond %u triangles left out (generation %d)", slot, dropped, (unsigned)RT_SKIN_MAX_SLOT_TRIS, k.gen);
    // geometry groups: one per part, or consecutive parts merged when there are more than RT_SKIN_MAX_SLOT_GEOMS
    const uint32_t np = (uint32_t)recs.size();
    const uint32_t per = (np + RT_SKIN_MAX_SLOT_GEOMS - 1) / RT_SKIN_MAX_SLOT_GEOMS;
    k.ngeo = 0;
    {
        uint32_t t = 0, pi = 0;
        while (pi < np) {
            const uint32_t g = k.ngeo++;
            k.geoTri[g] = t; k.geoCnt[g] = 0;
            double r = 0, gg = 0, b = 0, wsum = 0;
            for (uint32_t j = 0; j < per && pi < np; ++j, ++pi) {
                k.geoCnt[g] += ptri[pi];
                const double w = std::max(1u, ptri[pi]);
                r += w * kept[pi]->r; gg += w * kept[pi]->g; b += w * kept[pi]->b; wsum += w;
            }
            t += k.geoCnt[g];
            auto c01 = [](double v) { return (float)std::min(1.0, std::max(0.0, std::isfinite(v) ? v : 0.25)); };
            k.geoCol[g][0] = c01(r / wsum); k.geoCol[g][1] = c01(gg / wsum); k.geoCol[g][2] = c01(b / wsum);
        }
    }
    // static buffer: indices | part records | palette
    const uint64_t idxBytes = uint64_t(tc) * 12;
    k.partOff = (uint32_t)AlignUp(idxBytes, 16);
    k.palOff = (uint32_t)AlignUp(k.partOff + uint64_t(np) * kPartBytes, 16);
    const uint64_t statBytes = AlignUp(k.palOff + uint64_t(k.pal.size()) * 4, 256);
    const uint64_t posBytes = AlignUp(uint64_t(vc) * 12, 256);
    // BLAS size first (memory cap check before anything is allocated)
    k.vc = vc; k.tc = tc; k.nparts = np;
    // ranges in the pools (made off the render thread; none free: wait a frame, or refuse when a pool cannot grow)
    auto noRoom = [&](WKind kind) {
        SubFreeNow(k.stat); SubFreeNow(k.pos); SubFreeNow(k.blas);
        if (g_wfailed[kind]) return refuse("skin memory cap reached");
        ++g_w.waits; return 0;
    };
    if (!SubAlloc(g_statPool, statBytes, k.stat)) return noRoom(W_STAT);
    if (!SubAlloc(g_posPool, posBytes, k.pos)) return noRoom(W_POS);
    // geometry descs over the composition's ranges + the updatable prebuild
    k.geo.resize(k.ngeo);
    for (uint32_t g = 0; g < k.ngeo; ++g) {
        D3D12_RAYTRACING_GEOMETRY_DESC& d = k.geo[g];
        d = {};
        d.Type = D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES;
        d.Flags = D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE;
        d.Triangles.IndexFormat = DXGI_FORMAT_R32_UINT;
        d.Triangles.VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT;
        d.Triangles.IndexCount = k.geoCnt[g] * 3;
        d.Triangles.VertexCount = vc;
        d.Triangles.IndexBuffer = k.stat.Va() + uint64_t(k.geoTri[g]) * 12;
        d.Triangles.VertexBuffer.StartAddress = k.pos.Va();
        d.Triangles.VertexBuffer.StrideInBytes = 12;
    }
    D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS in = {};
    in.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL;
    in.Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE | D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_ALLOW_UPDATE;
    in.NumDescs = k.ngeo; in.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY; in.pGeometryDescs = k.geo.data();
    G().d12->GetRaytracingAccelerationStructurePrebuildInfo(&in, &k.preUpd);
    if (!k.preUpd.ResultDataMaxSizeInBytes) { SubFreeNow(k.stat); SubFreeNow(k.pos); return refuse("no BLAS size from the driver"); }
    if (!SubAlloc(g_asPool, k.preUpd.ResultDataMaxSizeInBytes, k.blas)) return noRoom(W_AS);
    const uint64_t ro = RingAlloc(statBytes);
    if (ro == UINT64_MAX) { SubFreeNow(k.stat); SubFreeNow(k.pos); SubFreeNow(k.blas); return 0; }
    g_memBlasUsed += k.blas.bytes;
    {   // indices (+ the part's vertex base, winding flipped where asked) | part records | palette, written straight into the ring
        uint8_t* dst = g_ringPtr + ro;
        uint32_t* out = reinterpret_cast<uint32_t*>(dst);
        uint32_t tri[3 * 256];
        size_t o = 0;
        for (uint32_t i = 0; i < np; ++i) {
            const Mesh& m = *pm[i];
            const uint32_t base = recs[i].vtxBase; const bool flip = (recs[i].flags & 0x100u) != 0;
            const uint32_t* src = m.idx.data();
            for (uint32_t t0 = 0; t0 < m.tc; t0 += 256) {   // batches of 256 triangles (sequential writes to write-combined memory)
                const uint32_t n = std::min<uint32_t>(256, m.tc - t0);
                for (uint32_t t = 0; t < n; ++t) {
                    const uint32_t* q = src + size_t(t0 + t) * 3;
                    tri[t * 3] = q[0] + base;
                    tri[t * 3 + 1] = (flip ? q[2] : q[1]) + base;
                    tri[t * 3 + 2] = (flip ? q[1] : q[2]) + base;
                }
                std::memcpy(out + o, tri, size_t(n) * 12); o += size_t(n) * 3;
            }
        }
        for (uint32_t i = 0; i < np; ++i) { recs[i].flags &= 0xFFu; std::memcpy(dst + k.partOff + uint64_t(i) * kPartBytes, &recs[i], kPartBytes); }
        uint32_t* pal = reinterpret_cast<uint32_t*>(dst + k.palOff);
        for (size_t e = 0; e < k.pal.size(); ++e) pal[e] = k.pal[e];
        statCopies.push_back({&k.stat, {ro, k.palOff + k.pal.size() * 4}});
    }
    k.updatable = true;
    k.composed = true;
    (void)cl; (void)bar;
    return 1;
}

// 1.4: the root-space box of what CSSkin writes for k with its current matrices (k.mats): every vertex is a convex
// combination of M_e x q (q = its bind-space position, |q| <= palR[e]) or 0 (no weight), and |A q| <= ||A||_F |q| for the
// 3x3 part A of M_e, so it lies in the union of the boxes t_e +- ||A||_F palR[e] and the origin. No box (haveBound false) when
// the radii are missing (an older composition) or anything is not finite: the motion pass then traces every pixel of the slot.
void SkinBound(Comp& k)
{
    k.haveBound = false;
    if (k.palR.size() != k.maxPal || k.mats.size() < size_t(k.maxPal) * 12) return;
    float lo[3] = {0.f, 0.f, 0.f}, hi[3] = {0.f, 0.f, 0.f};
    for (uint32_t e = 0; e < k.maxPal; ++e) {
        const float r = k.palR[e];
        if (r < 0.f) continue;
        const float* m = &k.mats[size_t(e) * 12];
        float f2 = 0.f;
        for (int row = 0; row < 3; ++row) for (int c = 0; c < 3; ++c) f2 += m[row * 4 + c] * m[row * 4 + c];
        const float rr = r * std::sqrt(f2);
        for (int a = 0; a < 3; ++a) { lo[a] = std::min(lo[a], m[a * 4 + 3] - rr); hi[a] = std::max(hi[a], m[a * 4 + 3] + rr); }
    }
    if (!Finite(lo, 3) || !Finite(hi, 3) || hi[0] - lo[0] > 1.0e4f || hi[1] - lo[1] > 1.0e4f || hi[2] - lo[2] > 1.0e4f) return;
    std::memcpy(k.bmin, lo, sizeof(lo)); std::memcpy(k.bmax, hi, sizeof(hi));
    k.haveBound = true;
}

double PoolMB(const SubPool& p) { uint64_t b = 0; for (const auto& c : p.ch) b += c->b.bytes; return ToMB(b); }

// ---- stats / log -------------------------------------------------------------------------------------------------------
void LogWindow()
{
    const ULONGLONG now = GetTickCount64();
    if (!g_w.t0) { g_w.t0 = now; return; }
    if (now - g_w.t0 < 10000) return;
    uint32_t shown = 0, frozen = 0, tris = 0, pending = 0;
    for (const SlotState& s : g_slots) if (s.cur && s.cur->built) { ++shown; if (s.cur->frozen) ++frozen; tris += s.cur->tc; }
    for (const auto& kv : g_meshes) if (kv.second->st != Mesh::READY && kv.second->st != Mesh::FAILED) ++pending;
    if (g_w.frames && (shown || g_w.refits || g_w.rbNew || g_meshes.size() || g_w.failures))
        Log("skin: %u frames: GPU %.3f ms mean (max %.3f), shown %u slots (%u frozen), %u triangles, %u refits, rebuilds %u (new %u, "
            "drift %u, unfreeze %u, debug %u), %u freezes, meshes %u (%u pending, pool %.1f MB), BLAS %.1f MB, failures %u; "
            "render thread %.3f ms mean (max %.3f), %.3f ms mean (max %.3f) over %u frames without new meshes or builds, %u waits for pool room; "
            "all skin memory %.1f MB (pools: positions %.0f, data %.0f, BLAS %.0f MB)",
            g_w.frames, g_w.timed ? g_w.gpuSum / g_w.timed : 0.0, g_w.gpuMax, shown, frozen, tris, g_w.refits,
            g_w.rbNew + g_w.rbDrift + g_w.rbUnfreeze + g_w.rbDebug, g_w.rbNew, g_w.rbDrift, g_w.rbUnfreeze, g_w.rbDebug, g_w.freezes,
            (unsigned)g_meshes.size(), pending, ToMB(g_pool.b.bytes), ToMB(g_memBlasUsed), g_w.failures,
            g_w.frames ? g_w.cpuSum / g_w.frames : 0.0, g_w.cpuMax, g_w.steady ? g_w.cpuSteadySum / g_w.steady : 0.0, g_w.cpuSteadyMax,
            g_w.steady, g_w.waits, ToMB(g_mem.load()), PoolMB(g_posPool), PoolMB(g_statPool), PoolMB(g_asPool));
    g_w = Win(); g_w.t0 = now;
}

void SetFail(uint32_t slot, int32_t gen) { g_failGen[slot].store(gen); ++g_w.failures; }

// Drops every slot (new scene / reset): retired (frame-delayed) or freed now (GPU idle).
void DropSlots(bool now)
{
    for (uint32_t s = 0; s < RT_SKIN_MAX_SLOTS; ++s) {
        ReleaseComp(g_slots[s].cur, now); ReleaseComp(g_slots[s].next, now);
        g_shownGen[s].store(0);
    }
}

} // namespace

// =================================================================================================================
// render thread
// =================================================================================================================
bool SkinRecord(ID3D12GraphicsCommandList* clIn, int ring, const RtFrameParams& p)
{
    (void)p;
    const double tCpu0 = ClockMs();
    ++g_frame; ++g_w.frames;
    ProcessGarbage(false);
    ring &= RT_RING - 1;
    g_ringSlot = ring; g_ringUsed = 0;
    if (g_disabled.load() || !g_psoSkin) return false;
    if (clIn != g_clRaw) {
        g_cl4.Reset(); g_clRaw = clIn;
        if (FAILED(clIn->QueryInterface(IID_PPV_ARGS(&g_cl4)))) g_cl4.Reset();
    }
    ID3D12GraphicsCommandList4* cl = g_cl4.Get();
    if (!cl) return false;
    {   // what the allocation worker made since the last frame
        std::vector<D3D12_RESOURCE_BARRIER> unused;
        AdoptWorker(cl, unused);
    }
    if (!g_fixedReady) {   // the first frames: the worker makes the ring and the first pools; staging waits for it
        SkinWarm();
        return false;
    }

    // staging (the containers are swapped, so their capacity is reused frame after frame)
    static std::vector<StagedMesh> meshes; static std::vector<int32_t> releases; static std::vector<SlotCmd> cmds; static PoseStage pose;
    meshes.clear(); releases.clear(); cmds.clear(); pose.fresh = false;
    bool reset = false;
    {
        std::lock_guard<std::mutex> lk(g_mx);
        meshes.swap(g_stMeshes); releases.swap(g_stRelease); cmds.swap(g_stCmds);
        if (g_stPose[ring].fresh) { pose.poses.swap(g_stPose[ring].poses); pose.mats.swap(g_stPose[ring].mats); g_stPose[ring].fresh = false; pose.fresh = true; }
        reset = g_resetAsked; g_resetAsked = false;
    }
    if (!meshes.empty()) g_meshesPending = true;
    for (StagedMesh& sm : meshes) {
        std::unique_ptr<Mesh> m(new Mesh());
        m->id = sm.id; m->flags = sm.flags; m->vc = sm.vc; m->bones = sm.bones;
        m->pos.swap(sm.pos); m->idx.swap(sm.idx); m->bw.swap(sm.bw); m->bind.swap(sm.bind);
        m->vb = sm.vb; m->ib = sm.ib; m->d11 = sm.d11; m->subs.swap(sm.subs);
        m->st = (m->flags & RT_SKM_D3D11) ? Mesh::WAIT_D3D11 : Mesh::CPU_READY;
        if (m->st == Mesh::CPU_READY) m->tc = (uint32_t)(m->idx.size() / 3);
        g_meshes[m->id] = std::move(m);
    }
    for (int32_t id : releases) {
        auto it = g_meshes.find(id);
        if (it == g_meshes.end()) continue;
        it->second->released = true;
        if (it->second->refs <= 0) { DestroyMesh(*it->second, false); g_meshes.erase(it); }
    }


    // timestamps of this ring slot's previous use
    if (g_qPending[ring] && g_qreadPtr && G().timestampFreq) {
        const uint64_t a = g_qreadPtr[ring * 2], b = g_qreadPtr[ring * 2 + 1];
        if (b >= a) { const double ms = double(b - a) * 1000.0 / double(G().timestampFreq); g_w.gpuSum += ms; g_w.gpuMax = std::max(g_w.gpuMax, ms); ++g_w.timed; }
        g_qPending[ring] = false;
    }

    SceneSkinInfo si;
    const bool scene = SceneSkinInfoGet(si);
    if (reset || (scene && si.generation != g_sceneGen)) {
        DropSlots(false);
        g_sceneGen = scene ? si.generation : 0xFFFFFFFFu;
        g_builtLogs = 0;
    }

    // slot commands, in order
    bool cleared = false;
    for (SlotCmd& c : cmds) {
        if (c.slot < 0 || c.slot >= RT_SKIN_MAX_SLOTS) continue;
        SlotState& s = g_slots[c.slot];
        if (c.gen == 0) { cleared = cleared || s.cur; ReleaseComp(s.cur, false); ReleaseComp(s.next, false); g_shownGen[c.slot].store(0); continue; }
        if (!scene || si.row[c.slot] < 0 || SceneRowOfInstance(c.row) != si.row[c.slot]) {
            Log("skin: slot %d refused: row %d is not this slot's RT_INST_SKIN_SLOT row in the current scene (generation %d)", c.slot, c.row, c.gen);
            SetFail((uint32_t)c.slot, c.gen);
            continue;
        }
        ReleaseComp(s.next, false);                                   // a newer composition replaces one still waiting
        if (!(c.flags & RT_SKS_KEEP_OLD)) { cleared = cleared || s.cur; ReleaseComp(s.cur, false); g_shownGen[c.slot].store(0); }
        s.next = NewComp(c);
    }

    Bar bar;
    bool anyGpu = false;
    auto beginGpu = [&]() {
        if (anyGpu) return;
        anyGpu = true;
        if (g_qheap) cl->EndQuery(g_qheap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, (UINT)ring * 2);
    };

    // freeze, phase 2: the compacted size measured when this ring slot was last used -> compacting copy
    static std::vector<Comp*> compactNow;
    compactNow.clear();
    for (SlotState& s : g_slots) {
        Comp* k = s.cur.get();
        if (!k || k->compRing != ring || !k->compTemp.Ok()) continue;
        k->compRing = -1;
        const uint64_t sz = g_postReadPtr ? g_postReadPtr[ring * kMaxCompact + k->compIdx] : 0;
        Sub fin;
        if (!sz || sz > k->compTemp.bytes || !SubAlloc(g_asPool, sz, fin)) { RetireSub(k->compTemp); continue; }   // stays updatable
        beginGpu();
        cl->CopyRaytracingAccelerationStructure(fin.Va(), k->compTemp.Va(), D3D12_RAYTRACING_ACCELERATION_STRUCTURE_COPY_MODE_COMPACT);
        RetireSub(k->compTemp);
        RetireSub(k->blas, true);
        g_memBlasUsed += fin.bytes;
        k->blas = fin; k->updatable = false; k->frozen = true;
        ++g_w.freezes;
        compactNow.push_back(k);
    }
    if (!compactNow.empty()) { bar.U(); bar.Flush(cl); }

    // poses of this ring slot
    if (pose.fresh) {
        const size_t nm = pose.mats.size() / 12;
        for (const RtSkinPose& ps : pose.poses) {
            if (ps.slot < 0 || ps.slot >= RT_SKIN_MAX_SLOTS) continue;
            SlotState& s = g_slots[ps.slot];
            Comp* k = (s.next && s.next->gen == ps.generation) ? s.next.get() : (s.cur && s.cur->gen == ps.generation) ? s.cur.get() : nullptr;
            if (!k || k->failed) continue;
            if (ps.firstMatrix < 0 || ps.matrixCount < (int32_t)k->maxPal || (size_t)ps.firstMatrix + k->maxPal > nm || !Finite(ps.rootToWorld, 12)) continue;
            const float* src = &pose.mats[size_t(ps.firstMatrix) * 12];
            if (!Finite(src, (int)k->maxPal * 12)) continue;
            const size_t nf = size_t(k->maxPal) * 12;
            if (k->mats.size() != nf || std::memcmp(k->mats.data(), src, nf * 4) != 0) { k->mats.assign(src, src + nf); k->matsChanged = true; }
            std::memcpy(k->root, ps.rootToWorld, 48);
            k->poseMask = (ps.flags >> RT_SKP_MASK_SHIFT) & 0xFFu;
            k->freezeOk = (ps.flags & RT_SKP_FREEZE_OK) != 0;
            k->havePose = true; k->poseNew = true;
        }
    }

    // meshes: D3D11 copies / maps, CPU conversion + upload (budgeted)
    static std::vector<std::pair<uint64_t, std::pair<uint64_t, uint64_t>>> poolCopies;   // pool offset <- (ring offset, bytes)
    poolCopies.clear();
    if (g_meshesPending) {
        uint32_t budget = kUploadVertsPerFrame;
        static std::vector<Mesh*> order;
        order.clear();
        for (auto& kv : g_meshes) if (kv.second->st != Mesh::READY && kv.second->st != Mesh::FAILED) order.push_back(kv.second.get());
        std::sort(order.begin(), order.end(), [](const Mesh* a, const Mesh* b) { return a->id < b->id; });
        g_meshesPending = !order.empty();
        uint32_t copies11 = 0;
        for (Mesh* m : order) {
            ++m->frames;
            if (m->st == Mesh::WAIT_D3D11) {
                if (!m->copied) { if (copies11 >= kD3D11CopiesPerFrame) continue; ++copies11; D3D11Copy(*m); }   // a STAGING buffer each
                else D3D11Map(*m);
                if (m->st != Mesh::CPU_READY) continue;
            }
            if (budget == 0) continue;
            if (!UploadMesh(cl, bar, *m, budget, poolCopies)) continue;
        }
    }
    if (!poolCopies.empty()) {
        beginGpu();
        bar.T(g_pool.b, kCD); bar.Flush(cl);
        for (auto& c : poolCopies) cl->CopyBufferRegion(g_pool.b.r.Get(), c.first, g_ring.r.Get(), c.second.first, c.second.second);
        bar.T(g_pool.b, kNPSR);
    } else if (g_pool.b.r && g_pool.b.st != kNPSR) { beginGpu(); bar.T(g_pool.b, kNPSR); }
    if (!scene) {   // no slot rows in this scene: meshes only
        bar.Flush(cl);
        if (anyGpu && g_qheap && g_qread.r) {
            cl->EndQuery(g_qheap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, (UINT)ring * 2 + 1);
            cl->ResolveQueryData(g_qheap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, (UINT)ring * 2, 2, g_qread.r.Get(), uint64_t(ring) * 16);
            g_qPending[ring] = true;
        }
        LogWindow();
        return anyGpu;
    }

    // compositions: prepare the waiting ones (meshes ready)
    static std::vector<std::pair<Sub*, std::pair<uint64_t, uint64_t>>> statCopies;
    statCopies.clear();
    {
        uint32_t n = 0;
        for (uint32_t s = 0; s < RT_SKIN_MAX_SLOTS && n < kComposePerFrame; ++s) {
            Comp* k = g_slots[s].next.get();
            if (!k || k->composed || g_failGen[s].load() == k->gen) continue;
            const int r = Compose(cl, bar, *k, s, statCopies);
            if (r < 0) { SetFail(s, k->gen); ReleaseComp(g_slots[s].next, false); continue; }
            if (r > 0) ++n;
        }
    }
    if (!statCopies.empty()) {
        beginGpu();
        for (auto& c : statCopies) bar.T(c.first->B(), kCD);
        bar.Flush(cl);
        for (auto& c : statCopies) cl->CopyBufferRegion(c.first->B().r.Get(), c.first->off, g_ring.r.Get(), c.second.first, c.second.second);
        for (auto& c : statCopies) bar.T(c.first->B(), kNPSR);
    }

    // what to do this frame. Every operation must fit this frame's BLAS scratch (a larger one is asked for, never made here),
    // at most kNewBuildsPerFrame new compositions are built, and builds stay within kBuildTrisPerFrame triangles.
    enum Op { NONE, BUILD_NEW, REBUILD, REFIT, UNFREEZE };
    struct Work { uint32_t slot; Comp* k; Op op; bool drift; Sub nb; };
    static std::vector<Work> work;
    work.clear();
    uint32_t buildTris = 0, newBuilds = 0;
    uint64_t scratchLeft = g_scratch.bytes, scratchWant = 0;
    auto takeScratch = [&](uint64_t need) {
        need = AlignUp(std::max<uint64_t>(need, 1), kAsAlign);
        if (need <= scratchLeft) { scratchLeft -= need; return true; }
        scratchWant += need; return false;
    };
    const bool driftBatchOk = g_frame - g_lastDriftBatch >= RT_SKIN_REBUILD_FRAMES;
    bool driftBatch = false;
    auto fits = [&](uint32_t tris) { return buildTris == 0 || buildTris + tris <= kBuildTrisPerFrame; };
    for (uint32_t s = 0; s < RT_SKIN_MAX_SLOTS; ++s) {
        SlotState& st = g_slots[s];
        if (si.row[s] < 0) continue;
        if (st.next && st.next->composed && st.next->havePose && newBuilds < kNewBuildsPerFrame && fits(st.next->tc) &&
            takeScratch(st.next->preUpd.ScratchDataSizeInBytes)) {
            work.push_back({s, st.next.get(), BUILD_NEW, false, Sub()}); buildTris += st.next->tc; ++newBuilds;
            continue;   // the shown one is replaced this frame: no work on it (both would write the slot's normal rows)
        }
        Comp* k = st.cur.get();
        if (!k || !k->built) continue;
        if (k->matsChanged) {
            k->still = 0;
            if (k->compRing >= 0) { RetireSub(k->compTemp); k->compRing = -1; }   // a freeze in flight is stale now
            // drift from the build pose (palette translations, root space)
            float d2 = 0.f;
            const size_t ne = std::min<size_t>(k->buildT.size() / 3, k->maxPal);
            for (size_t e = 0; e < ne; ++e) {
                const float* m = &k->mats[e * 12];
                const float dx = m[3] - k->buildT[e * 3], dy = m[7] - k->buildT[e * 3 + 1], dz = m[11] - k->buildT[e * 3 + 2];
                d2 = std::max(d2, dx * dx + dy * dy + dz * dz);
            }
            if (d2 > RT_SKIN_REBUILD_M * RT_SKIN_REBUILD_M) k->drift = true;
            if (k->frozen || !k->updatable) {
                Sub nb;
                if (fits(k->tc) && SubAlloc(g_asPool, k->preUpd.ResultDataMaxSizeInBytes, nb)) {
                    if (takeScratch(k->preUpd.ScratchDataSizeInBytes)) { work.push_back({s, k, UNFREEZE, false, nb}); buildTris += k->tc; }
                    else SubFreeNow(nb);
                }
            }
            else if (k->flags & RT_SKS_DEBUG_REBUILD) { if (takeScratch(k->preUpd.ScratchDataSizeInBytes)) { work.push_back({s, k, REBUILD, false, Sub()}); buildTris += k->tc; } }
            else if (k->drift && driftBatchOk && fits(k->tc) && takeScratch(k->preUpd.ScratchDataSizeInBytes)) {
                work.push_back({s, k, REBUILD, true, Sub()}); buildTris += k->tc; driftBatch = true;
            }
            else if (takeScratch(k->preUpd.UpdateScratchDataSizeInBytes)) work.push_back({s, k, REFIT, false, Sub()});
        } else if (k->still < 0xFFFFFFF0u) ++k->still;
    }
    if (driftBatch) g_lastDriftBatch = (uint32_t)g_frame;

    // freeze, phase 1: still RT_SKP_FREEZE_OK compositions get a compacted, non-updatable build (positions unchanged)
    struct Freeze { Comp* k; D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS in; uint64_t scratch; };
    static std::vector<Freeze> freezeNow;
    freezeNow.clear();
    for (uint32_t s = 0; s < RT_SKIN_MAX_SLOTS && freezeNow.size() < kMaxCompact && g_postReadPtr; ++s) {
        Comp* k = g_slots[s].cur.get();
        if (!k || !k->built || !k->freezeOk || k->frozen || !k->updatable || k->compRing >= 0 || k->matsChanged || k->still < RT_SKIN_FREEZE_FRAMES) continue;
        Freeze f = {}; f.k = k;
        f.in.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL;
        f.in.Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE | D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_ALLOW_COMPACTION;
        f.in.NumDescs = k->ngeo; f.in.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY; f.in.pGeometryDescs = k->geo.data();
        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO pre = {};
        G().d12->GetRaytracingAccelerationStructurePrebuildInfo(&f.in, &pre);
        if (!pre.ResultDataMaxSizeInBytes || !SubAlloc(g_asPool, pre.ResultDataMaxSizeInBytes, k->compTemp)) continue;   // later
        if (!takeScratch(pre.ScratchDataSizeInBytes)) { SubFreeNow(k->compTemp); continue; }
        f.scratch = AlignUp(std::max<uint64_t>(pre.ScratchDataSizeInBytes, 1), kAsAlign);
        freezeNow.push_back(f);
    }
    if (scratchWant) Ask(W_SCRATCH, std::max<uint64_t>(kScratchFirst, 2 * (g_scratch.bytes + scratchWant)));

    // skinning
    static std::vector<Work*> skin;
    skin.clear();
    for (Work& w : work) skin.push_back(&w);
    if (!skin.empty() && scene) {
        beginGpu();
        for (Work* w : skin) bar.T(w->k->pos.B(), kUAV);   // the position chunks (a chunk holds several compositions)
        bar.T(si.triNormals, kNPSR, kUAV);
        bar.Flush(cl);
        cl->SetComputeRootSignature(g_rs.Get());
        cl->SetPipelineState(g_psoSkin.Get());
        cl->SetComputeRootShaderResourceView(1, g_pool.b.Va());
        static std::vector<uint64_t> matOff;
        matOff.assign(skin.size(), UINT64_MAX);
        for (size_t i = 0; i < skin.size(); ++i) {
            Comp& k = *skin[i]->k;
            const uint64_t mo = RingAlloc(uint64_t(k.maxPal) * kMatBytes);
            if (mo == UINT64_MAX) continue;
            std::memcpy(g_ringPtr + mo, k.mats.data(), size_t(k.maxPal) * kMatBytes);
            matOff[i] = mo;
            SkinBound(k); k.skinFrame = g_frame;   // 1.4: the box of the positions written now, and when (skin motion)
            const uint32_t c[8] = {k.vc, k.nparts, k.weights, k.partOff, k.tc, si.triBase[skin[i]->slot], k.palOff, k.maxPal};
            cl->SetComputeRoot32BitConstants(0, 8, c, 0);
            cl->SetComputeRootShaderResourceView(2, k.stat.Va());
            cl->SetComputeRootShaderResourceView(3, g_ring.Va() + mo);
            cl->SetComputeRootUnorderedAccessView(4, k.pos.Va());
            cl->SetComputeRootUnorderedAccessView(5, si.triNormals->GetGPUVirtualAddress());
            cl->Dispatch((k.vc + 63) / 64, 1, 1);
        }
        bar.U(); bar.Flush(cl);
        cl->SetPipelineState(g_psoNormals.Get());
        for (size_t i = 0; i < skin.size(); ++i) {
            if (matOff[i] == UINT64_MAX) { skin[i]->op = NONE; continue; }   // no ring space: next frame
            Comp& k = *skin[i]->k;
            const uint32_t c[8] = {k.vc, k.nparts, k.weights, k.partOff, k.tc, si.triBase[skin[i]->slot], k.palOff, k.maxPal};
            cl->SetComputeRoot32BitConstants(0, 8, c, 0);
            cl->SetComputeRootShaderResourceView(2, k.stat.Va());
            cl->SetComputeRootShaderResourceView(3, g_ring.Va() + matOff[i]);
            cl->SetComputeRootUnorderedAccessView(4, k.pos.Va());
            cl->SetComputeRootUnorderedAccessView(5, si.triNormals->GetGPUVirtualAddress());
            cl->Dispatch((k.tc + 63) / 64, 1, 1);
        }
        for (Work* w : skin) bar.T(w->k->pos.B(), kNPSR);
        bar.T(si.triNormals, kUAV, kNPSR);
        bar.Flush(cl);
    }

    // BLAS builds / refits (+ the freeze builds) with one scratch buffer, a slice per operation (all fit: see above)
    struct AsOp { Comp* k; D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC d; uint64_t scratch; bool post; uint32_t postIdx; };
    static std::vector<AsOp> ops;
    ops.clear();
    bool refitInPlace = false, unfrozen = false;
    for (Work& w : work) {
        if (w.op == NONE) { SubFreeNow(w.nb); continue; }
        Comp& k = *w.k;
        AsOp o = {}; o.k = &k;
        o.d.Inputs.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL;
        o.d.Inputs.Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE | D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_ALLOW_UPDATE;
        o.d.Inputs.NumDescs = k.ngeo; o.d.Inputs.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY; o.d.Inputs.pGeometryDescs = k.geo.data();
        if (w.op == UNFREEZE) {
            RetireSub(k.blas, true); k.blas = w.nb; w.nb = Sub(); g_memBlasUsed += k.blas.bytes;
            k.updatable = true; k.frozen = false; ++g_w.rbUnfreeze; unfrozen = true;
        }
        if (w.op == REFIT) {
            o.d.Inputs.Flags |= D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PERFORM_UPDATE;
            o.d.SourceAccelerationStructureData = k.blas.Va();
            o.scratch = AlignUp(std::max<uint64_t>(k.preUpd.UpdateScratchDataSizeInBytes, 1), kAsAlign);
            ++g_w.refits; refitInPlace = true;
        } else {
            o.scratch = AlignUp(std::max<uint64_t>(k.preUpd.ScratchDataSizeInBytes, 1), kAsAlign);
            if (w.op == BUILD_NEW) ++g_w.rbNew;
            if (w.op == REBUILD) { refitInPlace = true; if (w.drift) ++g_w.rbDrift; else ++g_w.rbDebug; }
        }
        o.d.DestAccelerationStructureData = k.blas.Va();
        ops.push_back(o);
    }
    uint32_t postN = 0;
    for (Freeze& f : freezeNow) {
        AsOp o = {}; o.k = f.k; o.d.Inputs = f.in; o.d.DestAccelerationStructureData = f.k->compTemp.Va();
        o.scratch = f.scratch; o.post = true; o.postIdx = postN++;
        f.k->compRing = ring; f.k->compIdx = o.postIdx;
        ops.push_back(o);
    }
    if (!ops.empty()) {
        beginGpu();
        uint64_t so = 0;
        for (AsOp& o : ops) {
            o.d.ScratchAccelerationStructureData = g_scratch.Va() + so; so += o.scratch;
            if (o.post) {
                D3D12_RAYTRACING_ACCELERATION_STRUCTURE_POSTBUILD_INFO_DESC pb = {};
                pb.InfoType = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_POSTBUILD_INFO_COMPACTED_SIZE;
                pb.DestBuffer = g_post.Va() + (uint64_t(ring) * kMaxCompact + o.postIdx) * 8;
                cl->BuildRaytracingAccelerationStructure(&o.d, 1, &pb);
            } else cl->BuildRaytracingAccelerationStructure(&o.d, 0, nullptr);
        }
        bar.U(); bar.Flush(cl);
        if (postN && g_postReadPtr) {
            bar.T(g_post, kCS); bar.Flush(cl);
            cl->CopyBufferRegion(g_postRead.r.Get(), uint64_t(ring) * kMaxCompact * 8, g_post.r.Get(), uint64_t(ring) * kMaxCompact * 8, uint64_t(postN) * 8);
            bar.T(g_post, kUAV);
        }
    }
    // results: pose bookkeeping, the newly built compositions become the shown ones
    for (const AsOp& o : ops) {
        if (o.post) continue;
        Comp& k = *o.k;
        k.built = true; k.matsChanged = false;
        if (!(o.d.Inputs.Flags & D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PERFORM_UPDATE)) {
            k.buildT.resize(size_t(k.maxPal) * 3);
            for (uint32_t e = 0; e < k.maxPal; ++e) { k.buildT[e * 3] = k.mats[e * 12 + 3]; k.buildT[e * 3 + 1] = k.mats[e * 12 + 7]; k.buildT[e * 3 + 2] = k.mats[e * 12 + 11]; }
            k.drift = false;
        }
    }
    static std::vector<std::pair<uint32_t, Comp*>> switched;
    switched.clear();
    for (const Work& w : work) {
        if (w.op != BUILD_NEW || !w.k->built) continue;
        SlotState& st = g_slots[w.slot];
        ReleaseComp(st.cur, false);
        st.cur = std::move(st.next);
        g_shownGen[w.slot].store(st.cur->gen);
        switched.push_back({w.slot, st.cur.get()});
        if (g_builtLogs < kBuiltLogs) {
            ++g_builtLogs;
            Log("skin: slot %u built: generation %d, %u parts, %u triangles, %u vertices, BLAS %llu B (%.0f B/tri), %s", w.slot, st.cur->gen,
                st.cur->nparts, st.cur->tc, st.cur->vc, (unsigned long long)st.cur->preUpd.ResultDataMaxSizeInBytes,
                st.cur->tc ? double(st.cur->preUpd.ResultDataMaxSizeInBytes) / st.cur->tc : 0.0, "updatable");
        } else LogV("skin: slot %u built: generation %d, %u triangles", w.slot, st.cur->gen, st.cur->tc);
    }
    for (Comp* k : compactNow) {
        uint32_t slot = 0;
        for (uint32_t i = 0; i < RT_SKIN_MAX_SLOTS; ++i) if (g_slots[i].cur.get() == k) slot = i;
        if (g_builtLogs < kBuiltLogs) {
            ++g_builtLogs;
            Log("skin: slot %u built: generation %d, %u parts, %u triangles, %u vertices, BLAS %llu B (%.0f B/tri), compacted", slot, k->gen,
                k->nparts, k->tc, k->vc, (unsigned long long)k->blas.bytes, k->tc ? double(k->blas.bytes) / k->tc : 0.0);
        } else LogV("skin: slot %u frozen (compacted)", slot);
    }
    // the per-slot table rows (geometry triangle bases, colours) of a composition that is shown from this frame on
    if (!switched.empty() && scene) {
        beginGpu();
        const uint64_t ro = RingAlloc(switched.size() * RT_SKIN_MAX_SLOT_GEOMS * 32);
        if (ro != UINT64_MAX) {
            uint8_t* dst = g_ringPtr + ro;
            bar.T(si.geometries, kNPSR, kCD); bar.T(si.materials, kNPSR, kCD); bar.Flush(cl);
            for (size_t i = 0; i < switched.size(); ++i) {
                const uint32_t s = switched[i].first; const Comp& k = *switched[i].second;
                uint32_t geo[RT_SKIN_MAX_SLOT_GEOMS * 4] = {}; float mat[RT_SKIN_MAX_SLOT_GEOMS * 4] = {};
                for (uint32_t g = 0; g < RT_SKIN_MAX_SLOT_GEOMS; ++g) {
                    const uint32_t gg = g < k.ngeo ? g : 0;
                    geo[g * 4] = si.triBase[s] + k.geoTri[gg];
                    mat[g * 4] = k.geoCol[gg][0]; mat[g * 4 + 1] = k.geoCol[gg][1]; mat[g * 4 + 2] = k.geoCol[gg][2]; mat[g * 4 + 3] = 1.f;
                }
                const uint64_t o = i * RT_SKIN_MAX_SLOT_GEOMS * 32;
                std::memcpy(dst + o, geo, sizeof(geo)); std::memcpy(dst + o + sizeof(geo), mat, sizeof(mat));
                cl->CopyBufferRegion(si.geometries, uint64_t(si.geomBase[s]) * 16, g_ring.r.Get(), ro + o, sizeof(geo));
                cl->CopyBufferRegion(si.materials, uint64_t(si.matBase[s]) * 16, g_ring.r.Get(), ro + o + sizeof(geo), sizeof(mat));
            }
            bar.T(si.geometries, kCD, kNPSR); bar.T(si.materials, kCD, kNPSR); bar.Flush(cl);
        } else Log("skin: upload ring full: table rows of %zu slot(s) not written this frame", switched.size());
    }
    bar.Flush(cl);

    // the slot rows: transform, mask, BLAS (hidden rows: mask 0 on the placeholder BLAS)
    if (scene) {
        for (uint32_t s = 0; s < RT_SKIN_MAX_SLOTS; ++s) {
            if (si.row[s] < 0) continue;
            const Comp* k = g_slots[s].cur.get();
            if (k && k->built) DynamicSkinRow((uint32_t)si.row[s], k->root, k->poseMask ? k->poseMask : k->mask, k->blas.Va());
            else DynamicSkinRow((uint32_t)si.row[s], nullptr, 0, si.placeholderBlas);
        }
        if (refitInPlace) DynamicSkinRefit();
        // a new BLAS buffer can get the address of one freed a few frames ago: rebuild the TLAS on every switch anyway, so it
        // is never refitted across a composition change (the row may jump far, e.g. a slot handed to another character)
        if (!switched.empty() || !compactNow.empty() || unfrozen || cleared) DynamicSkinRebuild();
    }
    for (SlotState& st : g_slots) { if (st.cur) st.cur->poseNew = false; if (st.next) st.next->poseNew = false; }

    if (anyGpu && g_qheap && g_qread.r) {
        cl->EndQuery(g_qheap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, (UINT)ring * 2 + 1);
        cl->ResolveQueryData(g_qheap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, (UINT)ring * 2, 2, g_qread.r.Get(), uint64_t(ring) * 16);
        g_qPending[ring] = true;
    }
    const double cpu = ClockMs() - tCpu0;
    g_w.cpuSum += cpu; g_w.cpuMax = std::max(g_w.cpuMax, cpu);
    bool busy = !meshes.empty() || !poolCopies.empty() || !statCopies.empty() || !compactNow.empty() || !freezeNow.empty();
    for (const Work& w : work) if (w.op != REFIT && w.op != NONE) busy = true;
    if (!busy) { g_w.cpuSteadySum += cpu; g_w.cpuSteadyMax = std::max(g_w.cpuSteadyMax, cpu); ++g_w.steady; }
    LogV("skin: frame %llu render thread %.3f ms (meshes %zu, compositions %zu, builds %u, work %zu)", (unsigned long long)g_frame, cpu,
         meshes.size(), statCopies.size(), newBuilds, work.size());
    LogWindow();
    return anyGpu;
}

void SkinWarm()
{
    if (g_disabled.load() || !g_psoSkin) return;
    if (!g_fixedReady && !g_fixedFailed) Ask(W_FIXED, 1);
    for (SubPool* sp : g_subPools) if (sp->ch.empty()) Ask(sp->kind, sp->chunkBytes);
    if (!g_scratch.r) Ask(W_SCRATCH, kScratchFirst);
    if (!g_pool.b.r) Ask(W_MESH, kPoolFirst);
}

bool SkinCreate()
{
    if (!EnsurePsos()) { Log("skin: real character shapes unavailable this session"); return true; }   // never fatal
    SkinMotionCreatePsos();   // 1.4: the motion PSOs at INIT too (the driver compiles them here, not in a raid)
    if (!g_worker.joinable()) {
        { std::lock_guard<std::mutex> lk(g_wmx); g_wquit = false; for (uint64_t& r : g_wreq) r = 0; g_wdone.clear(); }
        for (bool& b : g_wbusy) b = false;
        try { g_worker = std::thread(WorkerLoop); } catch (...) { Log("skin: allocation worker could not start: real character shapes off"); g_disabled.store(true); }
    }
    return true;
}

void SkinSceneReset(bool gpuIdle)
{
    {
        std::lock_guard<std::mutex> lk(g_mx);
        g_stCmds.clear();
        for (PoseStage& p : g_stPose) { p.poses.clear(); p.mats.clear(); p.fresh = false; }
        for (int32_t& g : g_newest) g = 0;
        if (!gpuIdle) g_resetAsked = true;
    }
    if (gpuIdle) {
        DropSlots(true);
        g_sceneGen = 0xFFFFFFFFu;
        ProcessGarbage(true);
    }
}

void SkinRelease()
{
    if (g_worker.joinable()) {   // the worker first (it may be creating a buffer right now)
        { std::lock_guard<std::mutex> lk(g_wmx); g_wquit = true; }
        g_wcv.notify_all();
        g_worker.join();
    }
    {
        std::vector<WDone> done;
        { std::lock_guard<std::mutex> lk(g_wmx); done.swap(g_wdone); for (uint64_t& r : g_wreq) r = 0; g_wquit = false; }
        for (WDone& d : done) for (Buf& b : d.b) FreeWholeNow(b);
    }
    DropSlots(true);
    for (auto& kv : g_meshes) DestroyMesh(*kv.second, true);
    g_meshes.clear();
    {
        std::lock_guard<std::mutex> lk(g_mx);
        for (StagedMesh& m : g_stMeshes) { if (m.vb) m.vb->Release(); if (m.ib) m.ib->Release(); }
        g_stMeshes.clear(); g_stRelease.clear(); g_stCmds.clear();
        for (PoseStage& p : g_stPose) { p.poses.clear(); p.mats.clear(); p.fresh = false; }
        for (int32_t& g : g_newest) g = 0;
    }
    ProcessGarbage(true);
    if (g_ringPtr && g_ring.r) g_ring.r->Unmap(0, nullptr);
    if (g_qreadPtr && g_qread.r) g_qread.r->Unmap(0, nullptr);
    if (g_postReadPtr && g_postRead.r) g_postRead.r->Unmap(0, nullptr);
    for (Buf* b : {&g_pool.b, &g_ring, &g_qread, &g_post, &g_postRead, &g_scratch}) FreeWholeNow(*b);
    for (SubPool* p : g_subPools) { for (auto& c : p->ch) FreeWholeNow(c->b); p->ch.clear(); }
    g_pool = MeshPool(); g_ringPtr = nullptr; g_qreadPtr = nullptr; g_postReadPtr = nullptr;
    SkinMotionShutdown();   // 1.4 skin motion
    g_qheap.Reset(); g_rs.Reset(); g_psoSkin.Reset(); g_psoNormals.Reset(); g_disabled.store(false);
    g_fixedReady = false; g_fixedFailed = false;
    for (bool& b : g_wbusy) b = false;
    for (bool& b : g_wfailed) b = false;
    g_cl4.Reset(); g_clRaw = nullptr;
    for (bool& q : g_qPending) q = false;
    g_sceneGen = 0xFFFFFFFFu; g_memBlasUsed = 0;
}

} // namespace rt

// =================================================================================================================
// exports (main thread; no D3D work besides COM AddRef)
// =================================================================================================================
using namespace rt;

extern "C" RT_API int32_t RtSkinAddMesh(const RtSkinMeshDesc* d)
{
    if (!d || d->structSize != sizeof(RtSkinMeshDesc)) return -RT_STATUS_BAD_PARAMS;
    if (Status() >= RT_STATUS_FATAL_FIRST || g_disabled.load()) return -2;
    try {   // no C++ exception may unwind into Mono
        if (d->vertexCount < 1 || d->vertexCount > RT_SKIN_MAX_MESH_VERTS || d->boneCount < 0 || d->boneCount > 65535) return -RT_STATUS_BAD_PARAMS;
        StagedMesh m;
        m.flags = d->flags & (RT_SKM_RIGID | RT_SKM_D3D11); m.vc = (uint32_t)d->vertexCount; m.bones = d->boneCount;
        if (m.flags & RT_SKM_D3D11) {
            const RtMeshDesc& g = d->d3d11;
            if (!(m.flags & RT_SKM_RIGID) || !g.vertexBuffer || !g.indexBuffer || !d->submeshes || d->submeshCount < 1 || d->submeshCount > 1024 ||
                (g.positionFormat != RT_POS_FLOAT32 && g.positionFormat != RT_POS_FLOAT16) || (g.indexFormat != 0 && g.indexFormat != 1) ||
                g.vertexStride <= 0 || g.positionOffset < 0 || g.vertexCount != d->vertexCount) return -RT_STATUS_BAD_PARAMS;
            m.d11 = g; m.subs.assign(d->submeshes, d->submeshes + d->submeshCount);
        } else {
            if (!d->positions || !d->indices || d->indexCount < 3 || d->indexCount % 3 != 0 || d->indexCount / 3 > RT_SKIN_MAX_SLOT_TRIS) return -RT_STATUS_BAD_PARAMS;
            m.pos.assign(d->positions, d->positions + size_t(m.vc) * 3);
            m.idx.assign(d->indices, d->indices + d->indexCount);
            for (uint32_t& v : m.idx) if (v >= m.vc) return -RT_STATUS_BAD_PARAMS;
            if (d->boneWeights && !(m.flags & RT_SKM_RIGID)) {
                const uint8_t* b = static_cast<const uint8_t*>(d->boneWeights);
                m.bw.assign(b, b + size_t(m.vc) * 32);
            } else m.flags |= RT_SKM_RIGID;
            if (d->bindposes && d->boneCount > 0 && !(m.flags & RT_SKM_RIGID)) m.bind.assign(d->bindposes, d->bindposes + size_t(d->boneCount) * 12);
        }
        std::lock_guard<std::mutex> lk(g_mx);
        if (g_nextMesh == INT32_MAX) return -1;
        m.id = g_nextMesh++;
        if (m.flags & RT_SKM_D3D11) {
            m.vb = static_cast<IUnknown*>(m.d11.vertexBuffer); m.ib = static_cast<IUnknown*>(m.d11.indexBuffer);
            m.vb->AddRef(); m.ib->AddRef();
        }
        const int32_t id = m.id;
        g_stMeshes.push_back(std::move(m));
        return id;
    } catch (...) { return -1; }
}

extern "C" RT_API int32_t RtSkinReleaseMesh(int32_t mesh)
{
    if (mesh < 0) return -RT_STATUS_BAD_PARAMS;
    try {
        std::lock_guard<std::mutex> lk(g_mx);
        g_stRelease.push_back(mesh);
        return 0;
    } catch (...) { return -1; }
}

extern "C" RT_API int32_t RtSkinSetSlot(int32_t slot, int32_t row, const RtSkinPart* parts, int32_t n, const uint16_t* palette,
                                        int32_t nPal, uint32_t flags)
{
    if (slot < 0 || slot >= RT_SKIN_MAX_SLOTS) return -RT_STATUS_BAD_PARAMS;
    try {
        if (n < 0) {   // query
            std::lock_guard<std::mutex> lk(g_mx);
            const int32_t newest = g_newest[slot];
            if (newest == 0) return RT_SKIN_SLOT_EMPTY;
            if (g_failGen[slot].load() == newest) return RT_SKIN_SLOT_FAILED;
            const int32_t shown = g_shownGen[slot].load();
            if (shown == newest) return RT_SKIN_SLOT_SHOWN;
            return shown > 0 ? RT_SKIN_SLOT_SHOWN_OLD : RT_SKIN_SLOT_PENDING;
        }
        SlotCmd c; c.slot = slot; c.row = row; c.flags = flags;
        if (n > 0) {
            if (!parts || n > RT_SKIN_MAX_PARTS || !palette || nPal < 1 || nPal > RT_SKIN_MAX_PALETTE * 4) return -RT_STATUS_BAD_PARAMS;
            for (int32_t i = 0; i < nPal; ++i) if (palette[i] != RT_SKIN_PALETTE_DROP && palette[i] >= RT_SKIN_MAX_PALETTE) return -RT_STATUS_BAD_PARAMS;
            c.parts.assign(parts, parts + n); c.pal.assign(palette, palette + nPal);
        }
        std::lock_guard<std::mutex> lk(g_mx);
        if (n > 0) { if (g_nextGen >= INT32_MAX - 1) g_nextGen = 0; c.gen = ++g_nextGen; }
        g_newest[slot] = c.gen;
        g_stCmds.push_back(std::move(c));
        return n > 0 ? g_nextGen : 0;
    } catch (...) { return -1; }
}

extern "C" RT_API int32_t RtSkinSubmitPose(int32_t ringSlot, const RtSkinPose* poses, int32_t n, const float* mats3x4, int32_t nMats)
{
    if (n < 0 || nMats < 0 || (n > 0 && !poses) || (nMats > 0 && !mats3x4) || n > RT_SKIN_MAX_SLOTS * 4 || nMats > RT_SKIN_MAX_SLOTS * RT_SKIN_MAX_PALETTE)
        return -RT_STATUS_BAD_PARAMS;
    try {
        std::lock_guard<std::mutex> lk(g_mx);
        PoseStage& p = g_stPose[ringSlot & (RT_RING - 1)];
        p.poses.assign(poses, poses + n);
        p.mats.assign(mats3x4, mats3x4 + size_t(nMats) * 12);
        p.fresh = true;
        return n;
    } catch (...) { return -1; }
}

// ---- 1.4: character motion from the skinned BLAS (feature "skin-motion": RT_FF_SKIN_MOTION,
// RT_EXT_SKIN_MOTION, pass 12, t27 SkinPrevPos, u30 SkinMotionOut -> RT_SHARED_SKIN_MOTION; shaders/skin_motion.hlsl).
//   SkinMotionPrewarm   PREWARM with RT_FF_SKIN_MOTION: the t27 buffer (header + triangle records) and the u30 target;
//                       (0, 0) releases both (the GPU is idle there: FrameEnsureSize / FrameRelease quiesce first).
//   SkinMotionRecord    list A, scene update, after the TLAS update: (1) the header of last frame's records (which slot rows
//                       still show the composition they were stored for, and its previous root-to-world), (2) CSSkinMotion
//                       over the render size (frame root signature, pass 12), (3) CSSkinMotionStore per shown composition:
//                       this frame's root-space triangle positions for the next frame. A slot's records are valid only for
//                       the very next SkinRecord frame (g_frame + 1) and the same composition (pointer + generation).
//   Nothing is created, recorded or bound without the prewarm bit; the feature off leaves every other pass bit-identical.
namespace rt {
namespace {
constexpr uint32_t kSkmSlotBytes   = 96;                                    // header record (skin_motion.hlsl; 64 before 1.4)
constexpr uint32_t kSkmHeaderBytes = RT_SKIN_MAX_SLOTS * kSkmSlotBytes;     // 4608
constexpr uint64_t kSkmDataBytes   = 16ull << 20;                           // triangle records: 36 B each, ~466k triangles
constexpr uint32_t kSkmTriBytes    = 36;
constexpr uint32_t kSkmNone        = 0xFFFFFFFFu;
static_assert(kSkmHeaderBytes % 256 == 0, "t27 header is a whole number of 256-byte blocks");
// dataFrame (1.4): the SkinRecord frame whose positions the slot's triangle records hold (stored then, or kept since)
struct SkmRec { const Comp* comp = nullptr; int32_t gen = 0; int32_t row = -1; uint32_t triBase = 0, off = 0, tc = 0; float root[12] = {}; uint64_t dataFrame = 0; };
struct Skm {
    Buf buf;                                   // t27: header + triangle records (DEFAULT, UAV-capable)
    uint32_t w = 0, h = 0;                     // u30 = a view of RT_SHARED_SKIN_MOTION (Frame.cpp FrameSkinMotionShared)
    ComPtr<ID3D12RootSignature> rsStore;
    ComPtr<ID3D12PipelineState> psoMotion, psoStore;
    bool psoTried = false;
    SkmRec last[RT_SKIN_MAX_SLOTS];
    uint64_t lastFrame = 0;                    // g_frame of the last store (0 = none)
    // merge (SkinMotionMergeFsr via Fsr.cpp's g_skinMotionMerge): own root signature + a shader-visible heap of kSkmmSets x 2 descriptors (SRV, UAV)
    ComPtr<ID3D12RootSignature> rsMerge;
    ComPtr<ID3D12PipelineState> psoMerge;
    ComPtr<ID3D12DescriptorHeap> heapMerge;
    UINT heapInc = 0; uint32_t heapNext = 0;
    bool mergeOk = false;                      // PSO + heap made and the self-check passed
    bool selfChecked = false;                  // the self-check ran (once per session, at the first prewarm with the feature)
    bool mergePending = false;                 // the newest SkinMotionRecord wrote motion values (valid slots > 0): the next merge uses it
    uint32_t refusedLogged = 0;                // bit per refusal reason, logged once each
    uint32_t merges = 0, mergeSkips = 0;       // 10 s window
    // 10 s window
    uint32_t frames = 0, validSum = 0, storeTris = 0, over = 0; ULONGLONG t0 = 0;
    bool overLogged = false;
    // 1.4: the pixel rectangle [x0, x1) x [y0, y1) of rectTarget outside which it holds RT_SKM_NONE (only the last pass
    // can have left motion values, and only inside the projected boxes it was given); a new target: the whole of it.
    // Window counters: passes skipped, slot stores kept, slot-frames without a box / own view model, dispatched pixels.
    ID3D12Resource* rectTarget = nullptr;
    uint32_t dirty[4] = {};
    uint32_t passSkips = 0, storeKeeps = 0, noBox = 0, localSlots = 0;
    uint64_t pxDispatched = 0, pxFull = 0;
} g_skm;
constexpr uint32_t kSkmmSets = 16;             // descriptor pairs in the merge heap: > frames in flight (RT_RING) x calls per frame

ID3D12RootSignature* SkmFrameRs();

bool SkmPsos()
{
    if (g_skm.psoMotion && g_skm.psoStore) return true;
    if (g_skm.psoTried) return false;
    g_skm.psoTried = true;
    ID3D12Device5* dev = G().d12.Get();
    ID3D12RootSignature* frs = SkmFrameRs();
    size_t n1 = 0, n2 = 0;
    const void* b1 = FrameShaderBlob("skin_motion_CSSkinMotion", &n1);
    const void* b2 = FrameShaderBlob("skin_motion_CSSkinMotionStore", &n2);
    HRESULT hr = E_FAIL;
    if (dev && frs && b1 && b2) {
        D3D12_COMPUTE_PIPELINE_STATE_DESC d = {};
        d.pRootSignature = frs; d.CS.pShaderBytecode = b1; d.CS.BytecodeLength = n1;
        hr = dev->CreateComputePipelineState(&d, IID_PPV_ARGS(&g_skm.psoMotion));
        if (SUCCEEDED(hr)) hr = dev->CreateRootSignature(0, b2, n2, IID_PPV_ARGS(&g_skm.rsStore));
        if (SUCCEEDED(hr)) {
            d.pRootSignature = g_skm.rsStore.Get(); d.CS.pShaderBytecode = b2; d.CS.BytecodeLength = n2;
            hr = dev->CreateComputePipelineState(&d, IID_PPV_ARGS(&g_skm.psoStore));
        }
    }
    if (SUCCEEDED(hr)) {   // the merge (optional: without it the motion still feeds debug view 38)
        size_t n3 = 0;
        const void* b3 = FrameShaderBlob("skin_motion_CSSkinMotionMerge", &n3);
        HRESULT hm = b3 ? dev->CreateRootSignature(0, b3, n3, IID_PPV_ARGS(&g_skm.rsMerge)) : E_FAIL;
        if (SUCCEEDED(hm)) {
            D3D12_COMPUTE_PIPELINE_STATE_DESC d = {};
            d.pRootSignature = g_skm.rsMerge.Get(); d.CS.pShaderBytecode = b3; d.CS.BytecodeLength = n3;
            hm = dev->CreateComputePipelineState(&d, IID_PPV_ARGS(&g_skm.psoMerge));
        }
        if (SUCCEEDED(hm)) {
            D3D12_DESCRIPTOR_HEAP_DESC hd = {};
            hd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV; hd.NumDescriptors = kSkmmSets * 2; hd.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
            hm = dev->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&g_skm.heapMerge));
            g_skm.heapInc = dev->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        }
        if (FAILED(hm)) {
            Log("skin motion: merge pipeline not created (0x%08lx, kernel %s): the motion is not merged into FSR / FG motion", (unsigned long)hm, b3 ? "found" : "MISSING");
            g_skm.rsMerge.Reset(); g_skm.psoMerge.Reset(); g_skm.heapMerge.Reset();
        }
    }
    if (FAILED(hr)) {
        Log("skin motion: pipeline creation failed (0x%08lx, kernels %s, frame root signature %s): character motion off",
            (unsigned long)hr, (b1 && b2) ? "found" : "MISSING", frs ? "present" : "missing");
        g_skm.psoMotion.Reset(); g_skm.psoStore.Reset(); g_skm.rsStore.Reset();
        return false;
    }
    return true;
}

void SkmReleaseResources()
{
    g_skinMotionMerge = nullptr;   // the FSR hook: no merge without the feature's resources
    if (g_skm.buf.r) FreeWholeNow(g_skm.buf);
    g_skm.w = g_skm.h = 0;
    for (SkmRec& r : g_skm.last) r = SkmRec();
    g_skm.lastFrame = 0;
    g_skm.rectTarget = nullptr;
}

void SkmLogWindow(uint32_t valid, uint32_t tris)
{
    ++g_skm.frames; g_skm.validSum += valid; g_skm.storeTris = std::max(g_skm.storeTris, tris);
    const ULONGLONG now = GetTickCount64();
    if (!g_skm.t0) { g_skm.t0 = now; return; }
    if (now - g_skm.t0 < 10000) return;
    Log("skin motion: %u frames, %.1f slots with last-frame data on average, up to %u triangles stored (%.1f of %.0f MB), %u slot-frames over the budget, "
        "%u merges into the FSR motion (%u calls without values); %u passes skipped (no character slot, target already empty), "
        "%.1f %% of the pixels dispatched, %u slot stores kept (pose unchanged), %u slot-frames of own view model / body not stored "
        "(mask without CHARACTER), %u slot-frames without a box",
        g_skm.frames, g_skm.frames ? double(g_skm.validSum) / g_skm.frames : 0.0, g_skm.storeTris,
        ToMB(uint64_t(g_skm.storeTris) * kSkmTriBytes), ToMB(kSkmDataBytes), g_skm.over, g_skm.merges, g_skm.mergeSkips,
        g_skm.passSkips, g_skm.pxFull ? 100.0 * double(g_skm.pxDispatched) / double(g_skm.pxFull) : 0.0, g_skm.storeKeeps, g_skm.localSlots, g_skm.noBox);
    g_skm.frames = g_skm.validSum = g_skm.storeTris = g_skm.over = 0; g_skm.merges = g_skm.mergeSkips = 0; g_skm.t0 = now;
    g_skm.passSkips = g_skm.storeKeeps = g_skm.noBox = g_skm.localSlots = 0; g_skm.pxDispatched = g_skm.pxFull = 0;
}
} // namespace

ID3D12RootSignature* FrameRootSignature();   // Frame.cpp (Capture.h)
namespace { ID3D12RootSignature* SkmFrameRs() { return FrameRootSignature(); } }
bool SkinMotionCreatePsos() { return SkmPsos(); }

// ---- merge into the FSR / FG motion (SkinMotionMergeFsr) ----------------------------------------------------------------
namespace {
bool IsRg16(DXGI_FORMAT f) { return f == DXGI_FORMAT_R16G16_FLOAT || f == DXGI_FORMAT_R16G16_TYPELESS; }
// Records CSSkinMotionMerge: dst takes src where src is a motion value. src / dst are moved from their given states to
// NON_PIXEL_SHADER_RESOURCE / UNORDERED_ACCESS and back. Sets the list's descriptor heaps, root signature and PSO.
void SkmMergeRecord(ID3D12GraphicsCommandList* cl, ID3D12Resource* src, D3D12_RESOURCE_STATES srcSt, ID3D12Resource* dst,
                    D3D12_RESOURCE_STATES dstSt, uint32_t w, uint32_t h)
{
    ID3D12Device5* dev = G().d12.Get();
    const uint32_t set = g_skm.heapNext++ % kSkmmSets;
    D3D12_CPU_DESCRIPTOR_HANDLE cpu = g_skm.heapMerge->GetCPUDescriptorHandleForHeapStart();
    cpu.ptr += SIZE_T(set) * 2 * g_skm.heapInc;
    D3D12_SHADER_RESOURCE_VIEW_DESC sv = {};
    sv.Format = DXGI_FORMAT_R16G16_FLOAT; sv.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
    sv.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING; sv.Texture2D.MipLevels = 1;
    dev->CreateShaderResourceView(src, &sv, cpu);
    D3D12_CPU_DESCRIPTOR_HANDLE cpuU = cpu; cpuU.ptr += g_skm.heapInc;
    D3D12_UNORDERED_ACCESS_VIEW_DESC uv = {};
    uv.Format = DXGI_FORMAT_R16G16_FLOAT; uv.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
    dev->CreateUnorderedAccessView(dst, nullptr, &uv, cpuU);
    D3D12_GPU_DESCRIPTOR_HANDLE gpu = g_skm.heapMerge->GetGPUDescriptorHandleForHeapStart();
    gpu.ptr += UINT64(set) * 2 * g_skm.heapInc;
    Bar bar;
    bar.T(src, srcSt, kNPSR); bar.T(dst, dstSt, kUAV); bar.Flush(cl);
    ID3D12DescriptorHeap* heaps[] = { g_skm.heapMerge.Get() };
    cl->SetDescriptorHeaps(1, heaps);
    cl->SetComputeRootSignature(g_skm.rsMerge.Get());
    cl->SetPipelineState(g_skm.psoMerge.Get());
    const uint32_t c[4] = { w, h, 0u, 0u };
    cl->SetComputeRoot32BitConstants(0, 4, c, 0);
    cl->SetComputeRootDescriptorTable(1, gpu);
    cl->Dispatch((w + 7) / 8, (h + 7) / 8, 1);
    bar.U(); bar.T(src, kNPSR, srcSt); bar.T(dst, kUAV, dstSt); bar.Flush(cl);
}

uint16_t SkmHalf(float f)   // exact for the self-check's values (normal halves, 65504, NaN)
{
    uint32_t x; std::memcpy(&x, &f, 4);
    const uint32_t sgn = (x >> 16) & 0x8000u;
    if ((x & 0x7F800000u) == 0x7F800000u) return (uint16_t)(sgn | 0x7C00u | ((x & 0x7FFFFFu) ? 0x200u : 0u));
    const int e = (int)((x >> 23) & 0xFFu) - 127 + 15;
    if (e <= 0) return (uint16_t)sgn;
    if (e >= 31) return (uint16_t)(sgn | 0x7C00u);
    return (uint16_t)(sgn | ((uint32_t)e << 10) | ((x >> 13) & 0x3FFu));
}

// Once per session (first prewarm with the feature): the merge kernel on a 64 x 1 pattern of motion values, RT_SKM_NONE, NaN,
// +-1000 and +-65504 over a target filled with (7, 7); a texel must hold the source exactly where the source is a value and
// (7, 7) everywhere else. Failing = the merge stays off for the session. Log: "skin motion: merge self-check PASS / FAIL".
bool SkmMergeSelfCheck()
{
    ID3D12Device5* dev = G().d12.Get();
    constexpr uint32_t N = 64;
    uint16_t src[N * 2], dst[N * 2], want[N * 2];
    uint32_t nValid = 0;
    for (uint32_t i = 0; i < N; ++i) {
        float a = 0.f, b = 0.f; bool valid = true;
        switch (i % 6) {
        case 0: a = 0.001f * float(i); b = -0.0005f * float(i); break;          // values (0, 0 at i = 0)
        case 1: a = -0.25f; b = 0.75f; break;
        case 2: a = 65504.f; b = 65504.f; valid = false; break;                  // RT_SKM_NONE
        case 3: a = std::nanf(""); b = 0.f; valid = false; break;                // NaN
        case 4: a = 1000.f; b = 0.f; valid = false; break;                       // the limit itself: not a value
        default: a = 0.5f; b = -65504.f; valid = false; break;                   // one component out of range
        }
        src[i * 2] = SkmHalf(a); src[i * 2 + 1] = SkmHalf(b);
        dst[i * 2] = dst[i * 2 + 1] = 0x4700u;                                   // 7.0
        want[i * 2] = valid ? src[i * 2] : 0x4700u; want[i * 2 + 1] = valid ? src[i * 2 + 1] : 0x4700u;
        nValid += valid;
    }
    D3D12_HEAP_PROPERTIES hp = {}; hp.Type = D3D12_HEAP_TYPE_DEFAULT;
    D3D12_RESOURCE_DESC td = {};
    td.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D; td.Width = N; td.Height = 1; td.DepthOrArraySize = 1; td.MipLevels = 1;
    td.Format = DXGI_FORMAT_R16G16_FLOAT; td.SampleDesc.Count = 1;
    ComPtr<ID3D12Resource> ts, tdst;
    HRESULT hr = dev->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &td, kCD, nullptr, IID_PPV_ARGS(&ts));
    td.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
    if (SUCCEEDED(hr)) hr = dev->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &td, kCD, nullptr, IID_PPV_ARGS(&tdst));
    ComPtr<ID3D12Resource> up = SUCCEEDED(hr) ? CreateBuffer(1024, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ, D3D12_RESOURCE_FLAG_NONE, "ToastRT skin motion self-check up") : nullptr;
    ComPtr<ID3D12Resource> rb = up ? CreateBuffer(256, D3D12_HEAP_TYPE_READBACK, kCD, D3D12_RESOURCE_FLAG_NONE, "ToastRT skin motion self-check rb") : nullptr;
    if (!rb) { Log("skin motion: merge self-check FAIL (resources not created, 0x%08lx): merge off", (unsigned long)hr); return false; }
    void* m = nullptr; D3D12_RANGE none = {0, 0};
    if (FAILED(up->Map(0, &none, &m)) || !m) { Log("skin motion: merge self-check FAIL (map): merge off"); return false; }
    std::memcpy(m, src, sizeof(src)); std::memcpy(static_cast<uint8_t*>(m) + 512, dst, sizeof(dst));
    up->Unmap(0, nullptr);
    ID3D12GraphicsCommandList4* cl = OneShotBegin();
    if (!cl) { Log("skin motion: merge self-check FAIL (no one-shot list): merge off"); return false; }
    auto fp = [&](uint64_t off) {
        D3D12_PLACED_SUBRESOURCE_FOOTPRINT f = {}; f.Offset = off;
        f.Footprint.Format = DXGI_FORMAT_R16G16_FLOAT; f.Footprint.Width = N; f.Footprint.Height = 1; f.Footprint.Depth = 1; f.Footprint.RowPitch = 256;
        return f;
    };
    D3D12_TEXTURE_COPY_LOCATION a = {}, b = {};
    a.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX; b.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
    a.pResource = ts.Get(); b.pResource = up.Get(); b.PlacedFootprint = fp(0); cl->CopyTextureRegion(&a, 0, 0, 0, &b, nullptr);
    a.pResource = tdst.Get(); b.PlacedFootprint = fp(512); cl->CopyTextureRegion(&a, 0, 0, 0, &b, nullptr);
    Bar bar; bar.T(ts.Get(), kCD, kNPSR); bar.Flush(cl);
    SkmMergeRecord(cl, ts.Get(), kNPSR, tdst.Get(), kCD, N, 1);
    bar.T(tdst.Get(), kCD, kCS); bar.Flush(cl);
    a.pResource = tdst.Get(); b.pResource = rb.Get(); b.PlacedFootprint = fp(0);
    cl->CopyTextureRegion(&b, 0, 0, 0, &a, nullptr);
    if (!OneShotSubmitAndWait()) { Log("skin motion: merge self-check FAIL (GPU did not finish): merge off"); return false; }
    D3D12_RANGE rr = {0, 256};
    if (FAILED(rb->Map(0, &rr, &m)) || !m) { Log("skin motion: merge self-check FAIL (readback map): merge off"); return false; }
    uint16_t got[N * 2]; std::memcpy(got, m, sizeof(got)); rb->Unmap(0, &none);
    uint32_t bad = 0, firstBad = N, written = 0;
    for (uint32_t i = 0; i < N; ++i) {
        const bool ok = got[i * 2] == want[i * 2] && got[i * 2 + 1] == want[i * 2 + 1];
        if (!ok) { ++bad; if (firstBad == N) firstBad = i; }
        written += got[i * 2] != 0x4700u || got[i * 2 + 1] != 0x4700u;
    }
    if (bad) {
        Log("skin motion: merge self-check FAIL (%u of %u texels wrong, first %u: 0x%04x 0x%04x, want 0x%04x 0x%04x): merge off", bad, N, firstBad,
            got[firstBad * 2], got[firstBad * 2 + 1], want[firstBad * 2], want[firstBad * 2 + 1]);
        return false;
    }
    Log("skin motion: merge self-check PASS (%u texels: %u values written, %u none / NaN / out of range untouched)", N, nValid, N - nValid);
    (void)written;
    return true;
}
} // namespace

// RT_SHARED_SKIN_MOTION, D3D12 side (Frame.cpp): render size R16G16_FLOAT, UAV-capable, COMMON at every list
// boundary; valid inside SkinMotionPrewarm (true path), at SkinMotionWriteViews and SkinMotionRecord. u30 is a view of it.
ID3D12Resource* FrameSkinMotionShared();
bool SkinMotionMergeFsr(ID3D12GraphicsCommandList* cl, ID3D12Resource* motion, uint32_t w, uint32_t h);   // below (the FSR hook)

bool SkinMotionPrewarm(uint32_t w, uint32_t h)
{
    if (w == 0 || h == 0) { SkmReleaseResources(); return false; }
    if (!SkmPsos()) return false;
    ID3D12Resource* target = FrameSkinMotionShared();
    if (!target) { Log("skin motion: RT_SHARED_SKIN_MOTION missing at PREWARM: character motion off"); return false; }
    const D3D12_RESOURCE_DESC td = target->GetDesc();
    if (td.Width != w || td.Height != h || td.Format != DXGI_FORMAT_R16G16_FLOAT || !(td.Flags & D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS)) {
        Log("skin motion: RT_SHARED_SKIN_MOTION is %llux%u format %d flags 0x%x, not %ux%u R16G16_FLOAT with UAV: character motion off",
            (unsigned long long)td.Width, td.Height, (int)td.Format, (unsigned)td.Flags, w, h);
        return false;
    }
    g_skm.w = w; g_skm.h = h;
    for (SkmRec& r : g_skm.last) r = SkmRec();
    g_skm.lastFrame = 0;
    g_skm.rectTarget = nullptr;   // a new (or re-made) target: written in full by the next pass
    if (g_skm.buf.r) return true;
    const uint64_t bytes = kSkmHeaderBytes + kSkmDataBytes;
    g_skm.buf.r = CreateBuffer(bytes, D3D12_HEAP_TYPE_DEFAULT, kNPSR, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, "ToastRT skin motion t27");
    if (!g_skm.buf.r) { Log("skin motion: t27 buffer (%.0f MB) not created: character motion off", ToMB(bytes)); g_skm.w = g_skm.h = 0; return false; }
    g_skm.buf.bytes = bytes; g_skm.buf.st = kNPSR;
    g_mem += bytes; TrackMemory(kGroup, (int64_t)bytes);
    Log("skin motion: ready (%ux%u, u30 = RT_SHARED_SKIN_MOTION; t27 %.1f MB: %u-slot header + %.0f MB of triangle records)", w, h, ToMB(bytes),
        (unsigned)RT_SKIN_MAX_SLOTS, ToMB(kSkmDataBytes));
    if (!g_skm.selfChecked && g_skm.psoMerge && g_skm.heapMerge) {   // PREWARM runs after a QuiesceGpu: a one-shot list may wait here
        g_skm.selfChecked = true;
        g_skm.mergeOk = SkmMergeSelfCheck();
    }
    g_skinMotionMerge = g_skm.mergeOk ? &SkinMotionMergeFsr : nullptr;   // the FSR hook (Fsr.cpp defines the pointer)
    return true;
}

void SkinMotionWriteViews(D3D12_CPU_DESCRIPTOR_HANDLE cpuT27, D3D12_CPU_DESCRIPTOR_HANDLE cpuU30)
{
    D3D12_SHADER_RESOURCE_VIEW_DESC s = {};
    s.Format = DXGI_FORMAT_R32_TYPELESS;
    s.ViewDimension = D3D12_SRV_DIMENSION_BUFFER;
    s.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    s.Buffer.FirstElement = 0;
    s.Buffer.NumElements = g_skm.buf.r ? (UINT)(g_skm.buf.bytes / 4) : 1u;
    s.Buffer.Flags = D3D12_BUFFER_SRV_FLAG_RAW;
    G().d12->CreateShaderResourceView(g_skm.buf.r.Get(), &s, cpuT27);        // t27 (null raw view without the feature)
    D3D12_UNORDERED_ACCESS_VIEW_DESC u = {};
    u.Format = DXGI_FORMAT_R16G16_FLOAT;
    u.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
    ID3D12Resource* target = g_skm.buf.r ? FrameSkinMotionShared() : nullptr;
    G().d12->CreateUnorderedAccessView(target, nullptr, &u, cpuU30);        // u30 (null RG16F view without the feature)
}

void SkinMotionShutdown()   // SkinRelease (SHUTDOWN, GPU idle): resources and pipelines
{
    SkmReleaseResources();
    g_skm.psoMotion.Reset(); g_skm.psoStore.Reset(); g_skm.rsStore.Reset(); g_skm.psoTried = false;
    g_skm.psoMerge.Reset(); g_skm.rsMerge.Reset(); g_skm.heapMerge.Reset(); g_skm.mergeOk = false; g_skm.selfChecked = false;
    g_skm.mergePending = false; g_skm.refusedLogged = 0;
}

// 1.4: slot k's world box this frame (header floats 16..23: min.xyz, 0, max.xyz, 0): its root-space box (SkinBound) through
// this frame's root-to-world (= the TLAS row's transform), + 2 cm and a relative float margin. No box: the whole space.
static void SkmWorldBox(const Comp& k, float* o)
{
    if (!k.haveBound) {
        ++g_skm.noBox;
        o[0] = o[1] = o[2] = -1.0e30f; o[4] = o[5] = o[6] = 1.0e30f; o[3] = o[7] = 0.f;
        return;
    }
    const float* R = k.root;
    float c[3], h[3];
    for (int a = 0; a < 3; ++a) { c[a] = 0.5f * (k.bmin[a] + k.bmax[a]); h[a] = 0.5f * (k.bmax[a] - k.bmin[a]); }
    for (int i = 0; i < 3; ++i) {
        const float* r = R + i * 4;
        const float wc = r[0] * c[0] + r[1] * c[1] + r[2] * c[2] + r[3];
        const float wh = std::fabs(r[0]) * h[0] + std::fabs(r[1]) * h[1] + std::fabs(r[2]) * h[2];
        const float sl = 0.02f + 1.0e-5f * (std::fabs(wc) + wh);
        o[i] = wc - wh - sl; o[4 + i] = wc + wh + sl;
    }
    o[3] = o[7] = 0.f;
}

// 1.4: the pixels whose depth point can lie within the ray window of world box b (SkmWorldBox): the box grown by the
// largest window at its distance, its 8 corners through the unjittered worldToClip (column-major, as the shader's
// gWorldToClip), 2 px for the jittered depth reconstruction and rounding. false = cannot bound it (no box, a corner at or
// behind the camera plane, not finite): the whole target. r = [x0, x1) x [y0, y1), may be empty.
static bool SkmScreenRect(const float* b, const RtFrameConstants& g, uint32_t W, uint32_t H, uint32_t* r)
{
    if (b[0] <= -1.0e29f) return false;
    float dmax = 0.f;
    for (int c = 0; c < 8; ++c) {
        const float x = (c & 1) ? b[4] : b[0], y = (c & 2) ? b[5] : b[1], z = (c & 4) ? b[6] : b[2];
        const float dx = x - g.cameraPos.x, dy = y - g.cameraPos.y, dz = z - g.cameraPos.z;
        dmax = std::max(dmax, std::sqrt(dx * dx + dy * dy + dz * dz));
    }
    const float win = (0.03f + 0.005f * dmax) * 1.05f + 0.01f;   // skin_motion.hlsl RtSkmWindow at the farthest point it can reach
    const float* M = g.worldToClip.m;
    float u0 = 1.0e30f, v0 = 1.0e30f, u1 = -1.0e30f, v1 = -1.0e30f;
    for (int c = 0; c < 8; ++c) {
        const float x = (c & 1) ? b[4] + win : b[0] - win, y = (c & 2) ? b[5] + win : b[1] - win, z = (c & 4) ? b[6] + win : b[2] - win;
        const float cx = M[0] * x + M[4] * y + M[8] * z + M[12], cy = M[1] * x + M[5] * y + M[9] * z + M[13];
        const float cw = M[3] * x + M[7] * y + M[11] * z + M[15];
        if (!(cw > 1.0e-4f) || !std::isfinite(cx) || !std::isfinite(cy)) return false;
        const float u = (cx / cw * 0.5f + 0.5f) * float(W) - 0.5f, v = (0.5f - cy / cw * 0.5f) * float(H) - 0.5f;   // pixel centres
        u0 = std::min(u0, u); u1 = std::max(u1, u); v0 = std::min(v0, v); v1 = std::max(v1, v);
    }
    auto clampPx = [](float f, uint32_t n) { return f <= 0.f ? 0u : f >= float(n) ? n : (uint32_t)f; };
    r[0] = clampPx(std::floor(u0) - 2.f, W); r[1] = clampPx(std::floor(v0) - 2.f, H);
    r[2] = clampPx(std::ceil(u1) + 3.f, W);  r[3] = clampPx(std::ceil(v1) + 3.f, H);
    return true;
}
static void SkmRectUnion(uint32_t* a, const uint32_t* b)
{
    if (b[0] >= b[2] || b[1] >= b[3]) return;
    if (a[0] >= a[2] || a[1] >= a[3]) { std::memcpy(a, b, 16); return; }
    a[0] = std::min(a[0], b[0]); a[1] = std::min(a[1], b[1]); a[2] = std::max(a[2], b[2]); a[3] = std::max(a[3], b[3]);
}

bool SkinMotionRecord(ID3D12GraphicsCommandList* cl, int ring, const RtFrameParams& p)
{
    (void)ring;
    g_skm.mergePending = false;
    ID3D12Resource* target = FrameSkinMotionShared();
    if (!g_skm.buf.r || !target || !g_skm.psoMotion || !(p.flags & RT_FF_SKIN_MOTION)) return false;
    SceneSkinInfo si;
    const bool scene = SceneSkinInfoGet(si) && !g_disabled.load() && g_psoSkin;
    // 1.4: the pass's ray uses RT_MASK_CHARACTER only: a slot whose instance mask this frame lacks it (the own view model
    // and body: RT_MASK_LOCAL) can never be matched, so it gets no header record and no triangle records
    auto rayCanHit = [](const Comp* k) { const uint32_t m = k->poseMask ? k->poseMask : k->mask; return (m & RT_MASK_CHARACTER) != 0u; };
    // (1) the header: packed records of the slots that still show what was stored for them last frame
    uint32_t valid = 0;
    uint32_t cur[4] = {};   // 1.4: the pixels this frame's valid slots can reach
    const uint32_t full[4] = { 0u, 0u, g_skm.w, g_skm.h };
    const bool ringOk = g_fixedReady && g_ringPtr;
    uint64_t ho = UINT64_MAX;
    if (scene && ringOk && g_skm.lastFrame && g_skm.lastFrame + 1 == g_frame) ho = RingAlloc(kSkmHeaderBytes);
    Bar bar;
    if (ho != UINT64_MAX) {
        uint32_t* hdr = reinterpret_cast<uint32_t*>(g_ringPtr + ho);
        for (uint32_t s = 0; s < RT_SKIN_MAX_SLOTS; ++s) {
            const SkmRec& r = g_skm.last[s];
            const Comp* k = g_slots[s].cur.get();
            if (!(r.comp && k == r.comp && k->gen == r.gen && k->built && si.row[s] >= 0 && si.row[s] == r.row && si.triBase[s] == r.triBase)) continue;
            if (!rayCanHit(k)) continue;
            uint32_t rec[kSkmSlotBytes / 4]; std::memset(rec, 0, sizeof(rec));
            rec[0] = (uint32_t)r.row; rec[1] = r.triBase; rec[2] = r.off; rec[3] = r.tc;
            std::memcpy(&rec[4], r.root, 48);
            float box[8]; SkmWorldBox(*k, box);
            std::memcpy(&rec[16], box, 32);
            uint32_t rr[4];
            if (SkmScreenRect(box, p.gpu, g_skm.w, g_skm.h, rr)) SkmRectUnion(cur, rr); else SkmRectUnion(cur, full);
            std::memcpy(hdr + size_t(valid) * (kSkmSlotBytes / 4), rec, sizeof(rec));   // sequential writes (write-combined memory)
            ++valid;
        }
        if (valid) {
            bar.T(g_skm.buf, kCD); bar.Flush(cl);
            cl->CopyBufferRegion(g_skm.buf.r.Get(), 0, g_ring.r.Get(), ho, uint64_t(valid) * kSkmSlotBytes);
        }
    }
    // (2) the motion pass (frame root signature and its bindings are current: the caller re-binds after SkinRecord), 1.4:
    // over the rectangle of this frame's slots and of the last pass's values only (everything else is RT_SKM_NONE already and
    // would be written so again); skipped when both are empty.
    if (g_skm.rectTarget != target) { g_skm.rectTarget = target; std::memcpy(g_skm.dirty, full, 16); }
    uint32_t d[4]; std::memcpy(d, cur, 16); SkmRectUnion(d, g_skm.dirty);
    g_skm.pxFull += uint64_t(g_skm.w) * g_skm.h;
    if (d[0] >= d[2] || d[1] >= d[3]) ++g_skm.passSkips;
    else {
        bar.T(g_skm.buf, kNPSR);
        bar.T(target, D3D12_RESOURCE_STATE_COMMON, kUAV);   // a shared texture: COMMON at every list boundary
        bar.Flush(cl);
        const uint32_t pass[4] = { 12u /* RT_PASS_SKIN_MOTION */, 0u, valid, d[0] | (d[1] << 16) };
        cl->SetPipelineState(g_skm.psoMotion.Get());   // (only the PSO changed: every Run sets its own)
        cl->SetComputeRoot32BitConstants(RP_PASS_CONSTANTS, 4, pass, 0);
        cl->Dispatch((d[2] - d[0] + 7) / 8, (d[3] - d[1] + 7) / 8, 1);
        bar.U();
        bar.T(target, kUAV, D3D12_RESOURCE_STATE_COMMON);
        g_skm.pxDispatched += uint64_t(d[2] - d[0]) * (d[3] - d[1]);
        std::memcpy(g_skm.dirty, cur, 16);   // values can only be inside this frame's slot rectangle now
    }
    bool rsChanged = false;
    // (3) this frame's positions for the next frame. A slot keeps last frame's records (no store) when it holds the same
    // composition at the same offset and nothing re-skinned it since they were written (1.4): the bytes are the same.
    uint32_t tris = 0;
    if (scene && g_skm.psoStore) {
        bool bound = false;
        uint64_t off = kSkmHeaderBytes;
        for (uint32_t s = 0; s < RT_SKIN_MAX_SLOTS; ++s) {
            const SkmRec prev = g_skm.last[s];
            SkmRec& r = g_skm.last[s];
            r = SkmRec();
            const Comp* k = g_slots[s].cur.get();
            if (!k || !k->built || si.row[s] < 0 || !k->stat.Ok() || !k->pos.Ok() || k->tc == 0) continue;
            if (!rayCanHit(k)) { ++g_skm.localSlots; continue; }
            const uint64_t bytes = uint64_t(k->tc) * kSkmTriBytes;
            if (off + bytes > g_skm.buf.bytes) {
                ++g_skm.over;
                if (!g_skm.overLogged) { g_skm.overLogged = true; Log("skin motion: slot %u (%u triangles) does not fit the %.0f MB of triangle records: its pixels keep the game's motion", s, k->tc, ToMB(kSkmDataBytes)); }
                continue;
            }
            const bool keep = prev.comp == k && prev.gen == k->gen && prev.off == (uint32_t)off && prev.tc == k->tc && prev.dataFrame != 0 &&
                              k->skinFrame <= prev.dataFrame;
            if (keep) { r.dataFrame = prev.dataFrame; ++g_skm.storeKeeps; }
            else {
                if (!bound) {
                    bound = true;
                    bar.T(g_skm.buf, kUAV); bar.Flush(cl);
                    cl->SetComputeRootSignature(g_skm.rsStore.Get());
                    cl->SetPipelineState(g_skm.psoStore.Get());
                    cl->SetComputeRootUnorderedAccessView(3, g_skm.buf.Va());
                }
                const uint32_t c[4] = { k->tc, (uint32_t)off, 0u, 0u };
                cl->SetComputeRoot32BitConstants(0, 4, c, 0);
                cl->SetComputeRootShaderResourceView(1, k->stat.Va());
                cl->SetComputeRootShaderResourceView(2, k->pos.Va());
                cl->Dispatch((k->tc + 63) / 64, 1, 1);
                r.dataFrame = g_frame;
            }
            r.comp = k; r.gen = k->gen; r.row = si.row[s]; r.triBase = si.triBase[s]; r.off = (uint32_t)off; r.tc = k->tc;
            std::memcpy(r.root, k->root, 48);
            off += bytes; tris += k->tc;
        }
        if (bound) { bar.U(); rsChanged = true; }
        g_skm.lastFrame = g_frame;
    } else {
        g_skm.lastFrame = 0;
        for (SkmRec& r : g_skm.last) r = SkmRec();
    }
    bar.T(g_skm.buf, kNPSR);   // t27 readable by the next frame's pass / views
    bar.Flush(cl);
    if (!scene) g_skm.overLogged = false;
    g_skm.mergePending = valid > 0;   // the merge of this frame (SkinMotionMergeFsr) has values to take
    SkmLogWindow(valid, tris);
    return rsChanged;
}

// The FSR hook (RtInternal.h SkinMotionMergeFn / g_skinMotionMerge): Fsr.cpp calls it on its own list before
// the main upscale dispatch, only with FSR on ToastRT's device. motion = Fsr's R16G16_FLOAT copy of the game's motion, UAV-capable,
// in UNORDERED_ACCESS on entry and on return (Fsr.cpp puts the UAV barrier after); w x h = the frame's render size (the texture
// may be larger). Writes RT_SHARED_SKIN_MOTION's value where it holds one, nothing elsewhere; RT_SHARED_SKIN_MOTION goes COMMON ->
// NON_PIXEL_SHADER_RESOURCE -> COMMON. true = recorded (the list's descriptor heaps, root signature and PSO changed). false =
// nothing recorded: no motion pass with values this RT frame (one merge per RT frame), another device, or a size / format
// mismatch (logged once each). Render thread.
bool SkinMotionMergeFsr(ID3D12GraphicsCommandList* cl, ID3D12Resource* motion, uint32_t w, uint32_t h)
{
    ID3D12Resource* src = FrameSkinMotionShared();
    if (!g_skm.mergePending || !cl || !motion || !src || !g_skm.buf.r || !g_skm.mergeOk) { ++g_skm.mergeSkips; return false; }
    g_skm.mergePending = false;                                         // one merge per RT frame
    auto refuse = [&](uint32_t bit, const char* why) {
        if (!(g_skm.refusedLogged & bit)) { g_skm.refusedLogged |= bit; Log("skin motion: merge refused: %s (logged once)", why); }
        ++g_skm.mergeSkips; return false;
    };
    ComPtr<ID3D12Device> cd; ComPtr<IUnknown> a, b;
    if (FAILED(cl->GetDevice(IID_PPV_ARGS(&cd))) || FAILED(cd->QueryInterface(IID_PPV_ARGS(&a))) || FAILED(G().d12->QueryInterface(IID_PPV_ARGS(&b))) || a.Get() != b.Get())
        return refuse(2u, "the command list is not on ToastRT's device (FSR on its own device)");
    const D3D12_RESOURCE_DESC md = motion->GetDesc(), sd = src->GetDesc();
    if (md.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D || !IsRg16(md.Format) || !(md.Flags & D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS))
        return refuse(4u, "the motion texture is not an R16G16 (FLOAT / TYPELESS) 2D texture with UAV");
    if (md.Width < w || md.Height < h || sd.Width != w || sd.Height != h)
        return refuse(8u, "size mismatch: RT_SHARED_SKIN_MOTION must be the frame's render size and the motion texture at least that");
    SkmMergeRecord(cl, src, D3D12_RESOURCE_STATE_COMMON, motion, kUAV, w, h);
    ++g_skm.merges;
    return true;
}
} // namespace rt
