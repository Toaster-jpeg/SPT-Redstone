// direct_filter.hlsl - spatial filter of the stochastic light-shadow tier (list B, W x H, after CSTraceDirectMany).
// Two 5x5 a-trous passes (step 1, then 2) over the temporally accumulated shadow fraction f (u16, this frame's half):
//   CSDirectFilterA: history f -> u18 rows 0..H-1 (-1 = no value: no sample yet and no neighbour with one)
//   CSDirectFilterB: u18 rows 0..H-1 -> u18 rows H..2H-1 (the filtered f), and adds saturate(f) x sum(w B) (u15, this frame)
//                    to the deficit (u14) the composite subtracts.
// Edge stops: distance from the centre pixel's plane, normal, and a difference in f larger than its expected noise. That
// noise comes from the sample count: one frame's f is a Bernoulli-like estimate (variance <= f (1 - f), assumed 0.25 for
// the first frames), averaged over n frames (exponential, a = 1 / n: variance x a / (2 - a)). A converged pixel with f = 0
// (lit by every listed light) therefore takes nothing from shadowed neighbours: lit areas stay lit up to the shadow edge.
// Pixels without stochastic light (sum(w B) = 0) neither take part nor change. A pixel whose accumulated f is exactly 0
// (every ray of at least 4 frames reached its light) keeps f = 0, and one at exactly 1 keeps 1: no shadow bleeds into a lit
// pixel at an edge (if such a pixel is in fact slightly shadowed, the first blocked ray ends this; until then it is
// under-subtracted, the safe direction). A pixel without a sample yet (checkerboard option, after a history drop) takes its
// value from its neighbours only.
// The group's 16x16 neighbourhood (8x8 pixels + 4 on each side, enough for step 2) is loaded once into groupshared memory:
// f, |view z| and the normal per pixel. Tap positions come from |view z| and a view ray that is affine in the pixel offset.
// Contract: shaders/Bindings.hlsli (u14..u18, gPass.z RT_DPASS_*). Nothing global is added here.
// @entry CSDirectFilterA
// @entry CSDirectFilterB
#include "Bindings.hlsli"

#define RT_DF_TILE 16
#define RT_DF_HALO 4
groupshared float gsF[RT_DF_TILE * RT_DF_TILE];    // f, or -1 = no value / no stochastic light
groupshared float gsZ[RT_DF_TILE * RT_DF_TILE];    // |view z|
groupshared float gsNx[RT_DF_TILE * RT_DF_TILE];
groupshared float gsNy[RT_DF_TILE * RT_DF_TILE];
groupshared float gsNz[RT_DF_TILE * RT_DF_TILE];
// 1.4: the step-1 pass (A) reads at most 2 pixels out, so it loads only a 12x12 tile into its own smaller
// arrays: 144 instead of 256 texel loads per group and 2880 instead of 5120 bytes of LDS (RGA gfx1201: CSDirectFilterA 12 -> 16
// waves). Same values at the same taps: bit-identical. Pass B (step 2) keeps the 16x16 tile.
#define RT_DF_TILE_A 12
#define RT_DF_HALO_A 2
groupshared float gsFa[RT_DF_TILE_A * RT_DF_TILE_A];
groupshared float gsZa[RT_DF_TILE_A * RT_DF_TILE_A];
groupshared float gsNxa[RT_DF_TILE_A * RT_DF_TILE_A];
groupshared float gsNya[RT_DF_TILE_A * RT_DF_TILE_A];
groupshared float gsNza[RT_DF_TILE_A * RT_DF_TILE_A];
// the tile arrays of each pass (`last` is a literal at both entry points: each kernel uses only its own set)
float  RtDfF(uint i, bool last) { return last ? gsF[i] : gsFa[i]; }
float  RtDfZ(uint i, bool last) { return last ? gsZ[i] : gsZa[i]; }
float3 RtDfN(uint i, bool last) { return last ? float3(gsNx[i], gsNy[i], gsNz[i]) : float3(gsNxa[i], gsNya[i], gsNza[i]); }

float RtDirectFVar(float f, float n)
{
    n = max(n, 1.0);
    const float a = 1.0 / n;
    return max((n < 4.0 ? 0.25 : f * (1.0 - f)) * a / (2.0 - a), 1.0e-4);
}

