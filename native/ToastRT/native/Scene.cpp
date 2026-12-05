// Scene.cpp - static scene: hand-over (main thread), D3D11 staging read-back, conversion, BLAS batches <= 64 MB with
// compaction, TLAS, instance / geometry / triangle-normal / material tables (render thread). Interfaces: RtInternal.h
// (scene), ToastRT.h RtScene*, shaders/Bindings.hlsli (space1 records).
//
// Threading: the RtScene* exports run on the main thread and never touch D3D (COM AddRef/Release only, which is
// thread-safe). They fill g_open under g_mx. RtSceneCommit moves g_open into g_pending. SceneBuild (render thread, inside
// RT_EVENT_BUILD_SCENE) takes g_pending out under the lock and then works on its own copy without it. Everything in
// g_scene is render-thread only. Game buffers are AddRef'd at hand-over and Released after the build, by RtSceneBegin
// (dropped lists) or by SceneRelease (an unbuilt pending set). No game pointer survives a build.
//
// Layout produced (Bindings.hlsli):
//   Instances[row]  = { geometryBase of its mesh, firstMaterial (or the fallback block), RT_INST_* flags, RT_MASK_* mask }
//   TLAS instance row = the same row: InstanceID = row (CommittedInstanceID() in the kernels), InstanceMask = desc.mask
//   Geometries[geometryBase + GeometryIndex()] = { triangleBase, RT_SUB_* flags, 0, 0 }
//   TriNormals[triangleBase + PrimitiveIndex()] = RtPackSnorm16x2(RtOctEncodeSigned(object-space face normal))
//   Materials[materialBase + GeometryIndex()] = float4(linear albedo, a): a = leaf opacity (<= 1), 1 opaque, 2 + o for glass (RT_MAT_GLASS)
// RtSceneAddCpuMesh's implicit submesh is not appended to the global submesh list (the caller's firstSubmesh indices
// stay valid).
#include "RtInternal.h"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <cstdio>
#include <limits>
#include <mutex>
#include <utility>
#include <vector>

