// DnScale.cpp - FSR Ray Regeneration context A at a reduced resolution (see DnScale.h).
#include "DnScale.h"

#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cwchar>
#include <algorithm>
#include <cstring>
#include <vector>

namespace rt {
namespace {

constexpr D3D12_RESOURCE_STATES kNPSR = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
constexpr D3D12_RESOURCE_STATES kUAV  = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
constexpr UINT kPerSet = 16;          // 8 SRV (t0..t7 space3) + 8 UAV (u0..u7 space3)

enum { L_LINDEPTH, L_MOTION, L_NORMALS, L_DIFFALB, L_SPECALB, L_GI, L_AO, L_REFL, L_COUNT };
struct LoDesc { const char* name; DXGI_FORMAT fmt; };
const LoDesc kLo[L_COUNT] = {
    { "RR low-res LinearDepth",    DXGI_FORMAT_R32_FLOAT },
    { "RR low-res Motion",         DXGI_FORMAT_R16G16B16A16_FLOAT },
    { "RR low-res Normals",        DXGI_FORMAT_R10G10B10A2_UNORM },
    { "RR low-res DiffuseAlbedo",  DXGI_FORMAT_R8G8B8A8_UNORM },
    { "RR low-res SpecularAlbedo", DXGI_FORMAT_R8G8B8A8_UNORM },
    { "RR low-res GiNoisy",        DXGI_FORMAT_R16G16B16A16_FLOAT },
    { "RR low-res AoNoisy",        DXGI_FORMAT_R8_UNORM },
    { "RR low-res ReflNoisy",      DXGI_FORMAT_R16G16B16A16_FLOAT },
};

// Raw low-res inputs of a view whose GI is traced at the low resolution (dn_raw.hlsl CSDnRaw): device depth, GBuffer2, indoor.
enum { R_DEPTH, R_GB2, R_INDOOR, R_COUNT };
const LoDesc kRaw[R_COUNT] = {
    { "scope low-res Depth",    DXGI_FORMAT_R32_FLOAT },
    { "scope low-res GBuffer2", DXGI_FORMAT_R10G10B10A2_UNORM },
    { "scope low-res Indoor",   DXGI_FORMAT_R16G16B16A16_FLOAT },
};

struct Set {
    ComPtr<ID3D12Resource> lo[L_COUNT];
    ComPtr<ID3D12Resource> raw[R_COUNT];   // views only (GI traced at Wl x Hl)
    uint32_t w = 0, h = 0, wl = 0, hl = 0, ctx = 0;
    float    s = 1.0f;
    bool     ok = false, refl = false;
    int64_t  bytes = 0;
};

constexpr int kSetReplay = 1;         // set 1 = replay; the live views use SetOf(view)
constexpr int kSetCount = 1 + RT_VIEW_COUNT;
Set g_set[kSetCount];                  // 0 main view, 1 replay, 2.. further views
int SetOf(int view) { return view == RT_VIEW_MAIN ? 0 : (view > 0 && view < RT_VIEW_COUNT) ? 1 + view : 0; }
// A further view's set holds the guides only: its GI / AO are traced directly at Wl x Hl (no noisy low-res copies), plus the
// raw low-res inputs of that trace. Descriptors: set k at k x kPerSet (CSDnDown), its raw block at (kSetCount + k) x kPerSet.
bool ViewSet(int k) { return k >= 2; }
ComPtr<ID3D12PipelineState> g_psoRaw, g_psoMask;
// CSDepthMask per view (independent of the low-res set: also when a view traces its GI at its own size): the view's shared
// depth (W x H, UNORDERED_ACCESS-capable), descriptor block (2 x kSetCount + set) x kPerSet.
struct Mask { ID3D12Resource* depth = nullptr; uint32_t w = 0, h = 0; };
Mask g_mask[kSetCount];
ComPtr<ID3D12RootSignature> g_rs;
ComPtr<ID3D12PipelineState> g_pso;
ComPtr<ID3D12DescriptorHeap> g_heap;
UINT g_inc = 0;
bool g_psoTried = false;
int  g_mode = -1;                      // 1.5.3: 1 = footprint mean of the noisy GI / AO (default); debug-rr-scale.txt second line "point" = point sample
float g_fileScale = -1.0f;

float FileScale()
{
    if (g_fileScale >= 0.0f) return g_fileScale;
    g_fileScale = 1.0f; g_mode = 1;   // 1.5.3 (RAINSTAB): footprint mean by default (dn_scale.hlsl header)
    const wchar_t* dir = PluginDir(); wchar_t p[MAX_PATH];
    FILE* f = (dir && swprintf(p, MAX_PATH, L"%ls\\debug-rr-scale.txt", dir) > 0) ? _wfopen(p, L"rb") : nullptr;
    if (f) {
        char line[64] = {};
        if (fgets(line, sizeof(line), f)) { const float v = (float)atof(line); if (v >= 0.25f && v <= 1.0f) g_fileScale = v; }
        if (fgets(line, sizeof(line), f)) { if (!strncmp(line, "mean", 4)) g_mode = 1; else if (!strncmp(line, "point", 5)) g_mode = 0; }
        fclose(f);
    }
    Log("RR resolution: file scale %.3f%s%s", (double)g_fileScale, g_mode ? ", noisy GI / AO: footprint mean, reflections: footprint mean" : ", noisy GI / AO: point sample, reflections: footprint mean",
        f ? " (debug-rr-scale.txt)" : " (no debug-rr-scale.txt)");
    return g_fileScale;
}

D3D12_CPU_DESCRIPTOR_HANDLE Cpu(UINT i) { D3D12_CPU_DESCRIPTOR_HANDLE h = g_heap->GetCPUDescriptorHandleForHeapStart(); h.ptr += (SIZE_T)i * g_inc; return h; }
D3D12_GPU_DESCRIPTOR_HANDLE Gpu(UINT i) { D3D12_GPU_DESCRIPTOR_HANDLE h = g_heap->GetGPUDescriptorHandleForHeapStart(); h.ptr += (UINT64)i * g_inc; return h; }

DXGI_FORMAT SrvFormat(ID3D12Resource* r, DXGI_FORMAT fallback)
{
    if (!r) return fallback;
    const DXGI_FORMAT f = r->GetDesc().Format;
    switch (f) {
    case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
    case DXGI_FORMAT_R32_TYPELESS:          return DXGI_FORMAT_R32_FLOAT;
    case DXGI_FORMAT_R10G10B10A2_TYPELESS:  return DXGI_FORMAT_R10G10B10A2_UNORM;
    case DXGI_FORMAT_R8G8B8A8_TYPELESS:     return DXGI_FORMAT_R8G8B8A8_UNORM;
    case DXGI_FORMAT_R8_TYPELESS:           return DXGI_FORMAT_R8_UNORM;
    default:                                return f;
    }
}
void Srv(ID3D12Resource* r, DXGI_FORMAT f, D3D12_CPU_DESCRIPTOR_HANDLE h)
{
    D3D12_SHADER_RESOURCE_VIEW_DESC d = {};
    d.Format = SrvFormat(r, f); d.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
    d.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING; d.Texture2D.MipLevels = 1;
    G().d12->CreateShaderResourceView(r, &d, h);
}
void Uav(ID3D12Resource* r, DXGI_FORMAT f, D3D12_CPU_DESCRIPTOR_HANDLE h)
{
    D3D12_UNORDERED_ACCESS_VIEW_DESC d = {};
    d.Format = f; d.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
    G().d12->CreateUnorderedAccessView(r, nullptr, &d, h);
}

bool EnsurePipeline()
{
    if (g_pso) return true;
    if (g_psoTried) return false;
    g_psoTried = true;
    ID3D12Device5* dev = G().d12.Get();
    size_t size = 0;
    const void* blob = FrameShaderBlob("dn_scale_CSDnDown", &size);
    if (!dev || !blob) { Log("RR resolution: kernel dn_scale_CSDnDown missing: full resolution"); return false; }
    HRESULT hr = dev->CreateRootSignature(0, blob, size, IID_PPV_ARGS(&g_rs));
    if (SUCCEEDED(hr)) {
        D3D12_COMPUTE_PIPELINE_STATE_DESC d = {};
        d.pRootSignature = g_rs.Get(); d.CS.pShaderBytecode = blob; d.CS.BytecodeLength = size;
        hr = dev->CreateComputePipelineState(&d, IID_PPV_ARGS(&g_pso));
    }
    if (SUCCEEDED(hr)) {
        D3D12_DESCRIPTOR_HEAP_DESC hd = {};
        hd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV; hd.NumDescriptors = 3 * kSetCount * kPerSet;
        hd.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        hr = dev->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&g_heap));
        g_inc = dev->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
    }
    if (FAILED(hr)) { Log("RR resolution: pipeline creation failed 0x%08lx: full resolution", (unsigned long)hr); g_rs.Reset(); g_pso.Reset(); g_heap.Reset(); return false; }
    size_t rsize = 0;   // the raw-input kernel of the views (same root signature); without it a view traces its GI at full resolution
    if (const void* rblob = FrameShaderBlob("dn_raw_CSDnRaw", &rsize)) {
        D3D12_COMPUTE_PIPELINE_STATE_DESC d = {};
        d.pRootSignature = g_rs.Get(); d.CS.pShaderBytecode = rblob; d.CS.BytecodeLength = rsize;
        if (FAILED(dev->CreateComputePipelineState(&d, IID_PPV_ARGS(&g_psoRaw)))) { g_psoRaw.Reset(); Log("RR resolution: CSDnRaw PSO failed"); }
    }
    if (const void* mblob = FrameShaderBlob("dn_raw_CSDepthMask", &rsize)) {
        D3D12_COMPUTE_PIPELINE_STATE_DESC d = {};
        d.pRootSignature = g_rs.Get(); d.CS.pShaderBytecode = mblob; d.CS.BytecodeLength = rsize;
        if (FAILED(dev->CreateComputePipelineState(&d, IID_PPV_ARGS(&g_psoMask)))) { g_psoMask.Reset(); Log("RR resolution: CSDepthMask PSO failed"); }
    }
    return true;
}