void RtDirectAtrous(uint2 px, uint2 gid, uint gi, const bool last)
{
    const uint H   = gSize.y;
    const uint cur = (gPass.z & RT_DPASS_PARITY) != 0u ? H : 0u;
    // ---- the tile ----------------------------------------------------------------------------------------------------
    const int  tile = last ? RT_DF_TILE : RT_DF_TILE_A;
    const int2 org = int2(gid) * 8 - (last ? RT_DF_HALO : RT_DF_HALO_A);
    [unroll] for (uint k = 0u; k < 4u; ++k)
    {
        const uint t = gi + k * 64u;
        if (!last && t >= (uint)(RT_DF_TILE_A * RT_DF_TILE_A)) break;   // pass A: 3 rounds of 64 cover its 144 texels
        const int2 q = org + int2(t % (uint)tile, t / (uint)tile);
        float fv = -1.0, z = 0.0;
        float3 nq = 0.0;
        if (all(q >= 0) && all(q < (int2)gSize.xy))
        {
            const float4 h = DirectHist[uint2(q.x, (uint)q.y + cur)];
            if (h.b > 0.0)
            {
                fv = last ? DirectFilt[uint2(q)] : (h.g > 0.0 ? h.r : -1.0);
                z  = h.a;
                nq = InGBuffer2[uint2(q)].xyz * 2.0 - 1.0;
                nq = dot(nq, nq) > 1.0e-6 ? normalize(nq) : float3(0.0, 1.0, 0.0);
            }
        }
        if (last) { gsF[t] = fv; gsZ[t] = z; gsNx[t] = nq.x; gsNy[t] = nq.y; gsNz[t] = nq.z; }
        else      { gsFa[t] = fv; gsZa[t] = z; gsNxa[t] = nq.x; gsNya[t] = nq.y; gsNza[t] = nq.z; }
    }
    GroupMemoryBarrierWithGroupSync();
    if (any(px >= RtSize())) return;

    // ---- the centre --------------------------------------------------------------------------------------------------
    const float4 hc = DirectHist[uint2(px.x, px.y + cur)];
    const uint2 oF = last ? uint2(px.x, px.y + H) : px;               // where this pass writes f
    if (!(hc.b > 0.0)) { DirectFilt[oF] = last ? 0.0 : -1.0; return; }
    if (hc.g >= 4.0 && (hc.r <= 0.0 || hc.r >= 1.0))                  // converged fully lit / fully shadowed: kept as is
    {
        const float fk = hc.r <= 0.0 ? 0.0 : 1.0;
        DirectFilt[oF] = fk;
        if (last && fk > 0.0) { const float4 d = DirectDeficit[px]; DirectDeficit[px] = float4(d.rgb + DirectSumB[px].rgb, d.a); }
        return;
    }
    const int  step = last ? 2 : 1;
    const int2 lc   = int2(px) - org;                                  // centre in the tile
    const uint ic   = (uint)(lc.y * tile + lc.x);
    const float fC  = RtDfF(ic, last);
    const bool  haveC = fC >= 0.0;
    // 1 / sigma of the f weight (0 = no f weight: a centre without its own value takes its neighbours as they are)
    const float isig = haveC ? 1.0 / (3.0 * sqrt(RtDirectFVar(fC, hc.g) * (last ? 0.5 : 1.0))) : 0.0;
    // view ray scaled to |z| = 1 at this pixel and its change per pixel (RtViewPos is affine in the pixel at a fixed depth)
    const float  dC  = InDepth[px];
    const float3 v0  = RtViewPos(px, dC);
    const float  iz  = 1.0 / max(abs(v0.z), 1.0e-6);
    const float3 r0  = v0 * iz;
    const float3 rdx = RtViewPos(px + uint2(1, 0), dC) * iz - r0;
    const float3 rdy = RtViewPos(px + uint2(0, 1), dC) * iz - r0;
    const float  zC  = RtDfZ(ic, last);
    const float3 nC  = RtDfN(ic, last);
    const float3 nV  = mul((float3x3)gWorldToView, nC);                 // view-space normal (rigid transform)
    const float  ipl = 1.0 / (0.03 + 0.01 * zC);                       // 1 / plane distance tolerance (m)
    const float  kw[5] = { 1.0 / 16.0, 1.0 / 4.0, 3.0 / 8.0, 1.0 / 4.0, 1.0 / 16.0 };
    float ws = 0.0, fs = 0.0;
    [unroll] for (int dy = -2; dy <= 2; ++dy)
    {
        [unroll] for (int dx = -2; dx <= 2; ++dx)
        {
            const int2 l = lc + int2(dx, dy) * step;
            const uint i = (uint)(l.y * tile + l.x);
            const float fq = RtDfF(i, last);
            if (!(fq >= 0.0)) continue;                                    // outside the frame, no light or no value
            float w = kw[dx + 2] * kw[dy + 2];
            if (dx != 0 || dy != 0)
            {
                const float nd = saturate(dot(nC, RtDfN(i, last)));
                const float nd2 = nd * nd, nd4 = nd2 * nd2, nd8 = nd4 * nd4, nd16 = nd8 * nd8;
                const float3 vq = (r0 + float(dx * step) * rdx + float(dy * step) * rdy) * RtDfZ(i, last);
                const float3 vc = r0 * zC;
                w *= nd16 * nd16 * exp(-(abs(dot(nV, vq - vc)) * ipl + abs(fq - fC) * isig));
            }
            ws += w; fs += w * fq;
        }
    }
    float f = ws > 1.0e-6 ? fs / ws : -1.0;
    if (!last) { DirectFilt[oF] = f; return; }
    f = max(f, 0.0);                                                   // no value at all: nothing subtracted (the safe side)
    DirectFilt[oF] = f;
    const float4 d = DirectDeficit[px];
    DirectDeficit[px] = float4(d.rgb + saturate(f) * DirectSumB[px].rgb, d.a);
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSDirectFilterA(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gi : SV_GroupIndex) { RtDirectAtrous(id.xy, gid.xy, gi, false); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSDirectFilterB(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gi : SV_GroupIndex) { RtDirectAtrous(id.xy, gid.xy, gi, true); }