namespace rt {
namespace {

constexpr uint64_t kMB = 1024ull * 1024ull;
constexpr uint64_t kStagingBytes = 128 * kMB;     // D3D11 STAGING (CPU read) per batch
constexpr uint64_t kUploadBytes = 256 * kMB;      // D3D12 UPLOAD heap per batch
constexpr uint64_t kBlasBatchBytes = 64 * kMB;    // uncompacted BLAS bytes per GPU submission (TDR guard)
constexpr uint64_t kScratchCap = 256 * kMB;       // scratch slice budget (a larger single BLAS gets what it needs)
constexpr uint32_t kMaxBlasPerSubBatch = 1024;    // postbuild buffer rows
constexpr uint64_t kPoolChunk = 64 * kMB;         // compacted BLAS pool chunk
constexpr uint32_t kMaxInstances = 1u << 24;      // InstanceID is 24 bits
constexpr uint64_t kAsAlign = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BYTE_ALIGNMENT;   // 256
constexpr const char* kGroup = "scene";

inline uint64_t AlignUp(uint64_t v, uint64_t a) { return (v + a - 1) / a * a; }
inline double ToMB(uint64_t b) { return double(b) / double(kMB); }
double ClockMs()
{
    LARGE_INTEGER f, c; QueryPerformanceFrequency(&f); QueryPerformanceCounter(&c);
    return double(c.QuadPart) * 1000.0 / double(f.QuadPart);
}

// ---- records (Bindings.hlsli) ------------------------------------------------------------------------------------
struct InstRec { uint32_t geometryBase, materialBase, flags, pad; };
struct GeomRec { uint32_t triangleBase, flags, pad0, pad1; };
static_assert(sizeof(InstRec) == 16 && sizeof(GeomRec) == 16, "space1 record layout");
static_assert(sizeof(D3D12_RAYTRACING_INSTANCE_DESC) == 64, "instance desc");

// ---- pure helpers -------------------------------------------------------------------------------------------
float HalfToFloat(uint16_t h)
{
    uint32_t s = (h >> 15) & 1u, e = (h >> 10) & 0x1Fu, m = h & 0x3FFu, f;
    if (e == 0) {
        if (m == 0) f = s << 31;
        else {                                   // subnormal: normalise
            uint32_t ee = 113;                   // 127 - 15 + 1
            while (!(m & 0x400u)) { m <<= 1; --ee; }
            m &= 0x3FFu;
            f = (s << 31) | (ee << 23) | (m << 13);
        }
    } else if (e == 31) f = (s << 31) | 0x7F800000u | (m << 13);
    else f = (s << 31) | ((e + 112u) << 23) | (m << 13);
    float r; std::memcpy(&r, &f, 4); return r;
}

// = RtPackSnorm16x2(RtOctEncodeSigned(n)) of Bindings.hlsli: low 16 bits x, high y, round(v * 32767).
uint32_t PackTriNormal(float x, float y, float z)
{
    float l1 = std::fabs(x) + std::fabs(y) + std::fabs(z);
    if (!(l1 > 1e-30f) || !std::isfinite(l1)) { x = 0.f; y = 0.f; z = 1.f; l1 = 1.f; }
    x /= l1; y /= l1; z /= l1;
    float ex = x, ey = y;
    if (z < 0.f) {
        ex = (1.f - std::fabs(y)) * (x >= 0.f ? 1.f : -1.f);
        ey = (1.f - std::fabs(x)) * (y >= 0.f ? 1.f : -1.f);
    }
    auto q = [](float v) -> uint32_t {
        v = std::min(1.f, std::max(-1.f, v));
        int32_t i = (int32_t)std::lround(v * 32767.f);
        return (uint32_t)(uint16_t)(int16_t)i;
    };
    return q(ex) | (q(ey) << 16);
}

// Greedy packing in order: consecutive items while sum <= cap and count <= maxCount; an item larger than cap goes alone.
std::vector<std::pair<uint32_t, uint32_t>> PackRuns(const std::vector<uint64_t>& sizes, uint64_t cap, uint32_t maxCount)
{
    std::vector<std::pair<uint32_t, uint32_t>> runs;
    uint32_t b = 0; uint64_t sum = 0;
    for (uint32_t i = 0; i < (uint32_t)sizes.size(); ++i) {
        bool full = (i > b) && (sum + sizes[i] > cap || i - b >= maxCount);
        if (full) { runs.push_back({b, i}); b = i; sum = 0; }
        sum += sizes[i];
    }
    if (b < (uint32_t)sizes.size()) runs.push_back({b, (uint32_t)sizes.size()});
    return runs;
}

// ---- hand-over lists (main thread) -------------------------------------------------------------------------------
struct CpuMesh { std::vector<float> pos; std::vector<uint32_t> idx; };
struct MeshIn { RtMeshDesc d; int32_t cpu; };   // cpu >= 0: index into SceneLists::cpu (d.vertexBuffer is null)

struct SceneLists {
    std::vector<MeshIn> meshes;
    std::vector<RtSubmeshDesc> subs;
    std::vector<RtMaterialDesc> mats;
    std::vector<RtInstanceDesc> insts;
    std::vector<CpuMesh> cpu;
    uint32_t heldRefs = 0;
    void ReleaseRefs()
    {
        for (auto& m : meshes) {
            if (m.cpu >= 0) continue;
            if (m.d.vertexBuffer) { static_cast<IUnknown*>(m.d.vertexBuffer)->Release(); m.d.vertexBuffer = nullptr; }
            if (m.d.indexBuffer) { static_cast<IUnknown*>(m.d.indexBuffer)->Release(); m.d.indexBuffer = nullptr; }
        }
        heldRefs = 0;
    }
    void Clear() { ReleaseRefs(); *this = SceneLists(); }
};

std::mutex g_mx;
SceneLists g_open;   bool g_isOpen = false;
SceneLists g_pending; bool g_hasPending = false;
std::atomic<int> g_state{RT_SCENE_NONE};
std::atomic<bool> g_stale{false};

// ---- stats (written by the render thread, read by RtQueryStats on the main thread) ---------------------------------
struct SceneStats { float buildMs = 0, sceneMB = 0, peakMB = 0; uint32_t instances = 0, blas = 0, triangles = 0, skipped = 0; };
std::mutex g_statMx;
SceneStats g_stats;

// ---- the built scene (render thread only) ------------------------------------------------------------------------
struct TrackedBuf { ComPtr<ID3D12Resource> r; uint64_t bytes = 0; };
struct GpuScene {
    std::vector<TrackedBuf> pools;                      // compacted BLAS
    TrackedBuf tlas, instDescs, instances, geometries, triNormals, materials;
    uint64_t poolUsed = 0;                              // bytes used in pools.back()
    uint32_t nInstances = 0, nGeometries = 0, nTriangles = 0, nMaterials = 0, nBlas = 0;
    uint32_t nShadowOnlyMask = 0;                       // OR of the shadow-only instances' masks
    uint32_t nShadowOnlyInst = 0;                       // 1.4: TLAS rows made non-opaque by RT_MAT_SHADOW_ONLY rows
    bool built = false;
    std::vector<float> instBox;                         // world AABB per TLAS row (min xyz, max xyz), CPU only, for SceneProbe
    float bounds[6] = {};                               // union of instBox
};
GpuScene g_scene;
std::atomic<uint32_t> g_sceneGen{0};                    // +1 at every READY (Frame.cpp logs its first frame per generation)

uint64_t g_resident = 0, g_transient = 0, g_peak = 0;   // bytes, render thread
void Track(int64_t bytes, bool resident)
{
    TrackMemory(kGroup, bytes);
    if (resident) g_resident += bytes; else g_transient += bytes;
    g_peak = std::max(g_peak, g_resident + g_transient);
}
bool MakeBuf(TrackedBuf& b, uint64_t bytes, D3D12_HEAP_TYPE heap, D3D12_RESOURCE_STATES st, D3D12_RESOURCE_FLAGS fl,
             const char* name, bool resident)
{
    bytes = std::max<uint64_t>(bytes, 256);
    b.r = CreateBuffer(bytes, heap, st, fl, name);
    if (!b.r) { Log("scene: buffer '%s' (%.1f MB) could not be created", name, ToMB(bytes)); b.bytes = 0; return false; }
    b.bytes = bytes; Track((int64_t)bytes, resident);
    return true;
}
void FreeBuf(TrackedBuf& b, bool resident)
{
    if (b.r) { b.r.Reset(); Track(-(int64_t)b.bytes, resident); }
    b.bytes = 0;
}
// What an in-place TLAS update / rebuild needs (Dynamic.cpp): kept at build, released with the scene.
struct W4cTlas {
    TrackedBuf scratch;                                     // max(UpdateScratch, Scratch) of the TLAS prebuild (resident)
    std::vector<D3D12_RAYTRACING_INSTANCE_DESC> mirror;     // CPU copy of instDescs in row order (Dynamic.cpp edits it)
    std::vector<int32_t> rowOf;                             // global instance index (hand-over order) -> TLAS row, -1 = dropped
};
W4cTlas g_w4c;
std::atomic<int32_t> g_w4cInputs{0};                        // instances handed over for the built scene (main-thread range check)
void W4cRelease()
{
    FreeBuf(g_w4c.scratch, true);
    g_w4c.mirror.clear(); g_w4c.mirror.shrink_to_fit();
    g_w4c.rowOf.clear(); g_w4c.rowOf.shrink_to_fit();
    g_w4cInputs.store(0);
}

// Skinned characters: the built scene's slot rows (RT_INST_SKIN_SLOT), filled by SkinStoreSlots, read by SceneSkinInfoGet.
struct SkinSlots {
    uint32_t count = 0;
    int32_t  row[RT_SKIN_MAX_SLOTS];
    uint32_t geomBase[RT_SKIN_MAX_SLOTS], matBase[RT_SKIN_MAX_SLOTS], triBase[RT_SKIN_MAX_SLOTS];
    D3D12_GPU_VIRTUAL_ADDRESS placeholder = 0;
    SkinSlots() { for (int i = 0; i < RT_SKIN_MAX_SLOTS; ++i) { row[i] = -1; geomBase[i] = matBase[i] = triBase[i] = 0; } }
};
SkinSlots g_skinSlots;   // render thread: the built scene's slot rows (cleared with the scene)
void ReleaseGpuScene()
{
    W4cRelease();                                       // dynamic TLAS state
    g_skinSlots = SkinSlots();                          // skinned characters: slot rows of this scene
    for (auto& p : g_scene.pools) FreeBuf(p, true);
    FreeBuf(g_scene.tlas, true); FreeBuf(g_scene.instDescs, true); FreeBuf(g_scene.instances, true);
    FreeBuf(g_scene.geometries, true); FreeBuf(g_scene.triNormals, true); FreeBuf(g_scene.materials, true);
    g_scene = GpuScene();
}

void Transition(ID3D12GraphicsCommandList4* cl, ID3D12Resource* r, D3D12_RESOURCE_STATES a, D3D12_RESOURCE_STATES b)
{
    D3D12_RESOURCE_BARRIER br = {};
    br.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    br.Transition.pResource = r; br.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    br.Transition.StateBefore = a; br.Transition.StateAfter = b;
    cl->ResourceBarrier(1, &br);
}
void UavBarrier(ID3D12GraphicsCommandList4* cl, ID3D12Resource* r = nullptr)
{
    D3D12_RESOURCE_BARRIER br = {};
    br.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV; br.UAV.pResource = r;
    cl->ResourceBarrier(1, &br);
}

// ---- plan (CPU only, except the D3D11 GetDesc bounds check of game buffers) ----------------------------------------
struct Skips {
    uint32_t noPositions = 0, noIndices = 0, oddFormat = 0, noSubmesh = 0, failedBounds = 0, oversize = 0;     // meshes
    uint32_t instBadMesh = 0, instMeshSkipped = 0, instBadTransform = 0, instOverflow = 0;                  // instances
    uint32_t instFallbackMaterial = 0, instZeroMask = 0, matSanitized = 0;                                   // kept, noted
    uint32_t subTruncated = 0, subEmpty = 0;                                                                // submeshes
    uint64_t badTriangles = 0, nonFiniteVerts = 0, degenerateNormals = 0;                                   // conversion
    uint32_t Meshes() const { return noPositions + noIndices + oddFormat + noSubmesh + failedBounds + oversize; }
    uint32_t Instances() const { return instBadMesh + instMeshSkipped + instBadTransform + instOverflow; }
};

struct GeomPlan { int32_t indexStart; uint32_t triCount; int32_t baseVertex; uint32_t flags; bool empty; };
struct MeshPlan {
    int32_t src = -1;                // index in SceneLists::meshes
    uint32_t geomBase = 0, geomCount = 0, triBase = 0, triCount = 0, vertexCount = 0;
    uint32_t stride = 12; int32_t posFormat = RT_POS_FLOAT32; int32_t idxFormat = 1;
    uint64_t vbSrcOffset = 0, vbBytes = 0;          // byte range of the position stream to stage
    uint32_t ibFirstIndex = 0; uint64_t ibBytes = 0;// index range to stage (from ibFirstIndex)
    uint64_t rawBytes = 0, convBytes = 0;
    uint32_t batch = 0; uint64_t stageVb = 0, stageIb = 0, upPos = 0, upIdx = 0;
    int32_t blas = -1;
};
struct Plan {
    std::vector<MeshPlan> meshes;            // kept meshes, in hand-over order
    std::vector<int32_t> meshToPlan;         // SceneLists mesh index -> MeshPlan index or -1
    std::vector<GeomPlan> geoms;             // global geometry rows
    std::vector<GeomRec> geomRecs;
    std::vector<InstRec> instRecs;           // placed instances (row = InstanceID)
    std::vector<int32_t> instSrc;            // row -> SceneLists instance index
    std::vector<float> materials;            // float4 rows
    uint32_t batches = 0;
    uint64_t triangles = 0;
    // skinned characters: slot rows (RT_INST_SKIN_SLOT) and the table rows reserved for them after everything else
    std::vector<int32_t> skinSlotOfRow;      // row -> slot number, -1 = an ordinary instance (empty when there are no slot rows)
    uint32_t skinSlots = 0;                  // slot rows placed
    uint64_t skinTris = 0;                   // TriNormals rows reserved after the meshes' rows
    // 1.4 shadow-only rows (RT_MAT_SHADOW_ONLY): per row 1 = every material row of the instance has the flag (TLAS instance
    // FORCE_NON_OPAQUE); empty when no row has the flag
    std::vector<uint8_t> instShadowOnly;
    uint32_t soRows = 0, soGlassRows = 0, soInstances = 0, soMixed = 0, soMaskOr = 0;   // + OR of their instance masks
};

bool Finite12(const float* t) { for (int i = 0; i < 12; ++i) if (!std::isfinite(t[i])) return false; return true; }

// ---- skinned characters: slot rows (RT_INST_SKIN_SLOT) -------------------------------------------------------------
bool SkinSlotRow(const Plan& P, uint32_t row) { return row < P.skinSlotOfRow.size() && P.skinSlotOfRow[row] >= 0; }
void SkinStoreSlots(const Plan& P, D3D12_GPU_VIRTUAL_ADDRESS placeholder)
{
    g_skinSlots = SkinSlots();
    for (size_t row = 0; row < P.skinSlotOfRow.size(); ++row) {
        const int32_t slot = P.skinSlotOfRow[row];
        if (slot < 0) continue;
        g_skinSlots.row[slot] = (int32_t)row;
        g_skinSlots.geomBase[slot] = P.instRecs[row].geometryBase;
        g_skinSlots.matBase[slot] = P.instRecs[row].materialBase;
        g_skinSlots.triBase[slot] = 0xFFFFFFFFu;
        ++g_skinSlots.count;
    }
    // the triangle base of a slot = its first reserved geometry row's triangleBase (BuildPlan)
    for (int s = 0; s < RT_SKIN_MAX_SLOTS; ++s)
        if (g_skinSlots.row[s] >= 0) g_skinSlots.triBase[s] = P.geomRecs[g_skinSlots.geomBase[s]].triangleBase;
    g_skinSlots.placeholder = placeholder;
    if (g_skinSlots.count) {
        Log("scene: skin slot rows: %u (geometry, material and %u triangle-normal rows reserved each)", g_skinSlots.count,
            (unsigned)RT_SKIN_MAX_SLOT_TRIS);
        SkinWarm();   // skin pools made by the allocation worker during the loading screen
    }
}

// Upload batches: consecutive kept meshes while raw bytes <= staging and converted bytes <= upload. Fills layout fields.
uint32_t AssignBatches(std::vector<MeshPlan>& ms, uint64_t stagingCap, uint64_t uploadCap)
{
    uint32_t batch = 0; uint64_t raw = 0, conv = 0; bool any = false;
    for (auto& m : ms) {
        if (any && (raw + m.rawBytes > stagingCap || conv + m.convBytes > uploadCap)) { ++batch; raw = 0; conv = 0; }
        m.batch = batch;
        m.stageVb = raw; raw += AlignUp(m.vbBytes, 16);
        m.stageIb = raw; raw += AlignUp(m.ibBytes, 16);
        m.upPos = conv; conv += AlignUp(uint64_t(m.vertexCount) * 12, 16);
        m.upIdx = conv; conv += AlignUp(uint64_t(m.triCount) * 12, 16);
        any = true;
    }
    return any ? batch + 1 : 0;
}

bool BuildPlan(const SceneLists& L, Plan& P, Skips& S)
{
    P.meshToPlan.assign(L.meshes.size(), -1);
    uint32_t maxGeoms = 1;
    for (int32_t mi = 0; mi < (int32_t)L.meshes.size(); ++mi) {
        const MeshIn& in = L.meshes[mi];
        const RtMeshDesc& d = in.d;
        MeshPlan mp; mp.src = mi;
        RtSubmeshDesc cpuSub = {};
        const RtSubmeshDesc* subs = nullptr; int32_t nSub = 0;
        uint64_t vbWidth = 0, ibWidth = 0;
        if (in.cpu >= 0) {
            const CpuMesh& c = L.cpu[in.cpu];
            cpuSub.indexStart = 0; cpuSub.indexCount = (int32_t)c.idx.size();
            subs = &cpuSub; nSub = 1;
            mp.vertexCount = (uint32_t)(c.pos.size() / 3); mp.stride = 12; mp.posFormat = RT_POS_FLOAT32; mp.idxFormat = 1;
            vbWidth = c.pos.size() * 4; ibWidth = c.idx.size() * 4;
        } else {
            if (!d.vertexBuffer) { ++S.noPositions; continue; }
            if (!d.indexBuffer) { ++S.noIndices; continue; }
            if ((d.positionFormat != RT_POS_FLOAT32 && d.positionFormat != RT_POS_FLOAT16) ||
                (d.indexFormat != 0 && d.indexFormat != 1) || d.vertexStride <= 0 || d.positionOffset < 0 || d.vertexCount <= 0) {
                ++S.oddFormat; continue;
            }
            if (d.submeshCount < 1 || d.firstSubmesh < 0 || (int64_t)d.firstSubmesh + d.submeshCount > (int64_t)L.subs.size()) {
                ++S.noSubmesh; continue;
            }
            subs = &L.subs[d.firstSubmesh]; nSub = d.submeshCount;
            mp.vertexCount = (uint32_t)d.vertexCount; mp.stride = (uint32_t)d.vertexStride;
            mp.posFormat = d.positionFormat; mp.idxFormat = d.indexFormat;
            D3D11_BUFFER_DESC bd = {};
            static_cast<ID3D11Buffer*>(d.vertexBuffer)->GetDesc(&bd); vbWidth = bd.ByteWidth;
            static_cast<ID3D11Buffer*>(d.indexBuffer)->GetDesc(&bd); ibWidth = bd.ByteWidth;
        }
        if (mp.vertexCount == 0) { ++S.noPositions; continue; }
        // bounds: positions
        uint64_t posSize = mp.posFormat == RT_POS_FLOAT32 ? 12 : 6;
        uint64_t vbOff = in.cpu >= 0 ? 0 : (uint64_t)d.positionOffset;
        uint64_t vbEnd = vbOff + uint64_t(mp.vertexCount - 1) * mp.stride + posSize;
        if (vbEnd > vbWidth) { ++S.failedBounds; continue; }
        // submeshes -> geometries; bounds: indices
        uint64_t isz = mp.idxFormat == 1 ? 4 : 2;
        bool bad = false; uint64_t firstIdx = UINT64_MAX, endIdx = 0;
        std::vector<GeomPlan> gs; gs.reserve(nSub);
        uint32_t tris = 0;
        for (int32_t k = 0; k < nSub; ++k) {
            const RtSubmeshDesc& s = subs[k];
            GeomPlan g = {}; g.flags = s.flags; g.baseVertex = s.baseVertex; g.indexStart = s.indexStart;
            if (s.indexStart < 0 || s.indexCount < 0) { bad = true; break; }
            int32_t cnt = s.indexCount / 3 * 3;
            if (cnt != s.indexCount) ++S.subTruncated;
            if (cnt < 3) { g.empty = true; g.triCount = 1; ++S.subEmpty; }   // one degenerate triangle keeps GeometryIndex
            else {
                g.triCount = (uint32_t)(cnt / 3);
                uint64_t e = (uint64_t)s.indexStart + (uint64_t)cnt;
                if (e * isz > ibWidth) { bad = true; break; }
                firstIdx = std::min<uint64_t>(firstIdx, (uint64_t)s.indexStart); endIdx = std::max(endIdx, e);
            }
            if ((uint64_t)tris + g.triCount > 0xFFFFFFFFull) { bad = true; break; }
            tris += g.triCount;
            gs.push_back(g);
        }
        if (bad) { ++S.failedBounds; continue; }
        mp.triCount = tris;
        mp.vbSrcOffset = vbOff; mp.vbBytes = in.cpu >= 0 ? 0 : vbEnd - vbOff;
        if (endIdx > 0) { mp.ibFirstIndex = (uint32_t)firstIdx; mp.ibBytes = in.cpu >= 0 ? 0 : (endIdx - firstIdx) * isz; }
        mp.rawBytes = AlignUp(mp.vbBytes, 16) + AlignUp(mp.ibBytes, 16);
        mp.convBytes = AlignUp(uint64_t(mp.vertexCount) * 12, 16) + AlignUp(uint64_t(tris) * 12, 16);
        if (mp.rawBytes > kStagingBytes || mp.convBytes > kUploadBytes) { ++S.oversize; continue; }
        if (P.triangles + tris > 0xFFFFFFFFull || P.geoms.size() + gs.size() > 0xFFFFFFFFull) { ++S.oversize; continue; }
        mp.geomBase = (uint32_t)P.geoms.size(); mp.geomCount = (uint32_t)gs.size();
        mp.triBase = (uint32_t)P.triangles;
        uint32_t tb = mp.triBase;
        for (auto& g : gs) { P.geoms.push_back(g); P.geomRecs.push_back(GeomRec{tb, g.flags, 0, 0}); tb += g.triCount; }
        P.triangles += tris;
        maxGeoms = std::max(maxGeoms, mp.geomCount);
        P.meshToPlan[mi] = (int32_t)P.meshes.size();
        P.meshes.push_back(mp);
    }
    // materials (linear albedo, clamped 0..1; NaN -> 0.5) + one fallback block of maxGeoms grey rows
    P.materials.reserve((L.mats.size() + maxGeoms) * 4);
    for (const auto& m : L.mats) {
        float c[3] = {m.r, m.g, m.b}; bool fixed = false;
        for (float& v : c) {
            if (!std::isfinite(v)) { v = 0.5f; fixed = true; }
            else if (v < 0.f || v > 1.f) { v = std::min(1.f, std::max(0.f, v)); fixed = true; }
        }
        if (fixed) ++S.matSanitized;
        float opacity = 0.f;
        // Materials[row].a = opacity from RT_MAT_OPACITY_* for alpha-tested rows, 1.0 otherwise.
        // C# (RtFoliage.OpacityFlags) writes a byte 1..254 on every alpha-tested material row and 0 on opaque rows. A row with
        // no byte reads 1.0; Rays.hlsli treats 1.0 on a non-opaque candidate as the default opacity 0.5. Only non-opaque
        // (RT_SUB_ALPHA_TESTED) geometry ever reads .a.
        {
            const uint32_t ob = (m.flags & RT_MAT_OPACITY_MASK) >> RT_MAT_OPACITY_SHIFT;
            opacity = ob != 0 ? (float)ob / 255.f : 1.f;
            // A glass row reads a = 2 + its own opacity (0..1); Rays.hlsli recognises glass by a >= 2
            if (m.flags & RT_MAT_GLASS) opacity = 2.f + (float)ob / 255.f;
            // 1.4 shadow-only rows (RT_MAT_SHADOW_ONLY, feature "shadow-only-rows"): a = -1 - o (o = the opacity byte / 255, 0
            // on an opaque row), so a < 0 marks the row and the alpha-tested opacity is kept. The flag wins over RT_MAT_GLASS.
            // Rays.hlsli: sun and light-shadow rays keep the row, GI / AO / reflection / lamp rays skip it (the instance is
            // made non-opaque in the TLAS when every one of its rows has the flag, see BuildTlasAndTables).
            if (m.flags & RT_MAT_SHADOW_ONLY) {
                opacity = -1.f - (float)ob / 255.f;
                ++P.soRows;
                if (m.flags & RT_MAT_GLASS) ++P.soGlassRows;
            }
        }
        P.materials.insert(P.materials.end(), {c[0], c[1], c[2], opacity});
    }
    const uint32_t fallbackBase = (uint32_t)L.mats.size();
    bool fallbackUsed = false;
    // instances
    bool slotSeen[RT_SKIN_MAX_SLOTS] = {};
    for (int32_t ii = 0; ii < (int32_t)L.insts.size(); ++ii) {
        const RtInstanceDesc& in = L.insts[ii];
        // skinned characters: a slot row has no mesh of its own (meshIndex = slot number); its records are filled below
        if (in.flags & RT_INST_SKIN_SLOT) {
            const int32_t slot = in.meshIndex;
            if (slot < 0 || slot >= RT_SKIN_MAX_SLOTS || slotSeen[slot] || !Finite12(in.transform) || P.instRecs.size() >= kMaxInstances) { ++S.instBadMesh; continue; }
            slotSeen[slot] = true;
            if (P.skinSlotOfRow.size() < P.instRecs.size()) P.skinSlotOfRow.resize(P.instRecs.size(), -1);
            P.skinSlotOfRow.push_back(slot);
            P.instRecs.push_back(InstRec{0, 0, in.flags & (RT_INST_SKIN_SLOT | RT_INST_CULL_BACK), 0});
            P.instSrc.push_back(ii);
            ++P.skinSlots;
            continue;
        }
        if (in.meshIndex < 0 || in.meshIndex >= (int32_t)L.meshes.size()) { ++S.instBadMesh; continue; }
        int32_t pi = P.meshToPlan[in.meshIndex];
        if (pi < 0) { ++S.instMeshSkipped; continue; }
        if (!Finite12(in.transform)) { ++S.instBadTransform; continue; }
        if (P.instRecs.size() >= kMaxInstances) { ++S.instOverflow; continue; }
        const MeshPlan& mp = P.meshes[pi];
        uint32_t matBase;
        if (in.firstMaterial >= 0 && (uint64_t)in.firstMaterial + mp.geomCount <= L.mats.size()) matBase = (uint32_t)in.firstMaterial;
        else { matBase = fallbackBase; fallbackUsed = true; ++S.instFallbackMaterial; }
        if ((in.mask & 0xFFu) == 0) ++S.instZeroMask;
        if (P.soRows) {   // 1.4 shadow-only rows: an instance whose every row has RT_MAT_SHADOW_ONLY becomes non-opaque in the TLAS
            uint32_t so = 0, soSolid = 0;
            if (matBase != fallbackBase)
                for (uint32_t k = 0; k < mp.geomCount; ++k) {
                    const uint32_t fl = L.mats[matBase + k].flags;
                    if (!(fl & RT_MAT_SHADOW_ONLY)) continue;
                    ++so;
                    if (((fl & RT_MAT_OPACITY_MASK) >> RT_MAT_OPACITY_SHIFT) == 0u) ++soSolid;   // opaque row: a = -1
                }
            if (P.instShadowOnly.size() < P.instRecs.size()) P.instShadowOnly.resize(P.instRecs.size(), 0);
            P.instShadowOnly.push_back(so != 0 && so == mp.geomCount ? 1 : 0);
            // BUSHSUN (1.5.2): the mask OR (extFlags.x bits 24..31) names the instance-mask bits whose non-opaque candidates a
            // leaf-culling sun / light-shadow ray must still walk (Rays.hlsli RtTraceBlockedMask / RtTraceBlockedSolid second
            // pass). Those rays commit only OPAQUE shadow-only rows (RtShadowOnlySolid); an alpha-tested shadow-only row never
            // commits there. So only instances with an opaque shadow-only row contribute: on Customs 855 alpha-tested proxies
            // (grates, the game's SHADOW meshes) sit in RT_MASK_FOLIAGE and made every sun-at-hit ray walk every leaf card.
            if (so == mp.geomCount && so != 0) { ++P.soInstances; if (soSolid) P.soMaskOr |= in.mask & 0xFFu; } else if (so) ++P.soMixed;
        }
        P.instRecs.push_back(InstRec{mp.geomBase, matBase, in.flags, in.mask});
        P.instSrc.push_back(ii);
        if (!P.skinSlotOfRow.empty()) P.skinSlotOfRow.push_back(-1);
    }
    if (fallbackUsed) for (uint32_t k = 0; k < maxGeoms; ++k) P.materials.insert(P.materials.end(), {0.5f, 0.5f, 0.5f, 0.f});
    if (P.materials.empty()) P.materials.insert(P.materials.end(), {0.5f, 0.5f, 0.5f, 0.f});
    // skinned characters: per slot row RT_SKIN_MAX_SLOT_GEOMS geometry and material rows and RT_SKIN_MAX_SLOT_TRIS triangle-normal
    // rows, all after every ordinary row (Skin.cpp rewrites them for each composition)
    if (P.skinSlots) {
        P.skinSlotOfRow.resize(P.instRecs.size(), -1);
        uint32_t k = 0;
        for (size_t row = 0; row < P.instRecs.size(); ++row) {
            if (P.skinSlotOfRow[row] < 0) continue;
            const uint32_t triBase = (uint32_t)(P.triangles + (uint64_t)k * RT_SKIN_MAX_SLOT_TRIS);
            P.instRecs[row].geometryBase = (uint32_t)P.geomRecs.size();
            P.instRecs[row].materialBase = (uint32_t)(P.materials.size() / 4);
            for (uint32_t g = 0; g < RT_SKIN_MAX_SLOT_GEOMS; ++g) {
                P.geomRecs.push_back(GeomRec{triBase, 0, 0, 0});
                P.materials.insert(P.materials.end(), {0.25f, 0.25f, 0.25f, 1.f});
            }
            ++k;
        }
        P.skinTris = (uint64_t)P.skinSlots * RT_SKIN_MAX_SLOT_TRIS;
    }
    P.batches = AssignBatches(P.meshes, kStagingBytes, kUploadBytes);
    return true;
}

// Converts one mesh: positions -> float3 (posOut, vertexCount*3), indices -> uint32 with baseVertex folded (idxOut,
// triCount*3), face normals -> triNormals[mp.triBase ...]. vb points at the first vertex's position, ib at index
// mp.ibFirstIndex. A triangle with an index outside [0, vertexCount) becomes degenerate (0,0,0): DXR treats it inactive.
void ConvertMesh(const MeshPlan& mp, const GeomPlan* gp, const uint8_t* vb, const uint8_t* ib,
                 std::vector<float>& posOut, std::vector<uint32_t>& idxOut, uint32_t* triNormals, Skips& S)
{
    const uint32_t vc = mp.vertexCount;
    posOut.resize(size_t(vc) * 3);
    const float qnan = std::nanf("");
    for (uint32_t i = 0; i < vc; ++i) {
        const uint8_t* p = vb + size_t(i) * mp.stride;
        float v[3];
        if (mp.posFormat == RT_POS_FLOAT32) std::memcpy(v, p, 12);
        else { uint16_t h[3]; std::memcpy(h, p, 6); v[0] = HalfToFloat(h[0]); v[1] = HalfToFloat(h[1]); v[2] = HalfToFloat(h[2]); }
        if (!std::isfinite(v[0]) || !std::isfinite(v[1]) || !std::isfinite(v[2])) { v[0] = qnan; ++S.nonFiniteVerts; }  // NaN x = inactive
        posOut[size_t(i) * 3 + 0] = v[0]; posOut[size_t(i) * 3 + 1] = v[1]; posOut[size_t(i) * 3 + 2] = v[2];
    }
    idxOut.resize(size_t(mp.triCount) * 3);
    size_t o = 0; uint32_t t = mp.triBase;
    for (uint32_t g = 0; g < mp.geomCount; ++g) {
        const GeomPlan& gg = gp[g];
        for (uint32_t k = 0; k < gg.triCount; ++k, ++t, o += 3) {
            uint32_t tri[3] = {0, 0, 0}; bool ok = !gg.empty;
            if (ok) {
                for (int j = 0; j < 3; ++j) {
                    uint64_t at = uint64_t(gg.indexStart) - mp.ibFirstIndex + uint64_t(k) * 3 + j;
                    int64_t raw;
                    if (mp.idxFormat == 1) { uint32_t r; std::memcpy(&r, ib + at * 4, 4); raw = r; }
                    else { uint16_t r; std::memcpy(&r, ib + at * 2, 2); raw = r; }
                    int64_t idx = raw + gg.baseVertex;
                    if (idx < 0 || idx >= (int64_t)vc) { ok = false; break; }
                    tri[j] = (uint32_t)idx;
                }
                if (!ok) { tri[0] = tri[1] = tri[2] = 0; ++S.badTriangles; }
            }
            idxOut[o] = tri[0]; idxOut[o + 1] = tri[1]; idxOut[o + 2] = tri[2];
            float nx = 0, ny = 0, nz = 1;
            if (ok) {
                const float* a = &posOut[size_t(tri[0]) * 3]; const float* b = &posOut[size_t(tri[1]) * 3]; const float* c = &posOut[size_t(tri[2]) * 3];
                float e1[3] = {b[0] - a[0], b[1] - a[1], b[2] - a[2]}, e2[3] = {c[0] - a[0], c[1] - a[1], c[2] - a[2]};
                nx = e1[1] * e2[2] - e1[2] * e2[1]; ny = e1[2] * e2[0] - e1[0] * e2[2]; nz = e1[0] * e2[1] - e1[1] * e2[0];
                float l = std::sqrt(nx * nx + ny * ny + nz * nz);
                if (!(l > 1e-20f) || !std::isfinite(l)) { nx = 0; ny = 0; nz = 1; ++S.degenerateNormals; }
                else { nx /= l; ny /= l; nz /= l; }
            }
            triNormals[t] = PackTriNormal(nx, ny, nz);
        }
    }
}

void LogSkips(const Skips& S, size_t meshesIn, size_t instIn)
{
    Log("scene: meshes skipped %u of %u (no positions %u, no index buffer %u, odd format %u, no submesh %u, failed bounds %u, "
        "oversize %u)", S.Meshes(), (unsigned)meshesIn, S.noPositions, S.noIndices, S.oddFormat, S.noSubmesh, S.failedBounds, S.oversize);
    Log("scene: instances skipped %u of %u (bad mesh index %u, mesh skipped %u, non-finite transform %u, over 2^24 %u); "
        "fallback material %u, zero mask %u, materials clamped %u", S.Instances(), (unsigned)instIn, S.instBadMesh,
        S.instMeshSkipped, S.instBadTransform, S.instOverflow, S.instFallbackMaterial, S.instZeroMask, S.matSanitized);
    Log("scene: submeshes truncated to a multiple of 3: %u, empty (one degenerate triangle): %u; bad triangles %.0f, "
        "non-finite vertices %.0f, degenerate normals %.0f", S.subTruncated, S.subEmpty, double(S.badTriangles),
        double(S.nonFiniteVerts), double(S.degenerateNormals));
}

// ---- GPU build ---------------------------------------------------------------------------------------------------
struct Build {
    SceneLists L;
    Plan P;
    Skips S;
    std::vector<uint32_t> triNormals;
    std::vector<D3D12_GPU_VIRTUAL_ADDRESS> blasVa;   // per MeshPlan
    std::vector<uint8_t> blasClone;                  // per MeshPlan: 1 = copied with CLONE (no usable compacted size)
    std::vector<float> meshBox;                      // per MeshPlan: object-space AABB of the converted positions (6 floats)
    ComPtr<ID3D11Buffer> staging11; uint64_t staging11Bytes = 0;
    TrackedBuf upload, readback, postbuild, geom, uncompacted, scratch;
    uint8_t* up = nullptr;
    D3D12_RESOURCE_STATES geomState = D3D12_RESOURCE_STATE_COPY_DEST;
    double msStage = 0, msBlas = 0, msCompact = 0, msTlas = 0, msTables = 0;
    uint64_t blasUncompacted = 0, blasCompacted = 0, scratchPeak = 0;