void ReleaseSet(Set& s)
{
    for (auto& r : s.lo) r.Reset();
    for (auto& r : s.raw) r.Reset();
    if (s.bytes) TrackMemory(&s >= &g_set[2] ? "scope" : "frame", -s.bytes);
    s.bytes = 0; s.ok = false; s.w = s.h = s.wl = s.hl = 0; s.ctx = 0; s.s = 1.0f; s.refl = false;
}

bool BuildSet(int which, uint32_t w, uint32_t h, uint32_t wl, uint32_t hl, bool refl, const DnSources& src)
{
    Set& s = g_set[which];
    if (!EnsurePipeline()) return false;
    const bool same = s.ok && s.wl == wl && s.hl == hl && s.refl == refl;
    if (!same) {
        ReleaseSet(s);
        const bool view = ViewSet(which);
        for (int i = 0; i < L_COUNT; ++i) {
            if (i == L_REFL && !refl) continue;
            if (view && (i == L_GI || i == L_AO || i == L_REFL)) continue;   // a view traces its GI / AO at Wl x Hl itself
            s.lo[i] = CreateTex(wl, hl, kLo[i].fmt, true, kNPSR, kLo[i].name);
            if (!s.lo[i]) { Log("RR resolution: %s %ux%u failed: full resolution", kLo[i].name, wl, hl); ReleaseSet(s); return false; }
            D3D12_RESOURCE_DESC d = s.lo[i]->GetDesc();
            D3D12_RESOURCE_ALLOCATION_INFO ai = G().d12->GetResourceAllocationInfo(0, 1, &d);
            if (ai.SizeInBytes != UINT64_MAX) s.bytes += (int64_t)ai.SizeInBytes;
        }
        for (int i = 0; view && g_psoRaw && i < R_COUNT; ++i) {
            s.raw[i] = CreateTex(wl, hl, kRaw[i].fmt, true, kNPSR, kRaw[i].name);
            if (!s.raw[i]) { Log("RR resolution: %s %ux%u failed: full resolution", kRaw[i].name, wl, hl); ReleaseSet(s); return false; }
            D3D12_RESOURCE_DESC d = s.raw[i]->GetDesc();
            D3D12_RESOURCE_ALLOCATION_INFO ai = G().d12->GetResourceAllocationInfo(0, 1, &d);
            if (ai.SizeInBytes != UINT64_MAX) s.bytes += (int64_t)ai.SizeInBytes;
        }
        TrackMemory(view ? "scope" : "frame", s.bytes);
        if (which != kSetReplay) {   // live sets at MAXIMUM residency priority
            std::vector<ID3D12Pageable*> v;
            for (auto& r : s.lo) if (r) v.push_back(r.Get());
            for (auto& r : s.raw) if (r) v.push_back(r.Get());
            if (!v.empty()) SetMaxResidency(v.data(), (UINT)v.size());
        }
    }
    ID3D12Resource* const in[L_COUNT] = { src.linDepth, src.motion, src.normals, src.diffAlb, src.specAlb, src.gi, src.ao, refl ? src.refl : nullptr };
    const UINT base = (UINT)which * kPerSet;
    for (int i = 0; i < L_COUNT; ++i) {
        Srv(in[i], kLo[i].fmt, Cpu(base + (UINT)i));
        Uav(s.lo[i].Get(), kLo[i].fmt, Cpu(base + 8u + (UINT)i));
    }
    if (ViewSet(which)) {
        ID3D12Resource* const rin[R_COUNT] = { src.rawDepth, src.rawGb2, src.rawIndoor };
        const UINT rb = (UINT)(kSetCount + which) * kPerSet;
        for (int i = 0; i < 8; ++i) {
            if (i < R_COUNT) { Srv(rin[i], kRaw[i].fmt, Cpu(rb + (UINT)i)); Uav(s.raw[i].Get(), kRaw[i].fmt, Cpu(rb + 8u + (UINT)i)); }
            else { Srv(nullptr, DXGI_FORMAT_R8G8B8A8_UNORM, Cpu(rb + (UINT)i)); Uav(nullptr, DXGI_FORMAT_R8G8B8A8_UNORM, Cpu(rb + 8u + (UINT)i)); }
        }
    }
    s.w = w; s.h = h; s.wl = wl; s.hl = hl; s.refl = refl; s.ok = true;
    return true;
}

