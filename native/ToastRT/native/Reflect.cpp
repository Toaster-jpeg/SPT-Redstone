// Reflect.cpp - ray-traced reflections: the native side that is neither a kernel nor the denoiser.
//   RtSubmitReflection [M]: one RtReflParams per ring slot (mutex staging, as RtSubmitLights).
//   ReflBegin   (FRAME_BEGIN, render thread, D3D11 side): snapshot of the slot's record; the game's reflection cubemap
//               (AmbientLight.CubeRT = _MyGlobalReflectionProbe, ARGBHalf 6 faces + mips, rendered by the game one face per
//               LateUpdate) is copied every frame into our shared atlas (one 6N x 2N 2D texture: every face and mip side by
//               side; CopySubresourceRegion per face and mip, ~1 MB at 128^2). Missed reflection rays and the composite's "what
//               the game added" term sample it (Refl.hlsli, bilinear within a face, nearest mip = the game's bilinear cube RT),
//               so an open sky reflects exactly what the game reflects.
//               Also done for specular occlusion alone (record knobs.z > 0, our reflection rays off): the composite then
//               scales the game's term where the sky is hidden (Refl.hlsli RtSpecOcc) and needs the same cube to compute it.
//   ReflConstants: gRefl / gRefl2 / gReflK / gSpecOcc at byte 880 of the slot's constant buffer (Bindings.hlsli), behind
//               RtFrameConstants. Rain (1.2.0, rain): knobs.y is the rain word (ToastRT.h RT_REFL_RAIN_*), decoded into
//               gSpecOcc.z (ripple detail strength 0..1) and gSpecOcc.w (1 = reflection rays below roughness 0.15 skip the
//               character proxies); gReflK.y (the miss-ray cube mip the field carried before) is always 0.
//   ReflWriteCubeSrv: t20 2D SRV over the atlas.
// Shared-resource rule (RtInternal.h): COMMON at every list boundary; the cube copy is read-only for D3D12.
#include "RtInternal.h"

#include <cstring>
#include <mutex>

namespace {
using namespace rt;

std::mutex   g_mu;
RtReflParams g_staging[RT_RING] = {};
bool         g_staged[RT_RING] = {};
RtReflParams g_snap[RT_RING] = {};       // render thread: taken at the slot's FRAME_BEGIN, read by its FRAME_END too
bool         g_snapOk[RT_RING] = {};

struct CubeCopy {
    InteropTexture   atlas;                   // 6N x 2N single-mip 2D (a shared 6-slice texture with mips failed to open in
                                         // D3D11 on at least one driver; a plain 2D texture opens reliably)
    void*       src = nullptr;          // the game texture this copy was made for
    UINT        size = 0, mips = 0;
    int64_t     bytes = 0;
    bool        bad = false;             // src rejected (logged once per pointer)
};
CubeCopy g_cube;
bool     g_dirty = true;

// RtReflParams.knobs z / w carry floats (asuint): z = specular occlusion strength 0..1 (0 = off), w = open ratio (0 = default).
float KnobFloat(uint32_t u) { float f; memcpy(&f, &u, 4); return f; }
float SpecOccStrength(const RtReflParams& r)
{
    const float f = KnobFloat(r.knobs.z);
    return f == f && f > 0.0f ? (f > 1.0f ? 1.0f : f) : 0.0f;    // NaN / negative = off
}
float SpecOccOpenRatio(const RtReflParams& r)
{
    const float f = KnobFloat(r.knobs.w);
    return f == f && f >= 0.05f && f <= 4.0f ? f : 0.8f;          // 0 / out of range = the default
}

// Atlas layout (shaders/Refl.hlsli RtReflCubeLoad): face f, mip m (n = N >> m) at x = f N, y = 2N - 2n (mip 0 at y 0).
UINT AtlasY(UINT N, UINT m) { return 2u * N - 2u * (N >> m); }

void DropCube()
{
    if (g_cube.bytes) TrackMemory("frame", -g_cube.bytes);
    g_cube = CubeCopy();
    g_dirty = true;
}

bool MakeCube(void* src, const D3D11_TEXTURE2D_DESC& d)
{
    DropCube();
    g_cube.src = src;
    UINT mips = d.MipLevels;
    while (mips > 1 && (d.Width >> (mips - 1)) < 1) --mips;
    const bool half = d.Format == DXGI_FORMAT_R16G16B16A16_FLOAT || d.Format == DXGI_FORMAT_R16G16B16A16_TYPELESS;
    if (!half || d.ArraySize != 6 || d.Width != d.Height || d.Width < 4 || d.Width > 1024 || mips == 0 || d.SampleDesc.Count != 1) {
        Log("refl: game cubemap %ux%u x%u mips %u fmt %d is not a 6-face ARGBHalf cube we can copy: reflections off", d.Width, d.Height,
            d.ArraySize, d.MipLevels, (int)d.Format);
        g_cube.bad = true;
        return false;
    }
    if (!CreateInteropTexture(g_cube.atlas, 6u * d.Width, 2u * d.Width, DXGI_FORMAT_R16G16B16A16_FLOAT, false, "refl cube atlas")) {
        Log("refl: shared cube atlas %ux%u failed: reflections off", 6u * d.Width, 2u * d.Width);
        g_cube = CubeCopy(); g_cube.src = src; g_cube.bad = true;
        return false;
    }
    g_cube.size = d.Width; g_cube.mips = mips;
    D3D12_RESOURCE_DESC rd = g_cube.atlas.r12->GetDesc();
    D3D12_RESOURCE_ALLOCATION_INFO ai = G().d12->GetResourceAllocationInfo(0, 1, &rd);
    g_cube.bytes = ai.SizeInBytes == UINT64_MAX ? 0 : (int64_t)ai.SizeInBytes;
    if (g_cube.bytes) TrackMemory("frame", g_cube.bytes);
    Log("refl: copy of the game's reflection cubemap (%ux%u, %u mips) in a shared %ux%u atlas: %.2f MB", d.Width, d.Height, mips,
        6u * d.Width, 2u * d.Width, g_cube.bytes / 1048576.0);
    g_dirty = true;
    return true;
}
} // namespace