    ~Build() { FreeTransients(); L.ReleaseRefs(); }
    void FreeTransients()
    {
        if (up && upload.r) { upload.r->Unmap(0, nullptr); up = nullptr; }
        FreeBuf(upload, false); FreeBuf(readback, false); FreeBuf(postbuild, false);
        FreeBuf(geom, false); FreeBuf(uncompacted, false); FreeBuf(scratch, false);
        if (staging11) { staging11.Reset(); Track(-(int64_t)staging11Bytes, false); staging11Bytes = 0; }
    }
};

ID3D12GraphicsCommandList4* Begin()
{
    ID3D12GraphicsCommandList4* cl = OneShotBegin();
    if (!cl) Log("scene: OneShotBegin failed");
    return cl;
}
bool Submit(const char* what)
{
    if (!OneShotSubmitAndWait(20000)) { Log("scene: GPU submission '%s' failed or timed out", what); return false; }
    return true;
}

bool EnsureBuf(TrackedBuf& b, uint64_t need, D3D12_HEAP_TYPE heap, D3D12_RESOURCE_STATES st, D3D12_RESOURCE_FLAGS fl, const char* name)
{
    if (b.r && b.bytes >= need) return true;
    FreeBuf(b, false);   // previous users completed: every submission is CPU-waited
    return MakeBuf(b, need, heap, st, fl, name, false);
}

// Uploads bytes into a new resident DEFAULT buffer (chunks of the upload heap), final state NON_PIXEL_SHADER_RESOURCE.
bool UploadNew(Build& B, TrackedBuf& dst, const void* data, uint64_t bytes, const char* name,
               D3D12_RESOURCE_FLAGS flags = D3D12_RESOURCE_FLAG_NONE)
{
    if (!MakeBuf(dst, bytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST, flags, name, true)) return false;
    uint64_t done = 0;
    do {
        uint64_t chunk = std::min(bytes - done, kUploadBytes);
        if (chunk) std::memcpy(B.up, static_cast<const uint8_t*>(data) + done, chunk);
        ID3D12GraphicsCommandList4* cl = Begin(); if (!cl) return false;
        if (chunk) cl->CopyBufferRegion(dst.r.Get(), done, B.upload.r.Get(), 0, chunk);
        done += chunk;
        if (done >= bytes) Transition(cl, dst.r.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        if (!Submit(name)) return false;
    } while (done < bytes);
    return true;
}

// Stage (D3D11), convert and upload one batch of meshes into B.geom.
bool StageBatch(Build& B, uint32_t batch, uint32_t mBegin, uint32_t mEnd, std::vector<float>& posTmp, std::vector<uint32_t>& idxTmp)
{
    double t0 = ClockMs();
    ID3D11DeviceContext4* ctx = G().ctx11.Get();
    uint64_t rawTotal = 0, convTotal = 0;
    for (uint32_t i = mBegin; i < mEnd; ++i) {
        const MeshPlan& mp = B.P.meshes[i];
        rawTotal = std::max(rawTotal, mp.stageIb + AlignUp(mp.ibBytes, 16));
        convTotal = std::max(convTotal, mp.upIdx + AlignUp(uint64_t(mp.triCount) * 12, 16));
    }
    const uint8_t* mapped = nullptr;
    D3D11_MAPPED_SUBRESOURCE ms = {};
    if (rawTotal > 0) {
        if (!B.staging11) {
            D3D11_BUFFER_DESC bd = {};
            bd.ByteWidth = (UINT)kStagingBytes; bd.Usage = D3D11_USAGE_STAGING; bd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            HRESULT hr = G().d11->CreateBuffer(&bd, nullptr, &B.staging11);
            if (FAILED(hr)) { Log("scene: D3D11 staging buffer (128 MB) failed, hr 0x%08X", (unsigned)hr); return false; }
            B.staging11Bytes = kStagingBytes; Track((int64_t)kStagingBytes, false);
        }
        for (uint32_t i = mBegin; i < mEnd; ++i) {
            const MeshPlan& mp = B.P.meshes[i];
            const MeshIn& in = B.L.meshes[mp.src];
            if (in.cpu >= 0) continue;
            D3D11_BOX box = {}; box.top = 0; box.bottom = 1; box.front = 0; box.back = 1;
            box.left = (UINT)mp.vbSrcOffset; box.right = (UINT)(mp.vbSrcOffset + mp.vbBytes);
            ctx->CopySubresourceRegion(B.staging11.Get(), 0, (UINT)mp.stageVb, 0, 0, static_cast<ID3D11Buffer*>(in.d.vertexBuffer), 0, &box);
            if (mp.ibBytes) {
                uint64_t isz = mp.idxFormat == 1 ? 4 : 2;
                box.left = (UINT)(uint64_t(mp.ibFirstIndex) * isz); box.right = (UINT)(box.left + mp.ibBytes);
                ctx->CopySubresourceRegion(B.staging11.Get(), 0, (UINT)mp.stageIb, 0, 0, static_cast<ID3D11Buffer*>(in.d.indexBuffer), 0, &box);
            }
        }
        HRESULT hr = ctx->Map(B.staging11.Get(), 0, D3D11_MAP_READ, 0, &ms);   // waits for the game's GPU
        if (FAILED(hr)) { Log("scene: D3D11 staging Map failed, hr 0x%08X", (unsigned)hr); return false; }
        mapped = static_cast<const uint8_t*>(ms.pData);
    }
    for (uint32_t i = mBegin; i < mEnd; ++i) {
        const MeshPlan& mp = B.P.meshes[i];
        const MeshIn& in = B.L.meshes[mp.src];
        const uint8_t *vb, *ib;
        if (in.cpu >= 0) {
            const CpuMesh& c = B.L.cpu[in.cpu];
            vb = reinterpret_cast<const uint8_t*>(c.pos.data()); ib = reinterpret_cast<const uint8_t*>(c.idx.data());
        } else { vb = mapped + mp.stageVb; ib = mapped + mp.stageIb; }
        ConvertMesh(mp, &B.P.geoms[mp.geomBase], vb, ib, posTmp, idxTmp, B.triNormals.data(), B.S);
        if (B.meshBox.size() >= (size_t(i) + 1) * 6) {   // object-space box for the scene checks (finite vertices only)
            float* bx = &B.meshBox[size_t(i) * 6];
            for (size_t v = 0; v + 2 < posTmp.size(); v += 3) {
                const float x = posTmp[v], y = posTmp[v + 1], z = posTmp[v + 2];
                if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z)) continue;
                bx[0] = std::min(bx[0], x); bx[1] = std::min(bx[1], y); bx[2] = std::min(bx[2], z);
                bx[3] = std::max(bx[3], x); bx[4] = std::max(bx[4], y); bx[5] = std::max(bx[5], z);
            }
        }
        std::memcpy(B.up + mp.upPos, posTmp.data(), posTmp.size() * 4);   // sequential writes only (write-combined heap)
        std::memcpy(B.up + mp.upIdx, idxTmp.data(), idxTmp.size() * 4);
    }
    if (mapped) ctx->Unmap(B.staging11.Get(), 0);
    if (!B.geom.r || B.geom.bytes < convTotal) {
        FreeBuf(B.geom, false);
        if (!MakeBuf(B.geom, convTotal, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_FLAG_NONE, "ToastRT scene geometry", false)) return false;
        B.geomState = D3D12_RESOURCE_STATE_COPY_DEST;
    }
    ID3D12GraphicsCommandList4* cl = Begin(); if (!cl) return false;
    if (B.geomState != D3D12_RESOURCE_STATE_COPY_DEST) Transition(cl, B.geom.r.Get(), B.geomState, D3D12_RESOURCE_STATE_COPY_DEST);
    cl->CopyBufferRegion(B.geom.r.Get(), 0, B.upload.r.Get(), 0, convTotal);
    Transition(cl, B.geom.r.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
    B.geomState = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
    if (!Submit("geometry upload")) return false;
    B.msStage += ClockMs() - t0;
    LogV("scene: batch %u: %u meshes, staged %.1f MB, converted %.1f MB", batch, mEnd - mBegin, ToMB(rawTotal), ToMB(convTotal));
    return true;
}

// Geometry descs of one mesh against B.geom (call after StageBatch of its batch).
void GeomDescs(const Build& B, const MeshPlan& mp, std::vector<D3D12_RAYTRACING_GEOMETRY_DESC>& out)
{
    out.resize(mp.geomCount);
    D3D12_GPU_VIRTUAL_ADDRESS base = B.geom.r->GetGPUVirtualAddress();
    uint64_t triOff = 0;
    for (uint32_t g = 0; g < mp.geomCount; ++g) {
        const GeomPlan& gp = B.P.geoms[mp.geomBase + g];
        D3D12_RAYTRACING_GEOMETRY_DESC& d = out[g];
        d = {};
        d.Type = D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES;
        d.Flags = (gp.flags & RT_SUB_ALPHA_TESTED) ? D3D12_RAYTRACING_GEOMETRY_FLAG_NONE : D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE;
        d.Triangles.Transform3x4 = 0;
        d.Triangles.IndexFormat = DXGI_FORMAT_R32_UINT;
        d.Triangles.VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT;
        d.Triangles.IndexCount = gp.triCount * 3;
        d.Triangles.VertexCount = mp.vertexCount;
        d.Triangles.IndexBuffer = base + mp.upIdx + triOff * 12;
        d.Triangles.VertexBuffer.StartAddress = base + mp.upPos;
        d.Triangles.VertexBuffer.StrideInBytes = 12;
        triOff += gp.triCount;
    }
}

D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS BlasInputs(const std::vector<D3D12_RAYTRACING_GEOMETRY_DESC>& g)
{
    D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS in = {};
    in.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL;
    in.Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE | D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_ALLOW_COMPACTION;
    in.NumDescs = (UINT)g.size();
    in.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
    in.pGeometryDescs = g.data();
    return in;
}

D3D12_GPU_VIRTUAL_ADDRESS PoolAlloc(uint64_t bytes)
{
    bytes = AlignUp(bytes, kAsAlign);
    uint64_t& used = g_scene.poolUsed;
    if (g_scene.pools.empty() || used + bytes > g_scene.pools.back().bytes) {
        TrackedBuf b;
        if (!MakeBuf(b, std::max(kPoolChunk, bytes), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE,
                     D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, "ToastRT BLAS pool", true)) return 0;
        g_scene.pools.push_back(b); used = 0;
    }
    D3D12_GPU_VIRTUAL_ADDRESS va = g_scene.pools.back().r->GetGPUVirtualAddress() + used;
    used += bytes;
    return va;
}

// BLAS builds for kept meshes [mBegin, mEnd) of the current batch: sub-batches of <= 64 MB uncompacted, then compaction.
bool BuildBlasBatch(Build& B, uint32_t mBegin, uint32_t mEnd)
{
    ID3D12Device5* dev = G().d12.Get();
    const uint32_t n = mEnd - mBegin;
    std::vector<std::vector<D3D12_RAYTRACING_GEOMETRY_DESC>> geo(n);
    std::vector<D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO> pre(n);
    std::vector<uint64_t> sizes(n);
    for (uint32_t i = 0; i < n; ++i) {
        GeomDescs(B, B.P.meshes[mBegin + i], geo[i]);
        D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS in = BlasInputs(geo[i]);
        dev->GetRaytracingAccelerationStructurePrebuildInfo(&in, &pre[i]);
        sizes[i] = AlignUp(pre[i].ResultDataMaxSizeInBytes, kAsAlign);
    }
    for (const auto& run : PackRuns(sizes, kBlasBatchBytes, kMaxBlasPerSubBatch)) {
        double t0 = ClockMs();
        uint64_t resultBytes = 0, scratchSum = 0, scratchMax = 0;
        for (uint32_t i = run.first; i < run.second; ++i) {
            resultBytes += sizes[i];
            uint64_t s = AlignUp(pre[i].ScratchDataSizeInBytes, kAsAlign);
            scratchSum += s; scratchMax = std::max(scratchMax, s);
        }
        uint64_t scratchCap = std::max(scratchMax, std::min(scratchSum, kScratchCap));
        if (!EnsureBuf(B.uncompacted, std::max(resultBytes, kBlasBatchBytes), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE,
                       D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, "ToastRT BLAS build")) return false;
        if (!EnsureBuf(B.scratch, scratchCap, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                       D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, "ToastRT BLAS scratch")) return false;
        B.scratchPeak = std::max(B.scratchPeak, B.scratch.bytes);
        ID3D12GraphicsCommandList4* cl = Begin(); if (!cl) return false;
        const D3D12_GPU_VIRTUAL_ADDRESS dstBase = B.uncompacted.r->GetGPUVirtualAddress();
        const D3D12_GPU_VIRTUAL_ADDRESS scrBase = B.scratch.r->GetGPUVirtualAddress();
        const D3D12_GPU_VIRTUAL_ADDRESS pbBase = B.postbuild.r->GetGPUVirtualAddress();
        std::vector<uint64_t> dstOff(run.second - run.first);
        uint64_t off = 0, sOff = 0;
        for (uint32_t i = run.first; i < run.second; ++i) {
            uint64_t s = AlignUp(pre[i].ScratchDataSizeInBytes, kAsAlign);
            if (sOff + s > B.scratch.bytes) { UavBarrier(cl); sOff = 0; }    // scratch slices reused: serialise
            D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC bd = {};
            bd.Inputs = BlasInputs(geo[i]);
            bd.DestAccelerationStructureData = dstBase + off;
            bd.ScratchAccelerationStructureData = scrBase + sOff;
            D3D12_RAYTRACING_ACCELERATION_STRUCTURE_POSTBUILD_INFO_DESC pb = {};
            pb.InfoType = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_POSTBUILD_INFO_COMPACTED_SIZE;
            pb.DestBuffer = pbBase + uint64_t(i - run.first) * 8;
            cl->BuildRaytracingAccelerationStructure(&bd, 1, &pb);
            dstOff[i - run.first] = off;
            off += sizes[i]; sOff += s;
        }
        UavBarrier(cl);
        Transition(cl, B.postbuild.r.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE);
        cl->CopyBufferRegion(B.readback.r.Get(), 0, B.postbuild.r.Get(), 0, uint64_t(run.second - run.first) * 8);
        Transition(cl, B.postbuild.r.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        if (!Submit("BLAS build")) return false;
        double t1 = ClockMs(); B.msBlas += t1 - t0;
        // compaction
        std::vector<uint64_t> compact(run.second - run.first);
        void* rp = nullptr; D3D12_RANGE rr = {0, compact.size() * 8};
        if (FAILED(B.readback.r->Map(0, &rr, &rp)) || !rp) { Log("scene: readback Map failed"); return false; }
        std::memcpy(compact.data(), rp, compact.size() * 8);
        D3D12_RANGE wr = {0, 0}; B.readback.r->Unmap(0, &wr);
        cl = Begin(); if (!cl) return false;
        for (uint32_t i = run.first; i < run.second; ++i) {
            uint64_t c = compact[i - run.first];
            bool clone = (c == 0 || c > sizes[i]);
            uint64_t bytes = clone ? sizes[i] : c;
            D3D12_GPU_VIRTUAL_ADDRESS va = PoolAlloc(bytes);
            if (!va) return false;
            cl->CopyRaytracingAccelerationStructure(va, dstBase + dstOff[i - run.first],
                clone ? D3D12_RAYTRACING_ACCELERATION_STRUCTURE_COPY_MODE_CLONE : D3D12_RAYTRACING_ACCELERATION_STRUCTURE_COPY_MODE_COMPACT);
            B.blasVa[mBegin + i] = va;
            B.blasClone[mBegin + i] = clone ? 1 : 0;
            B.P.meshes[mBegin + i].blas = (int32_t)(mBegin + i);
            B.blasUncompacted += sizes[i]; B.blasCompacted += AlignUp(bytes, kAsAlign);
        }
        UavBarrier(cl);
        if (!Submit("BLAS compaction")) return false;
        B.msCompact += ClockMs() - t1;
    }
    return true;
}

// Dynamic TLAS access: SceneTlasIoGet, SceneRowOfInstance (RtInternal.h) + two helpers for Dynamic.cpp, declared there.
} // namespace (anonymous; rt:: functions)
bool SceneTlasIoGet(SceneTlasIo& io)
{
    io = SceneTlasIo{};
    if (!SceneReady() || !g_w4c.scratch.r || g_w4c.mirror.size() != g_scene.nInstances || !g_scene.instDescs.r) return false;
    io.tlas = g_scene.tlas.r.Get(); io.instDescs = g_scene.instDescs.r.Get(); io.updateScratch = g_w4c.scratch.r.Get();
    io.numDescs = g_scene.nInstances;
    return true;
}
int32_t SceneRowOfInstance(int32_t instance)
{
    return (instance >= 0 && (size_t)instance < g_w4c.rowOf.size()) ? g_w4c.rowOf[(size_t)instance] : -1;
}
// render thread: the CPU mirror of the instance descs (row order) that DynamicRecord edits and uploads rows of
D3D12_RAYTRACING_INSTANCE_DESC* SceneW4cMirror(uint32_t& n) { n = (uint32_t)g_w4c.mirror.size(); return n ? g_w4c.mirror.data() : nullptr; }
// main thread (RtSceneUpdateInstances range check): instances of the committed hand-over (pending) or of the built scene
int32_t SceneW4cInstanceCount()
{
    std::lock_guard<std::mutex> lk(g_mx);
    if (g_hasPending) return (int32_t)std::min<size_t>(g_pending.insts.size(), (size_t)INT32_MAX);
    return g_w4cInputs.load();
}
// skinned characters (RtInternal.h): the built scene's slot rows and the tables Skin.cpp rewrites
bool SceneSkinInfoGet(SceneSkinInfo& out)
{
    out = SceneSkinInfo{};
    if (!SceneReady() || !g_skinSlots.count || !g_scene.triNormals.r || !g_scene.geometries.r || !g_scene.materials.r) return false;
    out.slots = g_skinSlots.count;
    for (int s = 0; s < RT_SKIN_MAX_SLOTS; ++s) {
        out.row[s] = g_skinSlots.row[s]; out.geomBase[s] = g_skinSlots.geomBase[s];
        out.matBase[s] = g_skinSlots.matBase[s]; out.triBase[s] = g_skinSlots.triBase[s];
    }
    out.triNormals = g_scene.triNormals.r.Get(); out.geometries = g_scene.geometries.r.Get(); out.materials = g_scene.materials.r.Get();
    out.placeholderBlas = g_skinSlots.placeholder;
    out.generation = g_sceneGen.load();
    return true;
}
namespace {

bool BuildTlasAndTables(Build& B)
{
    double t0 = ClockMs();
    const uint32_t ni = (uint32_t)B.P.instRecs.size();
    std::vector<D3D12_RAYTRACING_INSTANCE_DESC> descs(ni);
    for (uint32_t row = 0; row < ni; ++row) {
        const RtInstanceDesc& in = B.L.insts[B.P.instSrc[row]];
        D3D12_RAYTRACING_INSTANCE_DESC& d = descs[row];
        d = {};
        std::memcpy(d.Transform, in.transform, sizeof(d.Transform));
        d.InstanceID = row;                          // = row in Instances (CommittedInstanceID in the kernels)
        d.InstanceContributionToHitGroupIndex = 0;
        if (SkinSlotRow(B.P, row)) {                 // skinned characters: hidden, back faces culled, any valid BLAS until shown
            d.InstanceMask = 0;
            d.Flags = D3D12_RAYTRACING_INSTANCE_FLAG_NONE;
            d.AccelerationStructure = B.blasVa[0];
            continue;
        }
        const int32_t pi = B.P.meshToPlan[in.meshIndex];
        d.InstanceMask = in.mask & 0xFFu;
        d.Flags = (in.flags & RT_INST_CULL_BACK) ? D3D12_RAYTRACING_INSTANCE_FLAG_NONE : D3D12_RAYTRACING_INSTANCE_FLAG_TRIANGLE_CULL_DISABLE;
        if (row < B.P.instShadowOnly.size() && B.P.instShadowOnly[row])   // 1.4 shadow-only rows: every candidate reaches the
            d.Flags |= D3D12_RAYTRACING_INSTANCE_FLAG_FORCE_NON_OPAQUE;    // ray's loop (Rays.hlsli), or is culled by CULL_NON_OPAQUE
        d.AccelerationStructure = B.blasVa[pi];
    }
    // CPU checks of exactly what the TLAS build reads (logged after the build): BLAS VA inside a compacted pool and
    // 256-aligned, transform sanity, and the world box of every row (object box x transform) for SceneProbe.
    uint32_t badVa = 0, cloned = 0, degenerate = 0, mirrored = 0, atOrigin = 0, noBox = 0;
    {
        std::vector<std::pair<uint64_t, uint64_t>> pools;
        for (const auto& pb : g_scene.pools) pools.push_back({pb.r->GetGPUVirtualAddress(), pb.bytes});
        const float inf = std::numeric_limits<float>::infinity();
        g_scene.instBox.assign(size_t(ni) * 6, 0.f);
        float sb[6] = {inf, inf, inf, -inf, -inf, -inf};
        for (uint32_t row = 0; row < ni; ++row) {
            const D3D12_RAYTRACING_INSTANCE_DESC& d = descs[row];
            const uint64_t va = d.AccelerationStructure;
            bool inPool = false;
            for (const auto& pl : pools) if (va >= pl.first && va < pl.first + pl.second) { inPool = true; break; }
            if (!va || (va % kAsAlign) != 0 || !inPool) ++badVa;
            if (SkinSlotRow(B.P, row)) {             // skinned characters: no box (never "around" the camera), not in the bounds
                float* wb = &g_scene.instBox[size_t(row) * 6];
                wb[0] = wb[1] = wb[2] = 1e30f; wb[3] = wb[4] = wb[5] = -1e30f;
                continue;
            }
            const RtInstanceDesc& src = B.L.insts[B.P.instSrc[row]];
            const int32_t pi = B.P.meshToPlan[src.meshIndex];
            if (B.blasClone[pi]) ++cloned;
            const float* T = src.transform;
            const double det = (double)T[0] * ((double)T[5] * T[10] - (double)T[6] * T[9]) - (double)T[1] * ((double)T[4] * T[10] - (double)T[6] * T[8])
                             + (double)T[2] * ((double)T[4] * T[9] - (double)T[5] * T[8]);
            if (!(std::fabs(det) > 1e-12)) ++degenerate; else if (det < 0) ++mirrored;
            if (T[3] == 0.f && T[7] == 0.f && T[11] == 0.f) ++atOrigin;
            const float* mb = &B.meshBox[size_t(pi) * 6];
            float c[3] = {0, 0, 0}, e[3] = {0, 0, 0};
            if (mb[0] <= mb[3]) for (int k = 0; k < 3; ++k) { c[k] = 0.5f * (mb[k] + mb[k + 3]); e[k] = 0.5f * (mb[k + 3] - mb[k]); }
            else ++noBox;
            float* wb = &g_scene.instBox[size_t(row) * 6];
            for (int r = 0; r < 3; ++r) {
                const float wc = T[r * 4] * c[0] + T[r * 4 + 1] * c[1] + T[r * 4 + 2] * c[2] + T[r * 4 + 3];
                const float we = std::fabs(T[r * 4]) * e[0] + std::fabs(T[r * 4 + 1]) * e[1] + std::fabs(T[r * 4 + 2]) * e[2];
                wb[r] = wc - we; wb[r + 3] = wc + we;
                sb[r] = std::min(sb[r], wb[r]); sb[r + 3] = std::max(sb[r + 3], wb[r + 3]);
            }
        }
        std::memcpy(g_scene.bounds, sb, sizeof(sb));
    }
    if (!UploadNew(B, g_scene.instDescs, descs.data(), descs.size() * sizeof(descs[0]), "ToastRT TLAS instance descs")) return false;
    D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS in = {};
    in.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_TOP_LEVEL;
    in.Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE | D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_ALLOW_UPDATE;
    in.NumDescs = ni;
    in.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
    in.InstanceDescs = g_scene.instDescs.r->GetGPUVirtualAddress();
    D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO pre = {};
    G().d12->GetRaytracingAccelerationStructurePrebuildInfo(&in, &pre);
    if (!MakeBuf(g_scene.tlas, AlignUp(pre.ResultDataMaxSizeInBytes, kAsAlign), D3D12_HEAP_TYPE_DEFAULT,
                 D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, "ToastRT TLAS", true)) return false;
    if (!EnsureBuf(B.scratch, AlignUp(pre.ScratchDataSizeInBytes, kAsAlign), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                   D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, "ToastRT TLAS scratch")) return false;
    ID3D12GraphicsCommandList4* cl = Begin(); if (!cl) return false;
    D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC bd = {};
    bd.Inputs = in;
    bd.DestAccelerationStructureData = g_scene.tlas.r->GetGPUVirtualAddress();
    bd.ScratchAccelerationStructureData = B.scratch.r->GetGPUVirtualAddress();
    cl->BuildRaytracingAccelerationStructure(&bd, 0, nullptr);
    UavBarrier(cl, g_scene.tlas.r.Get());
    if (!Submit("TLAS build")) return false;
    // Update scratch + instance -> row map + the CPU mirror of the descs, for DynamicRecord
    {
        W4cRelease();
        const uint64_t need = AlignUp(std::max(pre.UpdateScratchDataSizeInBytes, pre.ScratchDataSizeInBytes), kAsAlign);
        if (MakeBuf(g_w4c.scratch, need, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                    D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, "ToastRT TLAS update scratch", true)) {
            g_w4c.mirror = descs;
            g_w4c.rowOf.assign(B.L.insts.size(), -1);
            for (uint32_t row = 0; row < ni; ++row) g_w4c.rowOf[(size_t)B.P.instSrc[row]] = (int32_t)row;
            Log("scene: TLAS update data kept: scratch %.2f MB (update %.2f / build %.2f), mirror %.1f MB CPU, %u rows of %zu instances",
                ToMB(g_w4c.scratch.bytes), ToMB(pre.UpdateScratchDataSizeInBytes), ToMB(pre.ScratchDataSizeInBytes),
                ToMB(g_w4c.mirror.size() * sizeof(D3D12_RAYTRACING_INSTANCE_DESC)), ni, B.L.insts.size());
        } else Log("scene: TLAS update scratch (%.1f MB) could not be created: no dynamic instances this raid", ToMB(need));
        g_w4cInputs.store((int32_t)std::min<size_t>(B.L.insts.size(), (size_t)INT32_MAX));
    }
    double t1 = ClockMs(); B.msTlas = t1 - t0;
    if (ni && !SkinSlotRow(B.P, 0)) {   // one line with what the TLAS was built from (row 0 exactly as the GPU reads it) + the checks
        const D3D12_RAYTRACING_INSTANCE_DESC& d = descs[0];
        const RtInstanceDesc& src = B.L.insts[B.P.instSrc[0]];
        const int32_t pi = B.P.meshToPlan[src.meshIndex];
        int pool = -1; uint64_t off = 0;
        for (size_t k = 0; k < g_scene.pools.size(); ++k) {
            const uint64_t base = g_scene.pools[k].r->GetGPUVirtualAddress();
            if (d.AccelerationStructure >= base && d.AccelerationStructure < base + g_scene.pools[k].bytes) { pool = (int)k; off = d.AccelerationStructure - base; break; }
        }
        const float* wb = &g_scene.instBox[0];
        Log("scene: TLAS 0x%llx (%.1f MB, %u rows, instance descs at 0x%llx); row 0: transform row 0 (%.3f %.3f %.3f %.3f), "
            "InstanceID %u, mask 0x%02x, flags 0x%x, mesh %d, BLAS 0x%llx (%s, pool %d +%llu), world box (%.1f %.1f %.1f)..(%.1f %.1f %.1f)",
            (unsigned long long)g_scene.tlas.r->GetGPUVirtualAddress(), ToMB(g_scene.tlas.bytes), ni,
            (unsigned long long)g_scene.instDescs.r->GetGPUVirtualAddress(), d.Transform[0][0], d.Transform[0][1], d.Transform[0][2],
            d.Transform[0][3], (unsigned)d.InstanceID, (unsigned)d.InstanceMask, (unsigned)d.Flags, src.meshIndex,
            (unsigned long long)d.AccelerationStructure, B.blasClone[pi] ? "clone, not compacted" : "compacted", pool,
            (unsigned long long)off, wb[0], wb[1], wb[2], wb[3], wb[4], wb[5]);
        Log("scene: TLAS checks: %u of %u rows with a BLAS VA outside the compacted pools / 0 / not 256-aligned, %u on cloned "
            "(uncompacted) BLAS, %u degenerate transforms, %u mirrored, %u with zero translation, %u with no finite vertex; "
            "scene bounds (%.0f %.0f %.0f)..(%.0f %.0f %.0f)", badVa, ni, cloned, degenerate, mirrored, atOrigin, noBox,
            g_scene.bounds[0], g_scene.bounds[1], g_scene.bounds[2], g_scene.bounds[3], g_scene.bounds[4], g_scene.bounds[5]);
        // Material table as the GI hit shader reads it (rgb = linear mean albedo): black rows make GI hits black.
        const size_t nm = B.P.materials.size() / 4;
        double mr = 0, mg = 0, mb = 0; size_t black = 0;
        for (size_t k = 0; k < nm; ++k) {
            const float* m = &B.P.materials[k * 4];
            mr += m[0]; mg += m[1]; mb += m[2];
            if (m[0] < 0.01f && m[1] < 0.01f && m[2] < 0.01f) ++black;
        }
        if (nm) Log("scene: materials %u rows: mean linear albedo (%.3f %.3f %.3f), %u rows black (< 0.01)", (unsigned)nm,
                    mr / nm, mg / nm, mb / nm, (unsigned)black);
    }
    if (B.P.soRows)   // 1.4 shadow-only rows (RT_MAT_SHADOW_ONLY)
        Log("scene: shadow-only rows %u (%u of them glass rows, the flag wins), instances made non-opaque %u, instances with only some "
            "rows flagged (left opaque: those rows act as ordinary rows) %u; masks with opaque shadow-only rows 0x%02X (the leaf-culling sun walk)",
            B.P.soRows, B.P.soGlassRows, B.P.soInstances, B.P.soMixed, B.P.soMaskOr);
    // tables
    if (!UploadNew(B, g_scene.instances, B.P.instRecs.data(), B.P.instRecs.size() * sizeof(InstRec), "ToastRT scene instances")) return false;
    if (!UploadNew(B, g_scene.geometries, B.P.geomRecs.data(), B.P.geomRecs.size() * sizeof(GeomRec), "ToastRT scene geometries")) return false;
    if (!UploadNew(B, g_scene.triNormals, B.triNormals.data(), B.triNormals.size() * 4, "ToastRT scene triangle normals",
                   B.P.skinSlots ? D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS : D3D12_RESOURCE_FLAG_NONE)) return false;   // skin slots: written by skin.hlsl
    if (!UploadNew(B, g_scene.materials, B.P.materials.data(), B.P.materials.size() * 4, "ToastRT scene materials")) return false;
    B.msTables = ClockMs() - t1;
    SkinStoreSlots(B.P, B.blasVa.empty() ? 0 : B.blasVa[0]);   // skinned characters: what Skin.cpp needs about the slot rows
    g_scene.nInstances = ni;
    g_scene.nGeometries = (uint32_t)B.P.geomRecs.size();
    g_scene.nTriangles = (uint32_t)B.triNormals.size();
    g_scene.nMaterials = (uint32_t)(B.P.materials.size() / 4);
    g_scene.nShadowOnlyInst = B.P.soInstances;
    g_scene.nShadowOnlyMask = B.P.soMaskOr;
    return true;
}

void SetStats(float ms, const Build* B)
{
    std::lock_guard<std::mutex> lk(g_statMx);
    g_stats.buildMs = ms;
    g_stats.instances = g_scene.nInstances; g_stats.blas = g_scene.nBlas; g_stats.triangles = g_scene.nTriangles;
    g_stats.skipped = B ? B->S.Meshes() : 0;
    g_stats.sceneMB = (float)ToMB(g_resident);
    g_stats.peakMB = (float)ToMB(g_peak);
}

bool TakePending(SceneLists& out)
{
    std::lock_guard<std::mutex> lk(g_mx);
    if (!g_hasPending) return false;
    out = std::move(g_pending); g_pending = SceneLists(); g_hasPending = false;
    g_state.store(RT_SCENE_BUILDING);
    return true;
}

} // namespace

// =================================================================================================================
// RtInternal.h scene interface
// =================================================================================================================
// The game buffers a build holds, also tracked outside its stack frame. A fault caught by the SEH guard skips
// ~Build (no C++ unwind), so SceneRelease (which runs even when unhealthy) hands these back. Cleared whenever the build's
// own lists release them (normal end, fail paths, after the BLAS batches).
std::vector<IUnknown*> g_buildRefs;
struct BuildRefsGuard { ~BuildRefsGuard() { g_buildRefs.clear(); } };

bool SceneBuild()
{
    Build B;
    BuildRefsGuard refsGuard;   // destroyed before B (reverse order): B's own release is then the only one
    if (!TakePending(B.L)) { Log("scene: BUILD_SCENE without a committed scene (state %d): nothing built", g_state.load()); return false; }
    try {
        g_buildRefs.clear();
        g_buildRefs.reserve((size_t)B.L.heldRefs);
        for (const auto& m : B.L.meshes) {
            if (m.cpu >= 0) continue;
            if (m.d.vertexBuffer) g_buildRefs.push_back(static_cast<IUnknown*>(m.d.vertexBuffer));
            if (m.d.indexBuffer) g_buildRefs.push_back(static_cast<IUnknown*>(m.d.indexBuffer));
        }
    } catch (...) { g_buildRefs.clear(); }   // no memory for the list: no fault recovery for these refs, build goes on
    const double t0 = ClockMs();
    auto fail = [&](const char* why) {
        Log("scene: build FAILED (%s); no RT this raid", why);
        B.FreeTransients();
        ReleaseGpuScene();
        int expect = RT_SCENE_BUILDING; g_state.compare_exchange_strong(expect, RT_SCENE_FAILED);
        g_stale.store(false);
        SetStats((float)(ClockMs() - t0), &B);
        return false;
    };
    if (g_scene.built || !g_scene.pools.empty()) {   // a new raid's build drops the old scene first
        Log("scene: dropping the previous scene before the new build");
        if (!QuiesceGpu()) return fail("QuiesceGpu before dropping the old scene");
        ReleaseGpuScene();
    }
    g_stale.store(false);
    g_peak = g_resident + g_transient;
    double usedMB = 0, budgetMB = 0;
    if (VramQuery(usedMB, budgetMB)) Log("scene: VRAM before the build %.0f of %.0f MB", usedMB, budgetMB);
    Log("scene: building %u meshes (%u CPU), %u submeshes, %u materials, %u instances, %u game buffer refs held",
        (unsigned)B.L.meshes.size(), (unsigned)B.L.cpu.size(), (unsigned)B.L.subs.size(), (unsigned)B.L.mats.size(),
        (unsigned)B.L.insts.size(), B.L.heldRefs);
    BuildPlan(B.L, B.P, B.S);
    LogSkips(B.S, B.L.meshes.size(), B.L.insts.size());
    if (B.P.meshes.empty() || B.P.instRecs.empty()) return fail("no mesh or no instance left");
    Log("scene: plan: %u BLAS, %u geometries, %.0f triangles, %u instances, %u upload batches",
        (unsigned)B.P.meshes.size(), (unsigned)B.P.geoms.size(), double(B.P.triangles), (unsigned)B.P.instRecs.size(), B.P.batches);
    // VRAM estimate (guard input; the guard policy itself is in the C# plugin)
    {
        uint64_t convMax = 0, conv = 0; uint32_t cur = 0;
        for (const auto& m : B.P.meshes) { if (m.batch != cur) { convMax = std::max(convMax, conv); conv = 0; cur = m.batch; } conv += m.convBytes; }
        convMax = std::max(convMax, conv);
        double est = ToMB(B.P.triangles * 15 + B.P.triangles * 4 + uint64_t(B.P.instRecs.size()) * (64 + 16 + 256) + B.P.geoms.size() * 32);
        double transient = ToMB(kStagingBytes + kUploadBytes + convMax + kBlasBatchBytes + kScratchCap);
        Log("scene: VRAM estimate resident ~%.0f MB (BLAS ~15 B/triangle compacted), transient up to ~%.0f MB", est, transient);
        if (budgetMB > 0 && usedMB + est > budgetMB) Log("scene: VRAM guard: used %.0f + estimate %.0f MB is over the budget %.0f MB", usedMB, est, budgetMB);
    }
    B.triNormals.assign((size_t)(B.P.triangles + B.P.skinTris), 0u);   // + the skin slots' reserved rows (zero when none)
    B.blasVa.assign(B.P.meshes.size(), 0);
    B.blasClone.assign(B.P.meshes.size(), 0);
    {
        const float inf = std::numeric_limits<float>::infinity();
        B.meshBox.assign(B.P.meshes.size() * 6, 0.f);
        for (size_t i = 0; i < B.P.meshes.size(); ++i) { float* b = &B.meshBox[i * 6]; b[0] = b[1] = b[2] = inf; b[3] = b[4] = b[5] = -inf; }
    }
    if (!MakeBuf(B.upload, kUploadBytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ, D3D12_RESOURCE_FLAG_NONE, "ToastRT scene upload", false))
        return fail("upload heap");
    { void* p = nullptr; D3D12_RANGE r = {0, 0}; if (FAILED(B.upload.r->Map(0, &r, &p)) || !p) return fail("upload Map"); B.up = static_cast<uint8_t*>(p); }
    if (!MakeBuf(B.readback, kMaxBlasPerSubBatch * 8, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_FLAG_NONE, "ToastRT scene readback", false) ||
        !MakeBuf(B.postbuild, kMaxBlasPerSubBatch * 8, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, "ToastRT scene postbuild", false))
        return fail("readback / postbuild buffers");
    std::vector<float> posTmp; std::vector<uint32_t> idxTmp;
    for (uint32_t b = 0, m = 0; b < B.P.batches; ++b) {
        uint32_t e = m;
        while (e < B.P.meshes.size() && B.P.meshes[e].batch == b) ++e;
        if (!StageBatch(B, b, m, e, posTmp, idxTmp)) return fail("staging / upload");
        if (!BuildBlasBatch(B, m, e)) return fail("BLAS build");
        if (!Healthy()) return fail("device unhealthy");
        m = e;
    }
    g_buildRefs.clear();                   // before the release: a fault from here on must not release them twice
    B.L.ReleaseRefs();                     // every game buffer has been copied: hand them back now
    g_scene.nBlas = (uint32_t)B.P.meshes.size();
    if (!BuildTlasAndTables(B)) return fail("TLAS / tables");
    const uint64_t transientPeak = g_peak;
    B.FreeTransients();
    g_scene.built = true;
    int expect = RT_SCENE_BUILDING;
    g_state.compare_exchange_strong(expect, RT_SCENE_READY);
    g_sceneGen.fetch_add(1);
    const double total = ClockMs() - t0;
    uint64_t pools = 0; for (const auto& p : g_scene.pools) pools += p.bytes;
    Log("scene: READY in %.0f ms: %u instances, %u BLAS, %u geometries, %u triangles", total, g_scene.nInstances, g_scene.nBlas,
        g_scene.nGeometries, g_scene.nTriangles);
    Log("scene: ms: staging+convert+upload %.0f, BLAS %.0f, compaction %.0f, TLAS %.0f, tables %.0f", B.msStage, B.msBlas,
        B.msCompact, B.msTlas, B.msTables);
    Log("scene: MB: BLAS %.1f -> %.1f compacted (%u pools, %.1f allocated), TLAS %.1f, instance descs %.1f, instances %.2f, "
        "geometries %.2f, triangle normals %.1f, materials %.3f; resident %.1f, build peak %.1f (scratch peak %.1f)",
        ToMB(B.blasUncompacted), ToMB(B.blasCompacted), (unsigned)g_scene.pools.size(), ToMB(pools), ToMB(g_scene.tlas.bytes),
        ToMB(g_scene.instDescs.bytes), ToMB(g_scene.instances.bytes), ToMB(g_scene.geometries.bytes), ToMB(g_scene.triNormals.bytes),
        ToMB(g_scene.materials.bytes), ToMB(g_resident), ToMB(transientPeak), ToMB(B.scratchPeak));
    if (VramQuery(usedMB, budgetMB)) Log("scene: VRAM after the build %.0f of %.0f MB", usedMB, budgetMB);
    SetStats((float)total, &B);
    return true;
}

namespace { void EmissionGpuRelease(); }   // emissive surfaces (below)
void SceneSpecRelease();                     // 1.4 material spec table (end of this file)
void SceneSpecClearCpu();

void SceneRelease()
{
    DynamicSceneReset();          // staged dynamic updates belong to this scene
    SkinSceneReset(true);         // skin slot compositions too (RELEASE_SCENE: the GPU is idle)
    if (!g_buildRefs.empty()) {            // a build faulted (SEH): ~Build never ran
        for (IUnknown* u : g_buildRefs) if (u) u->Release();
        Log("scene: %zu game buffer reference(s) of a faulted build handed back", g_buildRefs.size());
        g_buildRefs.clear();
    }
    ReleaseGpuScene();
    EmissionGpuRelease();         // emissive surfaces: the table's GPU copy (t22 is rewritten before the next traced frame)
    SceneSpecRelease();           // 1.4 material spec table: the same for t24
    {
        std::lock_guard<std::mutex> lk(g_mx);
        if (g_hasPending) { g_pending.Clear(); g_hasPending = false; }
        // g_open (an enumeration in progress) is left to its RtSceneBegin / RtSceneCommit
    }
    g_state.store(RT_SCENE_NONE);
    g_stale.store(false);
    SetStats(0.f, nullptr);
}

bool SceneReady() { return g_scene.built && g_scene.tlas.r && !g_stale.load(); }

uint32_t SceneGeneration() { return g_sceneGen.load(); }

// ---- emissive surfaces: the material emission table (t22, RtSceneSetEmission) -------------------------------------
// Main thread: RtSceneSetEmission writes rows into g_emCpu (4 floats per material row: linear rgb, asfloat(RT_EMIS_* flags))
// and widens its dirty range; RtSceneBegin clears the table (a new scene renumbers the material rows).
// Render thread, main view: SceneEmissionNeedsPrepare / SceneEmissionPrepare (FrameBegin, the latter after a QuiesceGpu) give
// every built scene that has a table its own DEFAULT buffer of one float4 per material row (all rows written on the first
// copy) and per-slot UPLOAD buffers; SceneEmissionRecord (list A, inside RT_STAGE_SCENE_UPDATE) copies the dirty row range
// through the slot's upload buffer. A frame without changes copies nothing. The buffer is COMMON between lists (buffers
// decay at the end of a list) and NON_PIXEL_SHADER_RESOURCE after the copy inside list A.
namespace {
constexpr uint32_t kEmMaxRows = 1u << 22;               // a larger materialRow is refused (counted as out of range)
struct EmissionCpu {
    std::mutex mx;
    std::vector<float> rows;                            // 4 floats per material row
    uint32_t lo = UINT32_MAX, hi = 0;                   // dirty rows [lo, hi)
    uint32_t set = 0, refused = 0;                      // rows written / refused (materialRow < 0 or too large) since RtSceneBegin
};
EmissionCpu g_emCpu;
struct EmissionGpu {
    TrackedBuf buf, up[RT_RING];
    uint8_t*   upPtr[RT_RING] = {};
    uint32_t   rows = 0;                                // = the built scene's material rows
    uint32_t   gen = 0;                                 // scene generation the buffer belongs to (0 = none yet)
    bool       has = false;                             // buf holds this generation's table
    bool       descStale = false;                       // a released buffer may still be named by t22: rewrite it
    uint32_t   ignored = 0;                             // rows past the scene's material count (this scene)
    bool       loggedIgnored = false;
    uint64_t   copies = 0, copiedRows = 0;
};
EmissionGpu g_emGpu;

void EmissionGpuRelease()
{
    for (int i = 0; i < RT_RING; ++i) {
        if (g_emGpu.up[i].r && g_emGpu.upPtr[i]) g_emGpu.up[i].r->Unmap(0, nullptr);
        g_emGpu.upPtr[i] = nullptr;
        FreeBuf(g_emGpu.up[i], true);
    }
    if (g_emGpu.buf.r) g_emGpu.descStale = true;
    FreeBuf(g_emGpu.buf, true);
    g_emGpu.has = false; g_emGpu.rows = 0;
}
} // namespace

bool SceneEmissionNeedsPrepare()
{
    if (!SceneReady()) return false;
    bool table;
    { std::lock_guard<std::mutex> lk(g_emCpu.mx); table = g_emCpu.set != 0u; }
    const uint32_t gen = g_sceneGen.load();
    if (g_emGpu.descStale) return true;
    if (g_emGpu.gen != gen) {
        if (g_emGpu.has || table) return true;
        g_emGpu.gen = gen;                                // nothing to drop, nothing to create: t22 stays a null view
        return false;
    }
    return table && !g_emGpu.has;                         // the first table of this scene arrived after READY
}

void SceneEmissionPrepare()
{
    EmissionGpuRelease();
    g_emGpu.descStale = true;                             // the caller rewrites t22 (a view of the new buffer, or null)
    g_emGpu.gen = g_sceneGen.load();
    g_emGpu.ignored = 0; g_emGpu.loggedIgnored = false;
    uint32_t set, refused, past = 0;
    {
        std::lock_guard<std::mutex> lk(g_emCpu.mx);
        set = g_emCpu.set; refused = g_emCpu.refused;
        if (set == 0u) return;
        const uint32_t n = (uint32_t)(g_emCpu.rows.size() / 4);
        for (uint32_t k = g_scene.nMaterials; k < n; ++k)
            if (g_emCpu.rows[k * 4] != 0.f || g_emCpu.rows[k * 4 + 1] != 0.f || g_emCpu.rows[k * 4 + 2] != 0.f) ++past;
        g_emCpu.lo = 0; g_emCpu.hi = g_scene.nMaterials;  // the first copy writes every row
    }
    const uint32_t rows = std::max<uint32_t>(g_scene.nMaterials, 1u);
    const uint64_t bytes = (uint64_t)rows * 16u;
    bool ok = MakeBuf(g_emGpu.buf, bytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_FLAG_NONE,
                      "ToastRT material emission", true);
    for (int i = 0; ok && i < RT_RING; ++i) {
        ok = MakeBuf(g_emGpu.up[i], bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ, D3D12_RESOURCE_FLAG_NONE,
                     "ToastRT material emission upload", true);
        void* m = nullptr;
        if (ok && FAILED(g_emGpu.up[i].r->Map(0, nullptr, &m))) ok = false;
        g_emGpu.upPtr[i] = (uint8_t*)m;
    }
    if (!ok) {
        EmissionGpuRelease();
        Log("scene: material emission table (%u rows) could not be created: glowing surfaces stay dark in reflections", rows);
        return;
    }
    g_emGpu.rows = g_scene.nMaterials; g_emGpu.has = true;
    g_emGpu.ignored = past;
    Log("scene: material emission table for %u material rows (%.2f MB + %d x %.2f MB upload): %u row writes since the scene "
        "began, %u past the scene's rows and %u with a negative or too large row ignored", g_scene.nMaterials, ToMB(bytes),
        RT_RING, ToMB(bytes), set, past, refused);
}

bool SceneEmissionRecord(ID3D12GraphicsCommandList* cl, int slot)
{
    if (!g_emGpu.has || !g_emGpu.buf.r) return false;
    const int s = slot & (RT_RING - 1);
    uint8_t* up = g_emGpu.upPtr[s];
    if (!up) return false;
    uint32_t lo, hi, extra = 0;
    {
        std::lock_guard<std::mutex> lk(g_emCpu.mx);
        if (g_emCpu.hi <= g_emCpu.lo) return false;
        lo = g_emCpu.lo; hi = g_emCpu.hi;
        g_emCpu.lo = UINT32_MAX; g_emCpu.hi = 0;
        if (hi > g_emGpu.rows) { extra = hi - std::max(lo, g_emGpu.rows); hi = g_emGpu.rows; }
        if (lo >= hi) { g_emGpu.ignored += extra; lo = hi; }
        else {
            const uint32_t have = (uint32_t)(g_emCpu.rows.size() / 4);
            const uint32_t copyEnd = std::min(hi, have);
            if (copyEnd > lo) std::memcpy(up + (size_t)lo * 16u, &g_emCpu.rows[(size_t)lo * 4u], (size_t)(copyEnd - lo) * 16u);
            if (hi > std::max(lo, copyEnd)) std::memset(up + (size_t)std::max(lo, copyEnd) * 16u, 0, (size_t)(hi - std::max(lo, copyEnd)) * 16u);
            g_emGpu.ignored += extra;
        }
    }
    if (extra && !g_emGpu.loggedIgnored) {
        g_emGpu.loggedIgnored = true;
        Log("scene: RtSceneSetEmission: rows past the scene's %u material rows ignored (logged once per scene)", g_emGpu.rows);
    }
    if (lo >= hi) return false;
    D3D12_RESOURCE_BARRIER b = {};
    b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    b.Transition.pResource = g_emGpu.buf.r.Get();
    b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    b.Transition.StateBefore = D3D12_RESOURCE_STATE_COMMON; b.Transition.StateAfter = D3D12_RESOURCE_STATE_COPY_DEST;
    cl->ResourceBarrier(1, &b);
    cl->CopyBufferRegion(g_emGpu.buf.r.Get(), (UINT64)lo * 16u, g_emGpu.up[s].r.Get(), (UINT64)lo * 16u, (UINT64)(hi - lo) * 16u);
    b.Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_DEST; b.Transition.StateAfter = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
    cl->ResourceBarrier(1, &b);
    ++g_emGpu.copies; g_emGpu.copiedRows += hi - lo;
    return true;
}

void SceneEmissionWriteSrv(D3D12_CPU_DESCRIPTOR_HANDLE h)
{
    D3D12_SHADER_RESOURCE_VIEW_DESC d = {};
    d.Format = DXGI_FORMAT_UNKNOWN;
    d.ViewDimension = D3D12_SRV_DIMENSION_BUFFER;
    d.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    d.Buffer.FirstElement = 0;
    d.Buffer.NumElements = g_emGpu.has ? std::max<UINT>(g_emGpu.rows, 1u) : 1u;
    d.Buffer.StructureByteStride = 16;
    d.Buffer.Flags = D3D12_BUFFER_SRV_FLAG_NONE;
    G().d12->CreateShaderResourceView(g_emGpu.has ? g_emGpu.buf.r.Get() : nullptr, &d, h);   // null: reads 0
    g_emGpu.descStale = false;
}

bool SceneEmissionReady() { return g_emGpu.has; }

// Render thread, once per READY (Frame.cpp, first traced frame): is there geometry around the camera at all, as
// the TLAS was given it? Instance world boxes (object box of the converted positions x the instance transform) only: no
// triangles, so "inside N boxes" / "nearest box along an axis" bound what the GPU rays must hit.
void SceneProbe(const float cam[3])
{
    const size_t n = g_scene.instBox.size() / 6;
    if (!n) { Log("scene probe: no instance boxes"); return; }
    uint32_t inside = 0, near2 = 0, near10 = 0;
    float nearest[6];
    for (float& v : nearest) v = 200.f;
    for (size_t i = 0; i < n; ++i) {
        const float* b = &g_scene.instBox[i * 6];
        float d2 = 0.f;
        for (int k = 0; k < 3; ++k) { float q = std::max(std::max(b[k] - cam[k], 0.f), cam[k] - b[k + 3]); d2 += q * q; }
        const bool in = d2 == 0.f;
        if (in) { ++inside; continue; }                 // a box around the camera (a building): its walls are inside it
        if (d2 <= 4.f) ++near2;
        if (d2 <= 100.f) ++near10;
        for (int axis = 0; axis < 3; ++axis)           // slab test of the six axis rays from the camera
            for (int sgn = 0; sgn < 2; ++sgn) {
                const float dir = sgn ? -1.f : 1.f;
                float tmin = 0.f, tmax = 200.f;
                bool ok = true;
                for (int k = 0; k < 3 && ok; ++k) {
                    if (k != axis) { ok = cam[k] >= b[k] && cam[k] <= b[k + 3]; continue; }
                    float t0 = (b[k] - cam[k]) * dir, t1 = (b[k + 3] - cam[k]) * dir;
                    if (t0 > t1) std::swap(t0, t1);
                    tmin = std::max(tmin, t0); tmax = std::min(tmax, t1);
                    ok = tmin <= tmax;
                }
                if (ok && tmin < nearest[axis * 2 + sgn]) nearest[axis * 2 + sgn] = tmin;
            }
    }
    char ax[6][16];
    for (int k = 0; k < 6; ++k) { if (nearest[k] < 200.f) snprintf(ax[k], sizeof(ax[k]), "%.1f", nearest[k]); else snprintf(ax[k], sizeof(ax[k]), "-"); }
    const float* sb = g_scene.bounds;
    const bool out = cam[0] < sb[0] || cam[1] < sb[1] || cam[2] < sb[2] || cam[0] > sb[3] || cam[1] > sb[4] || cam[2] > sb[5];
    Log("scene probe at camera (%.1f %.1f %.1f)%s: inside %u instance boxes, %u more within 2 m, %u within 10 m (of %u); nearest "
        "box face (boxes not around the camera) +X %s -X %s +Y %s -Y %s +Z %s -Z %s m ('-' = none within 200 m)",
        cam[0], cam[1], cam[2], out ? " OUTSIDE the scene bounds" : "", inside, near2, near10, (unsigned)n, ax[0], ax[1], ax[2],
        ax[3], ax[4], ax[5]);
}

D3D12_GPU_VIRTUAL_ADDRESS SceneTlas() { return SceneReady() ? g_scene.tlas.r->GetGPUVirtualAddress() : 0; }

void SceneWriteDescriptors(D3D12_CPU_DESCRIPTOR_HANDLE dst, UINT increment)
{
    const bool ready = SceneReady();
    struct { ID3D12Resource* r; UINT n; UINT stride; } v[kSceneSrvCount] = {
        {ready ? g_scene.instances.r.Get() : nullptr, g_scene.nInstances, 16},
        {ready ? g_scene.geometries.r.Get() : nullptr, g_scene.nGeometries, 16},
        {ready ? g_scene.triNormals.r.Get() : nullptr, g_scene.nTriangles, 4},
        {ready ? g_scene.materials.r.Get() : nullptr, g_scene.nMaterials, 16},
    };
    for (UINT i = 0; i < kSceneSrvCount; ++i) {
        D3D12_SHADER_RESOURCE_VIEW_DESC d = {};
        d.Format = DXGI_FORMAT_UNKNOWN;
        d.ViewDimension = D3D12_SRV_DIMENSION_BUFFER;
        d.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        d.Buffer.FirstElement = 0;
        d.Buffer.NumElements = v[i].r ? std::max<UINT>(v[i].n, 1) : 1;   // null: a full desc of a valid view
        d.Buffer.StructureByteStride = v[i].stride;
        d.Buffer.Flags = D3D12_BUFFER_SRV_FLAG_NONE;
        D3D12_CPU_DESCRIPTOR_HANDLE h = dst; h.ptr += SIZE_T(i) * increment;
        G().d12->CreateShaderResourceView(v[i].r, &d, h);
    }
}

void SceneFillStats(RtStats& s)
{
    std::lock_guard<std::mutex> lk(g_statMx);
    s.sceneBuildMs = g_stats.buildMs;
    s.sceneInstances = g_stats.instances; s.sceneBlas = g_stats.blas; s.sceneTriangles = g_stats.triangles; s.sceneSkipped = g_stats.skipped;
    s.sceneMB = g_stats.sceneMB; s.peakBuildMB = g_stats.peakMB;
}

} // namespace rt

// =================================================================================================================
// exports (main thread; no D3D work besides COM AddRef / Release)
// =================================================================================================================
using namespace rt;

extern "C" RT_API int32_t RtSceneBegin(void)
{
    try {   // no C++ exception (bad_alloc) may unwind into Mono
        std::lock_guard<std::mutex> lk(g_mx);
        if (g_state.load() == RT_SCENE_BUILDING) return -3;   // busy: retry next frame
        g_open.Clear();
        if (g_hasPending) { g_pending.Clear(); g_hasPending = false; }
        g_isOpen = true;
        rt::DynamicSceneReset();      // RtSceneBegin drops staged instance updates (thread-safe in Dynamic.cpp)
        rt::SkinSceneReset(false);    // and the skin slot compositions (they belong to the old scene's slot rows)
        g_stale.store(true);          // the built scene (if any) belongs to an older hand-over: not traced any more
        g_state.store(RT_SCENE_NONE);
        {   // emissive surfaces: a new scene renumbers the material rows
            std::lock_guard<std::mutex> le(g_emCpu.mx);
            g_emCpu.rows.clear(); g_emCpu.lo = UINT32_MAX; g_emCpu.hi = 0; g_emCpu.set = 0; g_emCpu.refused = 0;
        }
        rt::SceneSpecClearCpu();      // 1.4 material spec table: the same
        return 0;
    } catch (...) { return -1; }
}

extern "C" RT_API int32_t RtSceneAddMeshes(const RtMeshDesc* meshes, int32_t count)
{
    try {   // no C++ exception (bad_alloc) may unwind into Mono
        if (count < 0 || (count > 0 && !meshes)) return -1;
        std::lock_guard<std::mutex> lk(g_mx);
        if (!g_isOpen) return -2;
        if ((int64_t)g_open.meshes.size() + count > INT32_MAX) return -1;
        const int32_t first = (int32_t)g_open.meshes.size();
        g_open.meshes.reserve(g_open.meshes.size() + (size_t)count);   // a throw here comes before any AddRef
        for (int32_t i = 0; i < count; ++i) {
            MeshIn m; m.d = meshes[i]; m.cpu = -1;
            if (m.d.vertexBuffer) { static_cast<IUnknown*>(m.d.vertexBuffer)->AddRef(); ++g_open.heldRefs; }
            if (m.d.indexBuffer) { static_cast<IUnknown*>(m.d.indexBuffer)->AddRef(); ++g_open.heldRefs; }
            g_open.meshes.push_back(m);
        }
        return first;
    } catch (...) { return -1; }
}

extern "C" RT_API int32_t RtSceneAddSubmeshes(const RtSubmeshDesc* subs, int32_t count)
{
    try {   // no C++ exception (bad_alloc) may unwind into Mono
        if (count < 0 || (count > 0 && !subs)) return -1;
        std::lock_guard<std::mutex> lk(g_mx);
        if (!g_isOpen) return -2;
        if ((int64_t)g_open.subs.size() + count > INT32_MAX) return -1;
        const int32_t first = (int32_t)g_open.subs.size();
        g_open.subs.insert(g_open.subs.end(), subs, subs + count);
        return first;
    } catch (...) { return -1; }
}

extern "C" RT_API int32_t RtSceneAddCpuMesh(const float* positions, int32_t vertexCount, const uint32_t* indices, int32_t indexCount)
{
    try {   // no C++ exception (bad_alloc) may unwind into Mono
        if (!positions || !indices || vertexCount <= 0 || indexCount <= 0) return -1;
        std::lock_guard<std::mutex> lk(g_mx);
        if (!g_isOpen) return -2;
        if ((int64_t)g_open.meshes.size() + 1 > INT32_MAX) return -1;
        CpuMesh c;
        c.pos.assign(positions, positions + size_t(vertexCount) * 3);
        c.idx.assign(indices, indices + indexCount);
        MeshIn m = {};
        m.d.vertexCount = vertexCount; m.d.vertexStride = 12; m.d.positionOffset = 0; m.d.positionFormat = RT_POS_FLOAT32;
        m.d.indexFormat = 1; m.d.firstSubmesh = -1; m.d.submeshCount = 1;   // implicit submesh, not in the global list
        m.cpu = (int32_t)g_open.cpu.size();
        g_open.cpu.push_back(std::move(c));
        g_open.meshes.push_back(m);
        return (int32_t)g_open.meshes.size() - 1;
    } catch (...) { return -1; }
}

extern "C" RT_API int32_t RtSceneAddMaterials(const RtMaterialDesc* mats, int32_t count)
{
    try {   // no C++ exception (bad_alloc) may unwind into Mono
        if (count < 0 || (count > 0 && !mats)) return -1;
        std::lock_guard<std::mutex> lk(g_mx);
        if (!g_isOpen) return -2;
        if ((int64_t)g_open.mats.size() + count > INT32_MAX) return -1;
        const int32_t first = (int32_t)g_open.mats.size();
        g_open.mats.insert(g_open.mats.end(), mats, mats + count);
        return first;
    } catch (...) { return -1; }
}

extern "C" RT_API int32_t RtSceneAddInstances(const RtInstanceDesc* inst, int32_t count)
{
    try {   // no C++ exception (bad_alloc) may unwind into Mono
        if (count < 0 || (count > 0 && !inst)) return -1;
        std::lock_guard<std::mutex> lk(g_mx);
        if (!g_isOpen) return -2;
        if ((int64_t)g_open.insts.size() + count > INT32_MAX) return -1;
        const int32_t first = (int32_t)g_open.insts.size();
        g_open.insts.insert(g_open.insts.end(), inst, inst + count);
        return first;
    } catch (...) { return -1; }
}

extern "C" RT_API int32_t RtSceneCommit(void)
{
    try {   // no C++ exception (bad_alloc) may unwind into Mono
        std::lock_guard<std::mutex> lk(g_mx);
        if (!g_isOpen) return -2;
        if (g_hasPending) g_pending.Clear();
        g_pending = std::move(g_open); g_open = SceneLists();
        g_hasPending = true; g_isOpen = false;
        g_state.store(RT_SCENE_PENDING);
        return 0;
    } catch (...) { return -1; }
}

extern "C" RT_API int32_t RtGetSceneState(void) { return g_state.load(); }

// Emissive surfaces (feature "emissive-surfaces"): material emission rows, see SceneEmissionPrepare above. Main thread.
extern "C" RT_API int32_t RtSceneSetEmission(const RtEmissionDesc* rows, int32_t count)
{
    try {   // no C++ exception (bad_alloc) may unwind into Mono
        if (count < 0 || (count > 0 && !rows)) return -1;
        if (count == 0) return 0;
        std::lock_guard<std::mutex> lk(g_emCpu.mx);
        for (int32_t i = 0; i < count; ++i) {
            const RtEmissionDesc& r = rows[i];
            if (r.materialRow < 0 || (uint32_t)r.materialRow >= kEmMaxRows) { ++g_emCpu.refused; continue; }
            const uint32_t k = (uint32_t)r.materialRow;
            if ((size_t)k * 4u + 4u > g_emCpu.rows.size()) {
                const size_t want = std::min<size_t>(std::max<size_t>((size_t)k + 1u, g_emCpu.rows.size() / 4u * 2u), kEmMaxRows);
                g_emCpu.rows.resize(want * 4u, 0.f);
            }
            const float c[3] = { r.r, r.g, r.b };
            float* d = &g_emCpu.rows[(size_t)k * 4u];
            for (int j = 0; j < 3; ++j) d[j] = std::isfinite(c[j]) && c[j] > 0.f ? c[j] : 0.f;   // NaN / negative -> none
            uint32_t f = r.flags; std::memcpy(&d[3], &f, 4);
            g_emCpu.lo = std::min(g_emCpu.lo, k); g_emCpu.hi = std::max(g_emCpu.hi, k + 1u);
            ++g_emCpu.set;
        }
        return 0;
    } catch (...) { return -1; }
}

// ---- 1.4 material spec table (feature "material-spec"; t24 MaterialSpec, export 53 RtSceneSetMaterialSpec) ------------------
// Same pattern as the emission table above: main thread RtSceneSetMaterialSpec writes rows into
// g_spCpu (4 floats per material row: specular F0 linear rgb, smoothness; each clamped to 0..1, NaN -> 0) and widens the dirty
// range; RtSceneBegin clears it. Render thread, main view: SceneSpecNeedsPrepare / SceneSpecPrepare (FrameBegin, the latter
// after a QuiesceGpu) give every built scene that has a table its own DEFAULT buffer (one float4 per material row, all rows
// written by the first copy) and per-slot UPLOAD buffers; SceneSpecRecord (list A, inside RT_STAGE_SCENE_UPDATE) copies the
// dirty row range. A row never set reads 0 (= no entry: Spec.hlsli RtHitSpec adds nothing). t24 is a null view (reads 0)
// without a table.
namespace rt {
namespace {
constexpr uint32_t kSpMaxRows = 1u << 22;               // a larger materialRow is refused (counted as out of range)
struct SpecCpu {
    std::mutex mx;
    std::vector<float> rows;                            // 4 floats per material row
    uint32_t lo = UINT32_MAX, hi = 0;                   // dirty rows [lo, hi)
    uint32_t set = 0, refused = 0;                      // rows written / refused (materialRow < 0 or too large) since RtSceneBegin
};
SpecCpu g_spCpu;
struct SpecGpu {
    TrackedBuf buf, up[RT_RING];
    uint8_t*   upPtr[RT_RING] = {};
    uint32_t   rows = 0;                                // = the built scene's material rows
    uint32_t   gen = 0;                                 // scene generation the buffer belongs to (0 = none yet)
    bool       has = false;                             // buf holds this generation's table
    bool       descStale = false;                       // a released buffer may still be named by t24: rewrite it
    bool       loggedIgnored = false;
    uint64_t   copies = 0, copiedRows = 0;
};
SpecGpu g_spGpu;

void SpecGpuRelease()
{
    for (int i = 0; i < RT_RING; ++i) {
        if (g_spGpu.up[i].r && g_spGpu.upPtr[i]) g_spGpu.up[i].r->Unmap(0, nullptr);
        g_spGpu.upPtr[i] = nullptr;
        FreeBuf(g_spGpu.up[i], true);
    }
    if (g_spGpu.buf.r) g_spGpu.descStale = true;
    FreeBuf(g_spGpu.buf, true);
    g_spGpu.has = false; g_spGpu.rows = 0;
}
} // namespace
void SceneSpecClearCpu()                                // RtSceneBegin: a new scene renumbers the material rows
{
    std::lock_guard<std::mutex> lk(g_spCpu.mx);
    g_spCpu.rows.clear(); g_spCpu.lo = UINT32_MAX; g_spCpu.hi = 0; g_spCpu.set = 0; g_spCpu.refused = 0;
}
namespace {
float Unit(float v) { return std::isfinite(v) ? std::min(1.f, std::max(0.f, v)) : 0.f; }
} // namespace

bool SceneSpecNeedsPrepare()
{
    if (!SceneReady()) return false;
    bool table;
    { std::lock_guard<std::mutex> lk(g_spCpu.mx); table = g_spCpu.set != 0u; }
    const uint32_t gen = g_sceneGen.load();
    if (g_spGpu.descStale) return true;
    if (g_spGpu.gen != gen) {
        if (g_spGpu.has || table) return true;
        g_spGpu.gen = gen;                                // nothing to drop, nothing to create: t24 stays a null view
        return false;
    }
    return table && !g_spGpu.has;                         // the first table of this scene arrived after READY
}

void SceneSpecPrepare()
{
    SpecGpuRelease();
    g_spGpu.descStale = true;                             // the caller rewrites t24 (a view of the new buffer, or null)
    g_spGpu.gen = g_sceneGen.load();
    g_spGpu.loggedIgnored = false;
    uint32_t set, refused, past = 0;
    double f0 = 0.0, sm = 0.0; uint32_t nz = 0;
    {
        std::lock_guard<std::mutex> lk(g_spCpu.mx);
        set = g_spCpu.set; refused = g_spCpu.refused;
        if (set == 0u) return;
        const uint32_t n = (uint32_t)(g_spCpu.rows.size() / 4);
        for (uint32_t k = 0; k < n; ++k) {
            const float* r = &g_spCpu.rows[(size_t)k * 4u];
            if (r[0] == 0.f && r[1] == 0.f && r[2] == 0.f && r[3] == 0.f) continue;
            if (k >= g_scene.nMaterials) { ++past; continue; }
            ++nz; f0 += std::max(r[0], std::max(r[1], r[2])); sm += r[3];
        }
        g_spCpu.lo = 0; g_spCpu.hi = g_scene.nMaterials;  // the first copy writes every row
    }
    const uint32_t rows = std::max<uint32_t>(g_scene.nMaterials, 1u);
    const uint64_t bytes = (uint64_t)rows * 16u;
    bool ok = MakeBuf(g_spGpu.buf, bytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_FLAG_NONE,
                      "ToastRT material spec", true);
    for (int i = 0; ok && i < RT_RING; ++i) {
        ok = MakeBuf(g_spGpu.up[i], bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ, D3D12_RESOURCE_FLAG_NONE,
                     "ToastRT material spec upload", true);
        void* m = nullptr;
        if (ok && FAILED(g_spGpu.up[i].r->Map(0, nullptr, &m))) ok = false;
        g_spGpu.upPtr[i] = (uint8_t*)m;
    }
    if (!ok) {
        SpecGpuRelease();
        Log("scene: material spec table (%u rows) could not be created: reflection hits keep no specular", rows);
        return;
    }
    g_spGpu.rows = g_scene.nMaterials; g_spGpu.has = true;
    Log("scene: material spec table for %u material rows (%.2f MB + %d x %.2f MB upload): %u row writes since the scene began, "
        "%u rows with data (mean max F0 %.3f, mean smoothness %.3f), %u past the scene's rows and %u with a negative or too large "
        "row ignored", g_scene.nMaterials, ToMB(bytes), RT_RING, ToMB(bytes), set, nz, nz ? f0 / nz : 0.0, nz ? sm / nz : 0.0, past,
        refused);
}

bool SceneSpecRecord(ID3D12GraphicsCommandList* cl, int slot)
{
    if (!g_spGpu.has || !g_spGpu.buf.r) return false;
    const int s = slot & (RT_RING - 1);
    uint8_t* up = g_spGpu.upPtr[s];
    if (!up) return false;
    uint32_t lo, hi, extra = 0;
    {
        std::lock_guard<std::mutex> lk(g_spCpu.mx);
        if (g_spCpu.hi <= g_spCpu.lo) return false;
        lo = g_spCpu.lo; hi = g_spCpu.hi;
        g_spCpu.lo = UINT32_MAX; g_spCpu.hi = 0;
        if (hi > g_spGpu.rows) { extra = hi - std::max(lo, g_spGpu.rows); hi = g_spGpu.rows; }
        if (lo < hi) {
            const uint32_t have = (uint32_t)(g_spCpu.rows.size() / 4);
            const uint32_t copyEnd = std::min(hi, have);
            if (copyEnd > lo) std::memcpy(up + (size_t)lo * 16u, &g_spCpu.rows[(size_t)lo * 4u], (size_t)(copyEnd - lo) * 16u);
            if (hi > std::max(lo, copyEnd)) std::memset(up + (size_t)std::max(lo, copyEnd) * 16u, 0, (size_t)(hi - std::max(lo, copyEnd)) * 16u);
        }
    }
    if (extra && !g_spGpu.loggedIgnored) {
        g_spGpu.loggedIgnored = true;
        Log("scene: RtSceneSetMaterialSpec: rows past the scene's %u material rows ignored (logged once per scene)", g_spGpu.rows);
    }
    if (lo >= hi) return false;
    D3D12_RESOURCE_BARRIER b = {};
    b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    b.Transition.pResource = g_spGpu.buf.r.Get();
    b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    b.Transition.StateBefore = D3D12_RESOURCE_STATE_COMMON; b.Transition.StateAfter = D3D12_RESOURCE_STATE_COPY_DEST;
    cl->ResourceBarrier(1, &b);
    cl->CopyBufferRegion(g_spGpu.buf.r.Get(), (UINT64)lo * 16u, g_spGpu.up[s].r.Get(), (UINT64)lo * 16u, (UINT64)(hi - lo) * 16u);
    b.Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_DEST; b.Transition.StateAfter = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
    cl->ResourceBarrier(1, &b);
    ++g_spGpu.copies; g_spGpu.copiedRows += hi - lo;
    return true;
}

void SceneSpecWriteSrv(D3D12_CPU_DESCRIPTOR_HANDLE h)
{
    D3D12_SHADER_RESOURCE_VIEW_DESC d = {};
    d.Format = DXGI_FORMAT_UNKNOWN;
    d.ViewDimension = D3D12_SRV_DIMENSION_BUFFER;
    d.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    d.Buffer.FirstElement = 0;
    d.Buffer.NumElements = g_spGpu.has ? std::max<UINT>(g_spGpu.rows, 1u) : 1u;
    d.Buffer.StructureByteStride = 16;
    d.Buffer.Flags = D3D12_BUFFER_SRV_FLAG_NONE;
    G().d12->CreateShaderResourceView(g_spGpu.has ? g_spGpu.buf.r.Get() : nullptr, &d, h);   // null: reads 0
    g_spGpu.descStale = false;
}

void SceneSpecRelease() { SpecGpuRelease(); }   // SceneRelease: the table's GPU copy (t24 is rewritten before the next traced frame)

// 1.4 shadow-only rows: TLAS rows of the built scene that are non-opaque because every material row has RT_MAT_SHADOW_ONLY.
// Frame.cpp sets RT_EXT_SHADOW_ONLY in gExtFlags.x (both views) while it is > 0: sun and light-shadow rays that cull leaves
// then run Rays.hlsli's candidate loop for these instances (else they cull them with the leaves).
uint32_t SceneShadowOnlyInstances() { return SceneReady() ? g_scene.nShadowOnlyInst : 0u; }
uint32_t SceneShadowOnlyMask() { return SceneReady() ? g_scene.nShadowOnlyMask : 0u; }
} // namespace rt

// Material spec table (feature "material-spec"): see SceneSpecPrepare above. Main thread. Returns 0, -1 for count < 0 or
// NULL rows with count > 0 (RtSceneSetEmission's convention); rows with an out-of-range materialRow are counted and ignored.
extern "C" RT_API int32_t RtSceneSetMaterialSpec(const RtMaterialSpecDesc* rows, int32_t count)
{
    try {   // no C++ exception (bad_alloc) may unwind into Mono
        if (count < 0 || (count > 0 && !rows)) return -1;
        if (count == 0) return 0;
        std::lock_guard<std::mutex> lk(g_spCpu.mx);
        for (int32_t i = 0; i < count; ++i) {
            const RtMaterialSpecDesc& r = rows[i];
            if (r.materialRow < 0 || (uint32_t)r.materialRow >= kSpMaxRows) { ++g_spCpu.refused; continue; }
            const uint32_t k = (uint32_t)r.materialRow;
            if ((size_t)k * 4u + 4u > g_spCpu.rows.size()) {
                const size_t want = std::min<size_t>(std::max<size_t>((size_t)k + 1u, g_spCpu.rows.size() / 4u * 2u), kSpMaxRows);
                g_spCpu.rows.resize(want * 4u, 0.f);
            }
            float* d = &g_spCpu.rows[(size_t)k * 4u];
            d[0] = Unit(r.f0r); d[1] = Unit(r.f0g); d[2] = Unit(r.f0b); d[3] = Unit(r.smoothness);
            g_spCpu.lo = std::min(g_spCpu.lo, k); g_spCpu.hi = std::max(g_spCpu.hi, k + 1u);
            ++g_spCpu.set;
        }
        return 0;
    } catch (...) { return -1; }
}