// cbOrigin < 0 = full-width GI / AO inputs; 0 / 1 = checkerboard (packed half width, traced when
// ((x ^ y) & 1) == cbOrigin): the kernel takes each low-res pixel's GI / AO from a pixel traced this frame.
void Record(int which, ID3D12GraphicsCommandList* cl, bool refl, int cbOrigin)
{
    Set& s = g_set[which];
    if (!s.ok || !cl) return;
    D3D12_RESOURCE_BARRIER b[L_COUNT] = {}; UINT n = 0;
    auto tr = [&](D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to) {
        n = 0;
        for (auto& r : s.lo) {
            if (!r) continue;
            D3D12_RESOURCE_BARRIER& x = b[n++];
            x.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION; x.Flags = D3D12_RESOURCE_BARRIER_FLAG_NONE;
            x.Transition.pResource = r.Get(); x.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
            x.Transition.StateBefore = from; x.Transition.StateAfter = to;
        }
        if (n) cl->ResourceBarrier(n, b);
    };
    tr(kNPSR, kUAV);
    ID3D12DescriptorHeap* heaps[] = { g_heap.Get() };
    cl->SetDescriptorHeaps(1, heaps);
    cl->SetComputeRootSignature(g_rs.Get());
    const bool cb = cbOrigin >= 0;
    const uint32_t c[4] = { s.w | (s.h << 16), s.wl | (s.hl << 16),
                            ((refl && s.refl) ? 1u : 0u) | (g_mode == 1 ? 2u : 0u) | (cb ? 4u : 0u) | ((cb && (cbOrigin & 1)) ? 8u : 0u),
                            cb ? (s.w + 1u) / 2u : s.w };
    cl->SetComputeRoot32BitConstants(0, 4, c, 0);
    cl->SetComputeRootDescriptorTable(1, Gpu((UINT)which * kPerSet));
    cl->SetPipelineState(g_pso.Get());
    cl->Dispatch((s.wl + 7) / 8, (s.hl + 7) / 8, 1);
    tr(kUAV, kNPSR);
}

