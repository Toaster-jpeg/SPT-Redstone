// DnScale.hlsli - reads the denoised outputs (GI, AO, reflections) at full resolution when the denoiser ran at a reduced
// one (see dn_scale.hlsl). Include after Bindings.hlsli (needs gPass, gSize, LinearDepth, Normals, InDepth and the view
// helpers).
// gPass.w (composite kernels only; set by native, also in frame-capture replay): 0 = RR at full resolution (every read below
// is the plain texel); else Wl | Hl << 16 = the denoised outputs hold a Wl x Hl image in their top-left corner.
// Upsample: the 4 low-res texels around the pixel, bilinear weights x same-surface weights. The guide of low-res texel q
// is the full-res guide at RtDnSrcOf(q) (dn_scale.hlsl took exactly that pixel), so depth / normal are compared without
// a low-res guide copy: plane distance of that pixel's world position to this pixel's tangent plane (scale: 1 % of the
// view depth + 1 cm) and normal agreement (power 8). No texel on this surface: the one nearest to its plane.
#ifndef TOASTRT_DNSCALE_HLSLI
#define TOASTRT_DNSCALE_HLSLI

bool  RtDnOn() { return gPass.w != 0u; }
uint2 RtDnLo() { return uint2(gPass.w & 0xFFFFu, gPass.w >> 16); }
// Integer form, bit-identical to DnSrcOf in dn_scale.hlsl.
uint2 RtDnSrcOf(uint2 q, uint2 lo) { const uint2 full = RtSize(); return min((2u * q + 1u) * full / (2u * lo), full - 1u); }

struct RtDnTaps { uint2 q[4]; float w[4]; };

RtDnTaps RtDnWeights(uint2 px)
{
    RtDnTaps t;
    const uint2 lo = RtDnLo();
    const float2 u = (float2(px) + 0.5) * float2(lo) / float2(RtSize()) - 0.5;
    const float2 b = floor(u), f = u - b;
    const float3 P = RtWorldPos(RtViewPos(px, InDepth[px]));
    const float  z = abs(LinearDepth[px]);
    const float3 N = RtOctDecode(Normals[px].rg);
    const float  tol = 0.01 * z + 0.01;
    float sum = 0.0, bestD = 1.0e30; uint best = 0u;
    [unroll] for (uint i = 0u; i < 4u; ++i)
    {
        const int2  o = int2(i & 1u, i >> 1u);
        const uint2 q = uint2(clamp(int2(b) + o, int2(0, 0), int2(lo) - 1));
        const uint2 s = RtDnSrcOf(q, lo);
        const float ds = InDepth[s];
        float w = 0.0, d = 1.0e30;
        if (!RtIsSky(ds))
        {
            const float3 Ps = RtWorldPos(RtViewPos(s, ds));
            d = abs(dot(Ps - P, N)) / tol;
            const float3 Ns = RtOctDecode(Normals[s].rg);
            const float  nd = saturate(dot(N, Ns));
            const float  nd2 = nd * nd, nd4 = nd2 * nd2;
            w = (o.x ? f.x : 1.0 - f.x) * (o.y ? f.y : 1.0 - f.y) * exp(-0.5 * d * d) * (nd4 * nd4) + 1.0e-6;
        }
        if (d < bestD) { bestD = d; best = i; }
        t.q[i] = q; t.w[i] = w;
    }
    [unroll] for (uint j = 0u; j < 4u; ++j) sum += t.w[j];
    if (sum < 1.0e-3)   // nothing on this surface: the nearest texel alone
    {
        [unroll] for (uint k = 0u; k < 4u; ++k) t.w[k] = k == best ? 1.0 : 0.0;
        sum = 1.0;
    }
    [unroll] for (uint m = 0u; m < 4u; ++m) t.w[m] /= sum;
    return t;
}

// One thread = one pixel: the taps are computed once and shared by GI, AO and the reflections (private static).
static RtDnTaps g_dnTaps;
static bool     g_dnHave = false;
RtDnTaps RtDnTapsOf(uint2 px)
{
    if (!g_dnHave) { g_dnTaps = RtDnWeights(px); g_dnHave = true; }
    return g_dnTaps;
}

float4 RtDnRead4(Texture2D<float4> tex, uint2 px)
{
    if (!RtDnOn()) return tex[px];
    const RtDnTaps t = RtDnTapsOf(px);
    float4 v = 0.0;
    [unroll] for (uint i = 0u; i < 4u; ++i) v += t.w[i] * tex[t.q[i]];
    return v;
}
float RtDnRead1(Texture2D<float> tex, uint2 px)
{
    if (!RtDnOn()) return tex[px];
    const RtDnTaps t = RtDnTapsOf(px);
    float v = 0.0;
    [unroll] for (uint i = 0u; i < 4u; ++i) v += t.w[i] * tex[t.q[i]];
    return v;
}

#endif // TOASTRT_DNSCALE_HLSLI