namespace rt {

bool ReflBegin(int slot, const RtFrameParams& p, bool ctxRefl)
{
    slot &= RT_RING - 1;
    { std::lock_guard<std::mutex> lk(g_mu); g_snap[slot] = g_staging[slot]; g_snapOk[slot] = g_staged[slot]; g_staged[slot] = false; }
    if (!g_snapOk[slot] || !g_snap[slot].texCube) { g_snapOk[slot] = false; return false; }
    const bool rays = ctxRefl && (p.flags & RT_FF_REFL) && (p.gpu.mode.x & RT_CF_REFL);
    const bool so = SpecOccStrength(g_snap[slot]) > 0.0f && (p.gpu.mode.x & RT_CF_GI);   // specular occlusion reads the GI
    if (!rays && !so) { g_snapOk[slot] = false; return false; }
    void* src = g_snap[slot].texCube;
    if (src != g_cube.src) {
        ComPtr<ID3D11Texture2D> t;
        if (FAILED(((IUnknown*)src)->QueryInterface(IID_PPV_ARGS(&t)))) {
            DropCube(); g_cube.src = src; g_cube.bad = true;
            Log("refl: the cubemap pointer is not an ID3D11Texture2D: reflections off");
        } else {
            D3D11_TEXTURE2D_DESC d; t->GetDesc(&d);
            MakeCube(src, d);
        }
    }
    if (g_cube.bad || !g_cube.atlas.t11) { g_snapOk[slot] = false; return false; }
    ID3D11DeviceContext4* c = G().ctx11.Get();
    ComPtr<ID3D11Texture2D> t; ((IUnknown*)src)->QueryInterface(IID_PPV_ARGS(&t));
    D3D11_TEXTURE2D_DESC sd; t->GetDesc(&sd);
    const UINT N = g_cube.size;
    for (UINT face = 0; face < 6; ++face)
        for (UINT m = 0; m < g_cube.mips; ++m)
            c->CopySubresourceRegion(g_cube.atlas.t11.Get(), 0, face * N, AtlasY(N, m), 0, (ID3D11Resource*)src,
                                     D3D11CalcSubresource(m, face, sd.MipLevels), nullptr);
    return rays;
}

void ReflConstants(int slot, uint8_t* cbSlot)
{
    slot &= RT_RING - 1;
    uint8_t* d = cbSlot + sizeof(RtFrameConstants);   // 880: gRefl, gRefl2, gReflK, gSpecOcc
    if (!g_snapOk[slot]) { memset(d, 0, 64); return; }
    RtReflParams r = g_snap[slot];
    // rain: the rain word -> gSpecOcc.z / .w (Refl.hlsli RtReflRipple, trace_refl.hlsl character skip)
    const float ripple = (float)(r.knobs.y & RT_REFL_RAIN_RIPPLE_MASK) / 65535.0f;
    const float skipChar = (r.knobs.y & RT_REFL_RAIN_SKIP_CHAR) ? 1.0f : 0.0f;
    const float so[4] = { SpecOccStrength(r), SpecOccOpenRatio(r), ripple, skipChar };
    if (r.knobs.x < 1u) r.knobs.x = 1u;
    if (r.knobs.x > 4u) r.knobs.x = 4u;
    r.knobs.y = 0u;                                   // miss-ray cube mip: always 0 (the field is the rain word since 1.2.0)
    r.knobs.z = g_cube.mips;                          // shader: number of cube mips (the game's LOD formula clamps to it)
    r.knobs.w = g_cube.size;                          // shader: cube face size N (atlas 6N x 2N)
    memcpy(d, &r.refl, 16); memcpy(d + 16, &r.game, 16); memcpy(d + 32, &r.knobs, 16); memcpy(d + 48, so, 16);
}

ID3D12Resource* ReflCube() { return g_cube.atlas.r12.Get(); }

void ReflWriteCubeSrv(D3D12_CPU_DESCRIPTOR_HANDLE h)
{
    D3D12_SHADER_RESOURCE_VIEW_DESC d = {};
    d.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
    d.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    d.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
    d.Texture2D.MipLevels = 1;
    G().d12->CreateShaderResourceView(g_cube.atlas.r12.Get(), &d, h);
    g_dirty = false;
}

bool ReflDescriptorsDirty() { return g_dirty; }

void ReflRelease()
{
    DropCube();
    std::lock_guard<std::mutex> lk(g_mu);
    for (int i = 0; i < RT_RING; ++i) { g_staged[i] = false; g_snapOk[i] = false; }
}

} // namespace rt

extern "C" RT_API int32_t RtSubmitReflection(int32_t slot, const RtReflParams* p)
{
    if (!p || p->structSize != sizeof(RtReflParams)) return RT_STATUS_BAD_PARAMS;
    const int s = slot & (RT_RING - 1);
    std::lock_guard<std::mutex> lk(g_mu);
    g_staging[s] = *p;
    g_staged[s] = true;
    return RT_STATUS_OK;
}