void FillIo(const Set& s, DenoiserIo& io)
{
    if (!s.ok) return;
    io.linearDepth = s.lo[L_LINDEPTH].Get(); io.motion = s.lo[L_MOTION].Get(); io.normals = s.lo[L_NORMALS].Get();
    io.diffuseAlbedo = s.lo[L_DIFFALB].Get(); io.specularAlbedo = s.lo[L_SPECALB].Get();
    if (s.lo[L_GI]) io.giIn = s.lo[L_GI].Get();      // a view's set has none: its noisy GI / AO are already Wl x Hl
    if (s.lo[L_AO]) io.aoIn = s.lo[L_AO].Get();
    if (s.lo[L_REFL]) io.reflIn = s.lo[L_REFL].Get();
}

D3D12_GPU_DESCRIPTOR_HANDLE RawTable(int k) { return Gpu((UINT)(kSetCount + k) * kPerSet); }   // a view set's CSDnRaw block
D3D12_GPU_DESCRIPTOR_HANDLE MaskTable(int k) { return Gpu((UINT)(2 * kSetCount + k) * kPerSet); }
D3D12_CPU_DESCRIPTOR_HANDLE MaskCpu(int k, UINT i) { return Cpu((UINT)(2 * kSetCount + k) * kPerSet + i); }

} // namespace

