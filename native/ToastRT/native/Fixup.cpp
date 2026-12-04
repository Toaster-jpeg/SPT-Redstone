// Fixup.cpp - 1.5: the G-buffer fix-up on Unity's D3D11
// device, run by the D3D11 pass executor (D3D11Pass.cpp) for pass RT_D3D11P_PASS_FIXUP, op RT_D3D11P_OP_FIXUP.
//
// C# copies GBuffer1 into our texture (texSrc), this pass writes the fixed GBuffer1 into texDst
// (compute into a UAV, or a full-screen triangle into an RTV), C# copies texDst back into BuiltinRenderTextureType.GBuffer1 at
// BeforeLighting. The extra inputs (GBuffer2 copy, depth, matrices, knobs) come per ring slot from RtFixupSubmit (export 62).
// The executor owns the state save/restore, the timing, the kill switch and the SEH guard; this file only binds its own
// shader, constant buffer and the views of its extra inputs, and records one dispatch or draw.
// Shaders: shaders/d3d11/fixup.hlsl (FixupCS / FixupVS / FixupPS, DXBC in gen/d3d11pass_shaders.h).
#include "Fixup.h"
#include "d3d11pass_shaders.h"   // g_d3d11_FixupCS / FixupVS / FixupPS (build/build.sh)

#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>

