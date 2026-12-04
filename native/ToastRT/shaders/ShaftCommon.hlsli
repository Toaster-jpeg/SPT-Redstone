// ShaftCommon.hlsli - the shared, non-march part of the lamp light shafts:
// row-block decoding, the shaft knobs, the visibility-map atlas layout and lookup (written by CSShaftMaps), the volume
// buffer's depth replica and the per-pixel dither offset. Used by shafts.hlsl (CSShaftMaps, CSShaftMarch, CSShaftMerge) and,
// through Shafts.hlsli, by sunshafts.hlsl. Include after Bindings.hlsli, Rays.hlsli and Lights.hlsli. The march itself lives
// in Shafts.hlsli.
#ifndef TOASTRT_SHAFTCOMMON_HLSLI
#define TOASTRT_SHAFTCOMMON_HLSLI

#define RT_LIGHTF_SHAFT        0x4000u
#define RT_SHAFT_MAX           16u
#define RT_SHAFT_ATLAS         2048u      // u24 is RT_SHAFT_ATLAS^2 R16_FLOAT
#define RT_SHAFT_NONE          65504.0    // map texel without an occluder (largest finite fp16)

// ---- row block and knobs -------------------------------------------------------------------------------------------------
// Rows: lamps | hints | exact | stochastic | area records | shafts. The shaft rows follow the area records (Lights.hlsli
// RtAreaRowsEnd); their count and the knobs are packed in gKnobs.w (bits 12..19 count, 20..21 resolution code, 24..31 strength).
uint RtShaftFirst()   { return RtAreaRowsEnd(); }
uint RtShaftCount()
{
    const uint used = RtShaftFirst() - gLights.z;
    return used >= RT_MAX_LIGHTS ? 0u : min(min((gKnobs.w >> 12) & 0xFFu, RT_SHAFT_MAX), RT_MAX_LIGHTS - used);
}
uint  RtShaftResCode()  { return (gKnobs.w >> 20) & 3u; }                      // 0 half, 1 quarter, 3 half + depth probe
uint  RtShaftDown()     { return RtShaftResCode() == 1u ? 4u : 2u; }
float RtShaftStrength() { return float((gKnobs.w >> 24) & 0xFFu) * (1.0 / 255.0); }
uint2 RtShaftSize()     { return gSize.xy / RtShaftDown(); }                    // volume buffer: (W / f) x (H / f)
// Atlas slots: S x S texels each (gPass.z), (RT_SHAFT_ATLAS / S)^2 of them; rows past the last slot get no visibility map.
uint  RtShaftSlots(uint S)            { const uint n = RT_SHAFT_ATLAS / max(S, 1u); return n * n; }
uint2 RtShaftSlotOrigin(uint i, uint S) { const uint n = RT_SHAFT_ATLAS / S; return uint2(i % n, i / n) * S; }

// ---- depth replica of the volume buffer --------------------------------------------------------------------------
// fp32 -> nearest binary16 (ties to even) -> fp32 in arithmetic, normals and subnormals; inputs in [0, 1]. Not f32tof16: it
// truncates on the test GPU's driver (S5).
float RtShaftRoundHalf(float x)
{
    const int e = int((asuint(x) >> 23) & 0xFFu) - 127;
    const float q = asfloat(uint(max(e - 10, -24) + 127) << 23);       // binary16 spacing at x
    return round(x / q) * q;                                            // round() = round_ne in DXIL
}
// Full-resolution device depth at a uv, nearest texel, clamped to the image.
float RtShaftDepthTexel(float2 uv)
{
    const int2 t = clamp(int2(floor(uv * float2(gSize.xy))), int2(0, 0), int2(gSize.xy) - 1);
    return InDepth[uint2(t)];
}
// Half-resolution replica of volume pixel p (hs = the half size): four full-resolution taps half a texel around the pixel
// centre, min on the cells with (x & 1) + (y & 1) == 1, max on the others, rounded to binary16.
float RtShaftHalfDepth(uint2 p, uint2 hs)
{
    const float2 uv = (float2(p) + 0.5) / float2(hs);
    const float2 tx = 1.0 / float2(gSize.xy);
    const float2 o  = uv - 0.5 * tx;
    const float a = RtShaftDepthTexel(o);
    const float b = RtShaftDepthTexel(float2(o.x, o.y + tx.y));
    const float c = RtShaftDepthTexel(float2(o.x + tx.x, o.y));
    const float d = RtShaftDepthTexel(o + tx);
    const bool  mn = ((p.x & 1u) + (p.y & 1u)) == 1u;
    const float r = mn ? min(min(a, b), min(c, d)) : max(max(a, b), max(c, d));
    return RtShaftRoundHalf(r);
}
// Quarter-resolution replica: the same rule applied to the half-resolution replica (computed on demand), rounded again.
float RtShaftQuarterDepth(uint2 p)
{
    const uint2 hs = gSize.xy / 2u, qs = gSize.xy / 4u;
    const float2 uv = (float2(p) + 0.5) / float2(qs);
    const float2 tx = 1.0 / float2(hs);
    const float2 o  = uv - 0.5 * tx;
    float v[4];
    [unroll] for (uint k = 0u; k < 4u; ++k)
    {
        const float2 s = o + float2(k >> 1, k & 1u) * tx;
        const uint2  h = uint2(clamp(int2(floor(s * float2(hs))), int2(0, 0), int2(hs) - 1));
        v[k] = RtShaftHalfDepth(h, hs);
    }
    const bool mn = ((p.x & 1u) + (p.y & 1u)) == 1u;
    const float r = mn ? min(min(v[0], v[1]), min(v[2], v[3])) : max(max(v[0], v[1]), max(v[2], v[3]));
    return RtShaftRoundHalf(r);
}