float DnScaleWanted(const RtFrameParams* p)
{
    const float c = p ? p->gpu.dyn.w : 0.0f;   // from the host (0 = not set)
    if (std::isfinite(c) && c >= 0.25f && c <= 1.0f) return c;
    return FileScale();
}

bool DnScaleLoFor(uint32_t w, uint32_t h, uint32_t ctx, float s, uint32_t& wl, uint32_t& hl)
{
    wl = w; hl = h;
    // GI on / off does not matter (it only switches contexts, no GPU idle): the set follows size and scale.
    // Checkerboard GI does not force full resolution: CSDnDown fills the low-res input from the traced
    // half and context A is created without the checkerboard flag (Denoiser.cpp DenoiserEnsure). ctx is unused here.
    (void)ctx;
    if (!(s < 0.99f) || w < 128 || h < 128) return false;
    wl = std::max(64u, (uint32_t)std::lround(w * (double)s));
    hl = std::max(64u, (uint32_t)std::lround(h * (double)s));
    return wl < w && hl < h;
}

bool DnScaleChanged(uint32_t w, uint32_t h, uint32_t ctx, float s, int view)
{
    uint32_t wl, hl;
    const bool want = DnScaleLoFor(w, h, ctx, s, wl, hl);
    const Set& x = g_set[SetOf(view)];
    if (!want) return x.ok;
    return !x.ok || x.w != w || x.h != h || x.wl != wl || x.hl != hl || x.refl != ((ctx & RT_FF_REFL) != 0);
}

