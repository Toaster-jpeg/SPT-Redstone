// Lights.cpp - per-frame light list (lamps as light sources for GI bounces), uploaded once per ring slot.
//   RtSubmitLights [M]: copies up to RT_MAX_LIGHTS rows into the CPU staging of ring[slot & 3] (mutex).
//   LightsCreate    : UPLOAD buffer RT_RING x RT_MAX_LIGHTS x 80 B, persistently mapped, zeroed ("frame" memory group).
//   LightsBegin     : FRAME_BEGIN after the slot-reuse wait: with RT_FF_LIGHTS, staging[slot] -> rows slot*RT_MAX_LIGHTS..,
//                     rows past the count zeroed; without it the slot's rows are zero (count 0). The GPU only reads the rows
//                     when the host sets RT_CF_LAMPS and gLights.x > 0.
//   LightsWriteSrv  : t16, structured SRV stride 80 over all RT_RING x RT_MAX_LIGHTS rows (null structured SRV if none).
//   LightGrid*      : the world-space light grid (shaders/Lights.hlsli "light grid"), one DEFAULT buffer of kLgBytes with UAV,
//                     u13 raw view; built each frame by lightgrid.hlsl before the many-lights trace kernels, which read it and
//                     count their lamp shadow-ray outcomes into it. Zeroed at creation (committed DEFAULT memory), COMMON
//                     between lists (buffers promote to UNORDERED_ACCESS implicitly).
// Signatures: RtInternal.h.
#include "RtInternal.h"

#include <algorithm>
#include <cstring>
#include <mutex>

namespace {
using namespace rt;

constexpr UINT     kRowBytes  = sizeof(RtLightDesc);   // 80
static_assert(kRowBytes == 80, "RtLightDesc row = RtLightGpu stride");
constexpr UINT     kSlotRows  = RT_MAX_LIGHTS;
constexpr uint64_t kSlotBytes = (uint64_t)kSlotRows * kRowBytes;

std::mutex              g_mu;                            // staging (main thread writes, render thread reads)
RtLightDesc             g_staging[RT_RING][RT_MAX_LIGHTS];
int32_t                 g_stagedCount[RT_RING] = {};
ComPtr<ID3D12Resource>  g_buf;                           // UPLOAD, GENERIC_READ
uint8_t*                g_ptr = nullptr;
int64_t                 g_bytes = 0;
bool                    g_slotDirty[RT_RING] = {};       // rows of the slot not all zero
uint32_t                g_rowsUsed[RT_RING] = {};        // rows LightsBegin made valid for the slot (render thread; 0 = never ran)

// Light grid size: = Lights.hlsli RT_LG_HEADER + RT_LG_CELLS x RT_LG_STRIDE (5 levels x 16^3 cells x 208 B + 16 B).
constexpr uint64_t      kLgCells = 5ull * 16 * 16 * 16;
constexpr uint64_t      kLgBytes = 16 + kLgCells * 208;
ComPtr<ID3D12Resource>  g_grid;
int64_t                 g_gridBytes = 0;
} // namespace