namespace rt {
namespace fixup {
namespace {

constexpr int kParamRing = RT_RING;

struct Cb {                 // fixup.hlsl FixupCB (208 bytes)
    int32_t rect[4];
    float   c2v[16];
    float   w2v[12];
    float   aa[4];
    float   hz[4];
    float   guard[4];
    float   size[4];
    uint32_t feat[4];
};
static_assert(sizeof(Cb) == 208, "FixupCB");

struct InView { ID3D11Resource* res = nullptr; ComPtr<ID3D11ShaderResourceView> v; D3D11_TEXTURE2D_DESC desc = {}; uint64_t used = 0; };
constexpr int kInViews = 6;

struct Objs {
    ID3D11Device* dev = nullptr;   // the device the objects belong to (not referenced: the executor holds it)
    ComPtr<ID3D11ComputeShader> cs;
    ComPtr<ID3D11VertexShader> vs;
    ComPtr<ID3D11PixelShader> ps;
    ComPtr<ID3D11Buffer> cb;
    ComPtr<ID3D11RasterizerState> rs;
    ComPtr<ID3D11BlendState> bs;
    ComPtr<ID3D11DepthStencilState> dss;
    InView views[kInViews];
    uint64_t tick = 0;
};
// Never destroyed: COM objects released by a static destructor at DLL detach (process exit, after Unity's own D3D11 teardown)
// are unsafe; the RELEASE event (C# at camera destroy) drops them in an orderly way.
Objs& g_o = *new Objs;

std::mutex g_mx;
RtFixupParams g_p[kParamRing];
uint32_t g_seq[kParamRing];

void ReleaseObjs()
{
    for (InView& v : g_o.views) { v.v.Reset(); v.res = nullptr; v.used = 0; }
    g_o.cs.Reset(); g_o.vs.Reset(); g_o.ps.Reset(); g_o.cb.Reset(); g_o.rs.Reset(); g_o.bs.Reset(); g_o.dss.Reset();
    g_o.dev = nullptr;
}

char g_why[160];
const char* Why(const char* fmt, ...)
{
    va_list ap; va_start(ap, fmt); vsnprintf(g_why, sizeof(g_why), fmt, ap); va_end(ap);
    return g_why;
}

const char* Ensure(ID3D11Device* d)
{
    if (g_o.dev == d && g_o.cs) return nullptr;
    ReleaseObjs();
    HRESULT hr;
    if (FAILED(hr = d->CreateComputeShader(g_d3d11_FixupCS, sizeof(g_d3d11_FixupCS), nullptr, &g_o.cs))) return Why("fix-up CreateComputeShader 0x%08lx", (unsigned long)hr);
    if (FAILED(hr = d->CreateVertexShader(g_d3d11_FixupVS, sizeof(g_d3d11_FixupVS), nullptr, &g_o.vs))) return Why("fix-up CreateVertexShader 0x%08lx", (unsigned long)hr);
    if (FAILED(hr = d->CreatePixelShader(g_d3d11_FixupPS, sizeof(g_d3d11_FixupPS), nullptr, &g_o.ps))) return Why("fix-up CreatePixelShader 0x%08lx", (unsigned long)hr);
    D3D11_BUFFER_DESC bd = {}; bd.ByteWidth = sizeof(Cb); bd.Usage = D3D11_USAGE_DYNAMIC; bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER; bd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    if (FAILED(hr = d->CreateBuffer(&bd, nullptr, &g_o.cb))) return Why("fix-up CreateBuffer(cb) 0x%08lx", (unsigned long)hr);
    D3D11_RASTERIZER_DESC rd = {}; rd.FillMode = D3D11_FILL_SOLID; rd.CullMode = D3D11_CULL_NONE; rd.DepthClipEnable = TRUE;
    D3D11_BLEND_DESC bld = {}; bld.RenderTarget[0].RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
    D3D11_DEPTH_STENCIL_DESC dsd = {}; dsd.DepthFunc = D3D11_COMPARISON_ALWAYS;
    if (FAILED(hr = d->CreateRasterizerState(&rd, &g_o.rs)) || FAILED(hr = d->CreateBlendState(&bld, &g_o.bs)) || FAILED(hr = d->CreateDepthStencilState(&dsd, &g_o.dss)))
        return Why("fix-up pipeline states 0x%08lx", (unsigned long)hr);
    g_o.dev = d;
    Log("[fixup] G-buffer fix-up ready on the D3D11 device (compute %u B, draw %u + %u B of DXBC)", (unsigned)sizeof(g_d3d11_FixupCS),
        (unsigned)sizeof(g_d3d11_FixupVS), (unsigned)sizeof(g_d3d11_FixupPS));
    return nullptr;
}

// SRV of an extra input (GBuffer2 copy: 10:10:10:2; depth: R32 float), cached by pointer
ID3D11ShaderResourceView* InSrv(ID3D11Device* d, void* p, bool depth, int x, int y, int w, int h, const char*& why)
{
    ID3D11Resource* res = (ID3D11Resource*)p;
    if (!res) { why = Why("fix-up: %s texture missing", depth ? "depth" : "GBuffer2"); return nullptr; }
    ++g_o.tick;
    InView* freeV = nullptr; InView* oldest = &g_o.views[0];
    for (InView& v : g_o.views) {
        if (v.res == res && v.v) { v.used = g_o.tick; return v.v.Get(); }
        if (!v.v && !freeV) freeV = &v;
        if (v.used < oldest->used) oldest = &v;
    }
    ComPtr<ID3D11Texture2D> t;
    if (FAILED(res->QueryInterface(IID_PPV_ARGS(&t)))) { why = Why("fix-up: the %s pointer is not an ID3D11Texture2D", depth ? "depth" : "GBuffer2"); return nullptr; }
    ComPtr<ID3D11Device> td; t->GetDevice(&td);
    if (td.Get() != d) { why = Why("fix-up: the %s texture belongs to another device", depth ? "depth" : "GBuffer2"); return nullptr; }
    D3D11_TEXTURE2D_DESC desc; t->GetDesc(&desc);
    DXGI_FORMAT f = DXGI_FORMAT_UNKNOWN;
    if (depth) { if (desc.Format == DXGI_FORMAT_R32_FLOAT || desc.Format == DXGI_FORMAT_R32_TYPELESS) f = DXGI_FORMAT_R32_FLOAT; }
    else if (desc.Format == DXGI_FORMAT_R10G10B10A2_UNORM || desc.Format == DXGI_FORMAT_R10G10B10A2_TYPELESS) f = DXGI_FORMAT_R10G10B10A2_UNORM;
    if (f == DXGI_FORMAT_UNKNOWN || desc.SampleDesc.Count != 1 || desc.ArraySize != 1 || !(desc.BindFlags & D3D11_BIND_SHADER_RESOURCE) ||
        x + w > (int)desc.Width || y + h > (int)desc.Height) {
        why = Why("fix-up: %s refused (format %d, %u samples, %u slices, bind 0x%x, %ux%u for a %d,%d %dx%d region)", depth ? "depth" : "GBuffer2",
                  (int)desc.Format, desc.SampleDesc.Count, desc.ArraySize, desc.BindFlags, desc.Width, desc.Height, x, y, w, h);
        return nullptr;
    }
    D3D11_SHADER_RESOURCE_VIEW_DESC vd = {}; vd.Format = f; vd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; vd.Texture2D.MipLevels = 1;
    ComPtr<ID3D11ShaderResourceView> v;
    HRESULT hr = d->CreateShaderResourceView(res, &vd, &v);
    if (FAILED(hr)) { why = Why("fix-up: view of the %s texture 0x%08lx", depth ? "depth" : "GBuffer2", (unsigned long)hr); return nullptr; }
    InView* slot = freeV ? freeV : oldest;
    slot->res = res; slot->v = v; slot->desc = desc; slot->used = g_o.tick;
    return v.Get();
}

bool Finite(const float* f, int n) { for (int i = 0; i < n; ++i) if (!(f[i] == f[i]) || f[i] > 3.0e38f || f[i] < -3.0e38f) return false; return true; }

const char* Record(ID3D11Device* dev, ID3D11DeviceContext1* c, int slot, ID3D11ShaderResourceView* gb1, ID3D11View* out, bool draw,
                   int x, int y, int w, int h, ID3D11Resource* dst)
{
    RtFixupParams p;
    {
        std::lock_guard<std::mutex> l(g_mx);
        if (!g_seq[slot]) return Why("fix-up: no RtFixupSubmit for slot %d", slot);
        p = g_p[slot];
    }
    if (!Finite(p.clipToView, 16) || !Finite(p.worldToView, 12) || !Finite(p.specAA, 4) || !Finite(p.horizon, 4) || !Finite(p.guard, 4)) return "fix-up: matrices or knobs not finite";
    if (const char* e = Ensure(dev)) return e;
    const char* why = nullptr;
    ID3D11ShaderResourceView* gb2 = InSrv(dev, p.texGb2, false, x, y, w, h, why);
    if (!gb2) return why;
    ID3D11ShaderResourceView* dep = InSrv(dev, p.texDepth, true, x, y, w, h, why);
    if (!dep) return why;
    D3D11_TEXTURE2D_DESC dd; ((ID3D11Texture2D*)dst)->GetDesc(&dd);

    D3D11_MAPPED_SUBRESOURCE m;
    HRESULT hr = c->Map(g_o.cb.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &m);
    if (FAILED(hr)) return Why("fix-up Map(cb) 0x%08lx", (unsigned long)hr);
    Cb* k = (Cb*)m.pData;
    k->rect[0] = x; k->rect[1] = y; k->rect[2] = w; k->rect[3] = h;
    memcpy(k->c2v, p.clipToView, sizeof(k->c2v));
    memcpy(k->w2v, p.worldToView, sizeof(k->w2v));
    memcpy(k->aa, p.specAA, sizeof(k->aa));
    memcpy(k->hz, p.horizon, sizeof(k->hz));
    memcpy(k->guard, p.guard, sizeof(k->guard));
    // the pixel -> NDC map uses the size of the textures (the camera's render size; the region is a part of it at most)
    k->size[0] = (float)dd.Width; k->size[1] = (float)dd.Height; k->size[2] = 1.0f / (float)dd.Width; k->size[3] = 1.0f / (float)dd.Height;
    k->feat[0] = p.features & RT_FIXUP_IMPLEMENTED; k->feat[1] = k->feat[2] = k->feat[3] = 0;
    c->Unmap(g_o.cb.Get(), 0);

    ID3D11Buffer* cb = g_o.cb.Get();
    ID3D11ShaderResourceView* srv[3] = {gb1, gb2, dep};
    static ID3D11ShaderResourceView* const kNullSrv[3] = {};
    if (!draw) {
        ID3D11UnorderedAccessView* u0 = (ID3D11UnorderedAccessView*)out;
        static ID3D11UnorderedAccessView* const kNullUav[1] = {};
        c->CSSetShader(g_o.cs.Get(), nullptr, 0);
        c->CSSetConstantBuffers(0, 1, &cb);
        c->CSSetShaderResources(0, 3, srv);
        c->CSSetUnorderedAccessViews(0, 1, &u0, nullptr);
        c->Dispatch((UINT)(w + 15) / 16, (UINT)(h + 15) / 16, 1);   // fixup.hlsl TILE 16
        c->CSSetUnorderedAccessViews(0, 1, kNullUav, nullptr);
        c->CSSetShaderResources(0, 3, kNullSrv);
    } else {
        ID3D11RenderTargetView* rt0 = (ID3D11RenderTargetView*)out;
        const D3D11_VIEWPORT vp = {(FLOAT)x, (FLOAT)y, (FLOAT)w, (FLOAT)h, 0.f, 1.f};
        c->IASetInputLayout(nullptr);
        c->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        c->VSSetShader(g_o.vs.Get(), nullptr, 0);
        c->HSSetShader(nullptr, nullptr, 0);
        c->DSSetShader(nullptr, nullptr, 0);
        c->GSSetShader(nullptr, nullptr, 0);
        c->PSSetShader(g_o.ps.Get(), nullptr, 0);
        c->PSSetConstantBuffers(0, 1, &cb);
        c->PSSetShaderResources(0, 3, srv);
        c->RSSetState(g_o.rs.Get());
        c->RSSetViewports(1, &vp);
        c->OMSetBlendState(g_o.bs.Get(), nullptr, 0xFFFFFFFFu);
        c->OMSetDepthStencilState(g_o.dss.Get(), 0);
        c->OMSetRenderTargets(1, &rt0, nullptr);
        c->Draw(3, 0);
        c->OMSetRenderTargets(0, nullptr, nullptr);
        c->PSSetShaderResources(0, 3, kNullSrv);
    }
    return nullptr;
}

} // namespace

const char* Run(ID3D11Device* dev, ID3D11DeviceContext1* c, int slot, ID3D11ShaderResourceView* gb1, ID3D11View* out, bool draw,
                int x, int y, int w, int h, ID3D11Resource* src, ID3D11Resource* dst)
{
    const char* why = Record(dev, c, slot & (kParamRing - 1), gb1, out, draw, x, y, w, h, dst);
    if (why) {   // pass the game's GBuffer1 through: the C# copy-back of this frame then changes nothing
        const D3D11_BOX box = {(UINT)x, (UINT)y, 0, (UINT)(x + w), (UINT)(y + h), 1};
        c->CopySubresourceRegion(dst, 0, (UINT)x, (UINT)y, 0, src, 0, &box);
    }
    return why;
}

void Release() { ReleaseObjs(); }

} // namespace fixup
} // namespace rt

extern "C" RT_API int32_t RtFixupSubmit(int32_t slot, const RtFixupParams* p)
{
    if (!p || p->structSize != sizeof(RtFixupParams)) return -RT_STATUS_BAD_PARAMS;
    using namespace rt::fixup;
    const int s = slot & (kParamRing - 1);
    std::lock_guard<std::mutex> l(g_mx);
    g_p[s] = *p;
    if (!++g_seq[s]) g_seq[s] = 1;
    return 0;
}