bool DnScaleEnsure(uint32_t w, uint32_t h, uint32_t ctx, float s, const DnSources& src, int view)
{
    const int k = SetOf(view);
    uint32_t wl, hl;
    if (!DnScaleLoFor(w, h, ctx, s, wl, hl)) {
        if (g_set[k].ok) { ReleaseSet(g_set[k]); Log("RR resolution: full resolution (%ux%u)", w, h); }
        return true;
    }
    const bool ok = BuildSet(k, w, h, wl, hl, (ctx & RT_FF_REFL) != 0, src);
    g_set[k].ctx = ctx; g_set[k].s = s;
    Log("RR resolution: context A at %ux%u for %ux%u (scale %.3f, %.0f %% of the pixels)%s%s, low-res set %.1f MB", wl, hl, w, h,
        (double)s, 100.0 * wl * hl / ((double)w * h), (ctx & RT_FF_CHECKERBOARD) ? ", input from the checkerboard's traced half" : "",
        ok ? "" : " FAILED: full resolution", g_set[k].bytes / 1048576.0);
    return true;
}

bool DnScaleActive(uint32_t& wl, uint32_t& hl, int view)
{
    const Set& s = g_set[SetOf(view)];
    wl = s.wl; hl = s.hl;
    return s.ok;
}