namespace rt {

bool LightsCreate()
{
    if (g_buf) return true;
    // Every GI hit reads the rows, so keep them in VRAM.
    // GPU upload heap (ReBAR, Agility 616) when the device supports it, else the plain UPLOAD heap (system memory over PCIe).
    // The build's d3d12.h predates OPTIONS16 / GPU_UPLOAD: the published enum values (D3D12_FEATURE_D3D12_OPTIONS16 = 45, D3D12_HEAP_TYPE_GPU_UPLOAD = 5).
    struct Options16 { BOOL DynamicDepthBiasSupported; BOOL GPUUploadHeapSupported; } o16 = {};
    const bool gpuUpload = SUCCEEDED(G().d12->CheckFeatureSupport((D3D12_FEATURE)45, &o16, sizeof(o16))) && o16.GPUUploadHeapSupported;
    if (gpuUpload)
        g_buf = CreateBuffer((uint64_t)RT_RING * kSlotBytes, (D3D12_HEAP_TYPE)5 /* GPU_UPLOAD */, D3D12_RESOURCE_STATE_GENERIC_READ,
                             D3D12_RESOURCE_FLAG_NONE, "ToastRT lights ring (GPU upload heap)");
    const bool inVram = g_buf != nullptr;
    if (!g_buf)
        g_buf = CreateBuffer((uint64_t)RT_RING * kSlotBytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ,
                             D3D12_RESOURCE_FLAG_NONE, "ToastRT lights ring");
    Log("lights: light ring %u KB in the %s heap", (unsigned)(RT_RING * kSlotBytes / 1024),
        inVram ? "GPU upload (VRAM)" : "upload (system memory)");
    if (!g_buf) { Log("lights: light buffer unavailable (lamp bounce off)"); return true; }   // not fatal: null SRV
    void* m = nullptr;
    D3D12_RANGE none = { 0, 0 };
    if (FAILED(g_buf->Map(0, &none, &m)) || !m) { g_buf.Reset(); Log("lights: light buffer Map failed (lamp bounce off)"); return true; }
    g_ptr = static_cast<uint8_t*>(m);
    std::memset(g_ptr, 0, (size_t)(RT_RING * kSlotBytes));
    for (bool& d : g_slotDirty) d = false;
    g_bytes = (int64_t)(RT_RING * kSlotBytes);
    TrackMemory("frame", g_bytes);
    return true;
}

void LightsBegin(int slot)
{
    if (!g_ptr) return;
    slot &= RT_RING - 1;
    const bool on = (FrameSlot(slot).flags & RT_FF_LIGHTS) != 0;
    uint8_t* rows = g_ptr + (size_t)slot * kSlotBytes;
    int32_t n = 0;
    if (on) {
        std::lock_guard<std::mutex> lk(g_mu);
        n = g_stagedCount[slot];
        if (n > 0) std::memcpy(rows, g_staging[slot], (size_t)n * kRowBytes);
    }
    g_rowsUsed[slot] = n > 0 ? (uint32_t)n : 0u;
    if (n > 0 || g_slotDirty[slot]) {
        std::memset(rows + (size_t)n * kRowBytes, 0, (size_t)(kSlotRows - (UINT)n) * kRowBytes);
        g_slotDirty[slot] = n > 0;
    }
}

uint32_t LightsRows(int slot) { return g_ptr ? g_rowsUsed[slot & (RT_RING - 1)] : 0u; }

void LightsWriteSrv(D3D12_CPU_DESCRIPTOR_HANDLE h)
{
    D3D12_SHADER_RESOURCE_VIEW_DESC d = {};
    d.Format = DXGI_FORMAT_UNKNOWN; d.ViewDimension = D3D12_SRV_DIMENSION_BUFFER;
    d.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    d.Buffer.FirstElement = 0; d.Buffer.NumElements = RT_RING * RT_MAX_LIGHTS; d.Buffer.StructureByteStride = kRowBytes;
    G().d12->CreateShaderResourceView(g_buf.Get(), &d, h);   // g_buf null -> null structured SRV
}

bool LightGridCreate()
{
    if (g_grid) return true;
    g_grid = CreateBuffer(kLgBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
                          "ToastRT light grid");
    if (!g_grid) { Log("lights: light grid unavailable (many lights sample without it)"); return false; }
    g_gridBytes = (int64_t)kLgBytes;
    TrackMemory("frame", g_gridBytes);
    Log("lights: light grid %.1f MB (%u cells)", kLgBytes / (1024.0 * 1024.0), (unsigned)kLgCells);
    return true;
}

ID3D12Resource* LightGrid() { return g_grid.Get(); }
uint32_t LightGridCells() { return (uint32_t)kLgCells; }

void LightGridWriteUav(D3D12_CPU_DESCRIPTOR_HANDLE h)
{
    D3D12_UNORDERED_ACCESS_VIEW_DESC d = {};
    d.Format = DXGI_FORMAT_R32_TYPELESS; d.ViewDimension = D3D12_UAV_DIMENSION_BUFFER;
    d.Buffer.FirstElement = 0; d.Buffer.NumElements = g_grid ? (UINT)(kLgBytes / 4) : 1u; d.Buffer.Flags = D3D12_BUFFER_UAV_FLAG_RAW;
    G().d12->CreateUnorderedAccessView(g_grid.Get(), nullptr, &d, h);   // g_grid null -> null raw view
}

void LightsRelease()
{
    g_grid.Reset();
    if (g_gridBytes) TrackMemory("frame", -g_gridBytes);
    g_gridBytes = 0;
    if (g_buf && g_ptr) g_buf->Unmap(0, nullptr);
    g_buf.Reset(); g_ptr = nullptr;
    if (g_bytes) TrackMemory("frame", -g_bytes);
    g_bytes = 0;
    std::lock_guard<std::mutex> lk(g_mu);
    for (int32_t& c : g_stagedCount) c = 0;
}

// Emissive surfaces: how many of the slot's staged rows [first, first + count) carry a typeFlags bit (the glow rows of the
// exact block decide whether the light-shadow pass writes and the composite reads the glow texture). Render thread.
uint32_t LightsCountFlag(int slot, uint32_t first, uint32_t count, uint32_t flag)
{
    const int s = slot & (RT_RING - 1);
    std::lock_guard<std::mutex> lk(g_mu);
    const uint32_t n = (uint32_t)std::max<int32_t>(g_stagedCount[s], 0);
    uint32_t c = 0;
    for (uint32_t i = first; i < n && i < first + count; ++i) c += (g_staging[s][i].typeFlags & flag) != 0u ? 1u : 0u;
    return c;
}

} // namespace rt

extern "C" RT_API int32_t RtSubmitLights(int32_t slot, const RtLightDesc* lights, int32_t count)
{
    if (count < 0 || (count > 0 && !lights)) return -RT_STATUS_BAD_PARAMS;
    const int32_t n = count > (int32_t)RT_MAX_LIGHTS ? (int32_t)RT_MAX_LIGHTS : count;
    const int s = slot & (RT_RING - 1);
    std::lock_guard<std::mutex> lk(g_mu);
    if (n > 0) std::memcpy(g_staging[s], lights, (size_t)n * sizeof(RtLightDesc));
    g_stagedCount[s] = n;
    return n;
}