// ---- per-pixel march offset -----------------------------------------------------------------------------------
// The standard recursive Bayer matrix B8 (B2n = [[4Bn, 4Bn + 2], [4Bn + 3, 4Bn + 1]]) indexed B8[x mod 8][y mod 8], built from
// the bits: each level's quadrant (a = bit of x, b = bit of y) adds 2 (a ^ b) + a, the top bit in the lowest two bits of k.
// xi = (k + 1/2) / 64 in [0, 1).
float RtShaftDither(uint2 p)
{
    uint k = 0u;
    [unroll] for (uint l = 0u; l < 3u; ++l)
    {
        const uint a = (p.x >> (2u - l)) & 1u, b = (p.y >> (2u - l)) & 1u;
        k |= (2u * (a ^ b) + a) << (2u * l);
    }
    return (float(k) + 0.5) * (1.0 / 64.0);
}

// ---- one shaft row: the geometry the maps and the visibility lookup need -------------------------------------
struct RtShaft
{
    float3 pos; float range; float3 color; bool spot;
    float3 F; float3 R; float3 U;                  // spot frame: forward, right, up = cross(F, R)
    float  tanMap;                                 // tan of the volume half-angle (from cosOuter): the map's half extent
    float  gap;                                    // map rays start this far from the light (its own housing)
};
RtShaft RtShaftLoad(RtLightGpu L)
{
    RtShaft s;
    s.pos = L.pos; s.range = L.range; s.color = L.color; s.spot = (L.typeFlags & 0xFFu) == RT_LIGHT_SPOT;
    s.F = L.dir; s.R = RtUnpackTriNormal(L.tangentOct); s.U = cross(s.F, s.R);
    const float co = clamp(L.cosOuter, -0.9999, 0.9999);
    s.tanMap = sqrt(max(1.0 - co * co, 1.0e-8)) / co;
    s.gap = max(L.hardness, 0.0);
    return s;
}

// ---- visibility-map atlas (u24, written by CSShaftMaps) ------------------------------------------------------------------
// Spot: a perspective map over the volume half-angle around F (x along R, y along U). Point: six cube faces of floor(S / 3)^2
// texels in a 3 x 2 block, face f = 2 axis + (negative ? 1 : 0), (s, t) = the other two world components / |major|.
// Direction from the light of map texel t of a slot; false = t lies in no face.
bool RtShaftMapDir(RtShaft s, uint2 t, uint S, out float3 dir)
{
    dir = float3(0.0, 0.0, 1.0);
    if (s.spot)
    {
        const float2 c = ((float2(t) + 0.5) / float(S) * 2.0 - 1.0) * s.tanMap;
        dir = normalize(s.F + c.x * s.R + c.y * s.U);
        return true;
    }
    const uint Fs = S / 3u;
    const uint2 fc = t / Fs;
    if (fc.x > 2u || fc.y > 1u) return false;
    const uint  f = fc.y * 3u + fc.x;
    const float2 c = (float2(t - fc * Fs) + 0.5) / float(Fs) * 2.0 - 1.0;
    const float sg = (f & 1u) != 0u ? -1.0 : 1.0;
    const uint  ax = f >> 1;
    dir = ax == 0u ? float3(sg, c.x, c.y) : ax == 1u ? float3(c.x, sg, c.y) : float3(c.x, c.y, sg);
    dir = normalize(dir);
    return true;
}
// Visibility 0..1 of world point P from the row's light: 2 x 2 bilinear depth comparisons against the row's map slot
// (bias 0.03 m + 1 % of the distance). 1 outside the map.
float RtShaftVis(RtShaft s, uint slot, uint S, float3 P)
{
    const float3 v = P - s.pos;
    const float  dist = length(v);
    float2 uv; uint2 org = RtShaftSlotOrigin(slot, S); uint F;
    if (s.spot)
    {
        const float z = dot(v, s.F);
        if (!(z > 1.0e-5)) return 1.0;
        uv = 0.5 + 0.5 * float2(dot(v, s.R), dot(v, s.U)) / (z * s.tanMap);
        if (any(uv < 0.0) || any(uv > 1.0)) return 1.0;
        F = S;
    }
    else
    {
        const float3 a = abs(v);
        uint f; float2 st; float m;
        if (a.x >= a.y && a.x >= a.z) { f = v.x < 0.0 ? 1u : 0u; st = v.yz; m = a.x; }
        else if (a.y >= a.z)          { f = v.y < 0.0 ? 3u : 2u; st = v.xz; m = a.y; }
        else                          { f = v.z < 0.0 ? 5u : 4u; st = v.xy; m = a.z; }
        if (!(m > 1.0e-6)) return 1.0;
        uv = saturate(0.5 + 0.5 * st / m);
        F = S / 3u;
        org += uint2(f % 3u, f / 3u) * F;
    }
    const float  bias = 0.03 + 0.01 * dist;
    const float2 t  = uv * float(F) - 0.5;
    const int2   i0 = int2(floor(t));
    const float2 w  = t - float2(i0);
    float vis[4];
    [unroll] for (uint k = 0u; k < 4u; ++k)
    {
        const int2 c = clamp(i0 + int2(k & 1u, k >> 1), int2(0, 0), int2(F - 1u, F - 1u));
        vis[k] = dist <= ShaftMaps[org + uint2(c)] + bias ? 1.0 : 0.0;
    }
    return lerp(lerp(vis[0], vis[1], w.x), lerp(vis[2], vis[3], w.x), w.y);
}

#endif // TOASTRT_SHAFTCOMMON_HLSLI