uint32_t DnScalePassW(int view) { const Set& s = g_set[SetOf(view)]; return s.ok ? (s.wl | (s.hl << 16)) : 0u; }
void DnScaleRecord(ID3D12GraphicsCommandList* cl, bool refl, int cbOrigin, int view) { Record(SetOf(view), cl, refl, cbOrigin); }
void DnScaleIo(DenoiserIo& io, int view) { FillIo(g_set[SetOf(view)], io); }
bool DnScaleRawReady(int view) { const Set& x = g_set[SetOf(view)]; return x.ok && ViewSet(SetOf(view)) && x.raw[R_DEPTH] && g_psoRaw; }
void DnScaleRawTex(int view, ID3D12Resource*& depth, ID3D12Resource*& gb2, ID3D12Resource*& indoor)
{
    const Set& x = g_set[SetOf(view)];
    depth = x.raw[R_DEPTH].Get(); gb2 = x.raw[R_GB2].Get(); indoor = x.raw[R_INDOOR].Get();
}
void DnScaleRawRecord(ID3D12GraphicsCommandList* cl, int view)
{
    const int k = SetOf(view);
    Set& s = g_set[k];
    if (!DnScaleRawReady(view) || !cl) return;
    D3D12_RESOURCE_BARRIER b[R_COUNT] = {};
    auto tr = [&](D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to) {
        for (int i = 0; i < R_COUNT; ++i) {
            D3D12_RESOURCE_BARRIER& x = b[i];
            x.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION; x.Flags = D3D12_RESOURCE_BARRIER_FLAG_NONE;
            x.Transition.pResource = s.raw[i].Get(); x.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
            x.Transition.StateBefore = from; x.Transition.StateAfter = to;
        }
        cl->ResourceBarrier(R_COUNT, b);
    };
    tr(kNPSR, kUAV);
    ID3D12DescriptorHeap* heaps[] = { g_heap.Get() };
    cl->SetDescriptorHeaps(1, heaps);
    cl->SetComputeRootSignature(g_rs.Get());
    const uint32_t c[4] = { s.w | (s.h << 16), s.wl | (s.hl << 16), 0u, 0u };
    cl->SetComputeRoot32BitConstants(0, 4, c, 0);
    cl->SetComputeRootDescriptorTable(1, RawTable(k));
    cl->SetPipelineState(g_psoRaw.Get());
    cl->Dispatch((s.wl + 7) / 8, (s.hl + 7) / 8, 1);
    tr(kUAV, kNPSR);
}
bool DnScaleDepthMaskBind(int view, ID3D12Resource* depth, uint32_t w, uint32_t h)
{
    const int k = SetOf(view);
    g_mask[k] = Mask();
    if (view == RT_VIEW_MAIN || !depth || !EnsurePipeline() || !g_psoMask) return false;
    for (UINT i = 0; i < 8; ++i) { Srv(nullptr, DXGI_FORMAT_R8G8B8A8_UNORM, MaskCpu(k, i)); Uav(nullptr, DXGI_FORMAT_R8G8B8A8_UNORM, MaskCpu(k, 8u + i)); }
    Uav(depth, DXGI_FORMAT_R32_FLOAT, MaskCpu(k, 8u + 3u));   // u3 MDepth
    g_mask[k].depth = depth; g_mask[k].w = w; g_mask[k].h = h;
    return true;
}
void DnScaleDepthMaskRecord(ID3D12GraphicsCommandList* cl, int view)
{
    const int k = SetOf(view);
    const Mask& m = g_mask[k];
    if (!m.depth || !g_psoMask || !cl) return;
    D3D12_RESOURCE_BARRIER b = {};
    b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION; b.Transition.pResource = m.depth;
    b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    b.Transition.StateBefore = D3D12_RESOURCE_STATE_COMMON; b.Transition.StateAfter = kUAV;
    cl->ResourceBarrier(1, &b);
    ID3D12DescriptorHeap* heaps[] = { g_heap.Get() };
    cl->SetDescriptorHeaps(1, heaps);
    cl->SetComputeRootSignature(g_rs.Get());
    const uint32_t c[4] = { m.w | (m.h << 16), 0u, 0u, 0u };
    cl->SetComputeRoot32BitConstants(0, 4, c, 0);
    cl->SetComputeRootDescriptorTable(1, MaskTable(k));
    cl->SetPipelineState(g_psoMask.Get());
    cl->Dispatch((m.w + 7) / 8, (m.h + 7) / 8, 1);
    std::swap(b.Transition.StateBefore, b.Transition.StateAfter);   // back to COMMON (the shared-texture rule at list boundaries)
    cl->ResourceBarrier(1, &b);
}
int64_t DnScaleBytes() { int64_t b = 0; for (const Set& s : g_set) b += s.bytes; return b; }
void DnScaleRelease(int view) { ReleaseSet(g_set[SetOf(view)]); if (view != RT_VIEW_MAIN) g_mask[SetOf(view)] = Mask(); }
void DnScaleShutdown()
{
    for (Set& s : g_set) ReleaseSet(s);
    g_pso.Reset(); g_psoRaw.Reset(); g_psoMask.Reset(); g_rs.Reset(); g_heap.Reset();
    for (Mask& m : g_mask) m = Mask();
    g_psoTried = false;
}

bool DnScaleReplayEnsure(uint32_t w, uint32_t h, float s, const DnSources& src, uint32_t& wl, uint32_t& hl)
{
    FileScale();
    if (!DnScaleLoFor(w, h, src.refl ? RT_FF_REFL : 0u, s, wl, hl)) { ReleaseSet(g_set[kSetReplay]); return false; }
    if (!BuildSet(kSetReplay, w, h, wl, hl, src.refl != nullptr, src)) return false;
    Log("RR resolution (replay): context A at %ux%u for %ux%u (scale %.3f)", wl, hl, w, h, (double)s);
    return true;
}
void DnScaleReplayRecord(ID3D12GraphicsCommandList* cl, bool refl, int cbOrigin) { Record(kSetReplay, cl, refl, cbOrigin); }
void DnScaleReplayIo(DenoiserIo& io) { FillIo(g_set[kSetReplay], io); }
void DnScaleReplayRelease() { ReleaseSet(g_set[kSetReplay]); }

} // namespace rt
