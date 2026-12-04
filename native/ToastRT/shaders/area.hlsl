// area.hlsl - ray-traced shadows of the game's AreaLight panels (AreaLights.hlsli has the model). W x H each.
//   list B, inside stage RT_STAGE_DIRECT, only on frames with area records (gReserved0.z bits 16..23):
//     CSTraceArea     per 8x8 group: cull the records against the group's world box; per pixel: B of every panel that
//                     reaches it (the game's own term), a few shadow rays (the strongest RtAreaExact() panels exactly, one
//                     weighted pick among the rest) -> u19 (sum w B, raw f), u22 rows 0..H-1 (this frame's u), u21 (id, light)
//     CSAreaTemporal  reprojects last frame's S / U (u20, other half), clamps the history's f to this frame's 5x5
//                     neighbourhood of raw f (+-0.1: moving occluders leave no trail), accumulates (cap: history frames)
//     CSAreaFilterA/B two 5x5 a-trous passes (step 1, 2) on f = S / U with plane, normal and noise edge stops
//                     (as direct_filter.hlsl) -> u22 rows H..2H-1 = the filtered f
//   list D, at RT_EVENT_AREA_APPLY (after the game drew its area lights):
//     CSAreaApply     colour = max(colour - f x sum(w B), 0) in place on the shared colour copy; debug views 24 / 28 / 29
// A pixel that sees every listed panel completely has S = 0 and keeps f = 0: its colour is not written at all.
// Contract: shaders/Bindings.hlsli (t21, u19..u22, gPass.z RT_DPASS_*). Nothing global is added here.
// @entry CSTraceArea
// @entry CSAreaTemporal
// @entry CSAreaFilterA
// @entry CSAreaFilterB
// @entry CSAreaApply
#include "Bindings.hlsli"
#include "Rays.hlsli"        // the only TraceRayInline
#include "Lights.hlsli"      // RtAreaFirst / RtAreaCount, RtRectBoxMask, RtLampTangent
#include "AreaLights.hlsli"

#define RT_AREA_NONE   0xFFFFFFFFu
#define RT_AREA_CLAMP  0.05         // history f is kept within [min - 0.05, max + 0.05] of this frame's raw f around the pixel
#define RT_AREA_CLAMP_HIST 3.0      // a history the clamp had to move is shortened to this many frames (it is stale there)

groupshared uint  gsABoxMin[3];
groupshared uint  gsABoxMax[3];
groupshared uint  gsAMask[2];
groupshared float gsAF[16 * 16];     // filters: f, or -1 = no value / no panel light; temporal: raw f (12 x 12 used)
groupshared float gsAZ[16 * 16];
groupshared float gsANx[16 * 16];
groupshared float gsANy[16 * 16];
groupshared float gsANz[16 * 16];
// 1.4: the step-1 filter pass (A) reads at most 2 pixels out, so it loads only a 12x12 tile into its own
// smaller arrays: 144 instead of 256 texel loads per group, 2880 instead of 5120 bytes of LDS (RGA gfx1201: CSAreaFilterA 12 ->
// 16 waves). Same values at the same taps: bit-identical. Pass B (step 2) keeps the 16x16 tile.
groupshared float gsAFa[12 * 12];
groupshared float gsAZa[12 * 12];
groupshared float gsANxa[12 * 12];
groupshared float gsANya[12 * 12];
groupshared float gsANza[12 * 12];
// the tile arrays of each filter pass (`last` is a literal at both entry points: each kernel uses only its own set)
float  RtAfF(uint i, bool last) { return last ? gsAF[i] : gsAFa[i]; }
float  RtAfZ(uint i, bool last) { return last ? gsAZ[i] : gsAZa[i]; }
float3 RtAfN(uint i, bool last) { return last ? float3(gsANx[i], gsANy[i], gsANz[i]) : float3(gsANxa[i], gsANya[i], gsANza[i]); }

uint  RtAOrd(float f)    { const uint u = asuint(f); return (u & 0x80000000u) != 0u ? ~u : (u | 0x80000000u); }
float RtAOrdInv(uint u)  { return asfloat((u & 0x80000000u) != 0u ? (u & 0x7FFFFFFFu) : ~u); }

// Can panel record (L, X) light any point of the sphere (centre gc, radius gr)? Its clip box, and its ShadowCube if any.
bool RtAreaReaches(RtLightGpu L, RtLightGpu X, float3 gc, float gr)
{
    const float3 T = RtLampTangent(L), Bv = cross(L.dir, T);
    const float3 r = gc - L.pos;
    const float3 q = max(abs(float3(dot(r, T), dot(r, Bv), dot(r, L.dir) - 0.5 * L.range)) - float3(L.boxX, L.boxY, 0.5 * L.range), 0.0);
    if (dot(q, q) > gr * gr) return false;
    if ((X.typeFlags & RT_AREA_EXT_CUBE) != 0u)
    {
        const float3 F = RtUnpackTriNormal(X.tangentOct), U0 = RtAreaBoxUp(F, X.boxY);
        const float3 Ax = normalize(cross(F, U0)), U = cross(Ax, F);
        const float3 rc = gc - X.pos;
        const float3 qc = max(abs(float3(dot(rc, Ax), dot(rc, U), dot(rc, F))) - (X.dir + X.range), 0.0);   // + feather
        if (dot(qc, qc) > gr * gr) return false;
    }
    return true;
}

// ---- CSTraceArea -----------------------------------------------------------------------------------------------------
void RtTraceArea(uint2 px, uint2 gid, uint gi)
{
    const bool  inside = all(px < RtSize());
    const float dd     = inside ? InDepth[px] : 0.0;
    const bool  geo    = inside && !RtIsSky(dd);
    const bool  gamma  = RtHas(RT_CF_GAMMA_FRAME);
    const uint  H      = gSize.y;
    const uint  cur    = (gPass.z & RT_DPASS_PARITY) != 0u ? H : 0u;
    float3 vp = 0.0, P = 0.0, n = float3(0.0, 1.0, 0.0);
    if (geo)
    {
        vp = RtViewPos(px, dd);
        P  = RtWorldPos(vp);
        n  = InGBuffer2[px].xyz * 2.0 - 1.0;
        const float nl2 = dot(n, n);
        n = nl2 > 1.0e-6 ? n * rsqrt(nl2) : normalize(gCameraPos.xyz - P);
    }
    // ---- group culling: the group's world box, then one record per thread into the mask
    if (gi == 0u)
    {
        gsABoxMin[0] = gsABoxMin[1] = gsABoxMin[2] = 0xFFFFFFFFu;
        gsABoxMax[0] = gsABoxMax[1] = gsABoxMax[2] = 0u;
        gsAMask[0] = gsAMask[1] = 0u;
    }
    GroupMemoryBarrierWithGroupSync();
    if (geo)
    {
        InterlockedMin(gsABoxMin[0], RtAOrd(P.x)); InterlockedMin(gsABoxMin[1], RtAOrd(P.y)); InterlockedMin(gsABoxMin[2], RtAOrd(P.z));
        InterlockedMax(gsABoxMax[0], RtAOrd(P.x)); InterlockedMax(gsABoxMax[1], RtAOrd(P.y)); InterlockedMax(gsABoxMax[2], RtAOrd(P.z));
    }
    GroupMemoryBarrierWithGroupSync();
    const uint nRec  = RtAreaCount();
    const uint first = RtAreaFirst();
    if (gi < nRec && gsABoxMin[0] != 0xFFFFFFFFu)
    {
        const RtLightGpu L = Lights[first + 2u * gi], X = Lights[first + 2u * gi + 1u];
        const float3 bmin = float3(RtAOrdInv(gsABoxMin[0]), RtAOrdInv(gsABoxMin[1]), RtAOrdInv(gsABoxMin[2]));
        const float3 bmax = float3(RtAOrdInv(gsABoxMax[0]), RtAOrdInv(gsABoxMax[1]), RtAOrdInv(gsABoxMax[2]));
        if ((L.typeFlags & RT_LIGHTF_AREA_DIRECT) != 0u && (X.typeFlags & RT_LIGHTF_AREA_EXT) != 0u && saturate(L.cosOuter) > 0.0 &&
            RtAreaReaches(L, X, 0.5 * (bmin + bmax), length(0.5 * (bmax - bmin))))
            InterlockedOr(gsAMask[gi >> 5], 1u << (gi & 31u));
    }
    GroupMemoryBarrierWithGroupSync();

    // ---- per pixel: sum(w B); the strongest K panels exactly, one weighted pick among the rest
    // statistics packed two per register (1.4: RGA gfx1201 CSTraceArea 97 -> 96 VGPRs; the counts are the same):
    // stA = rows | pixel << 16, stB = rays | blocked << 16 (at most 5 rays and 48 records per pixel)
    uint stA = 0u, stB = 0u;
    float3 sumB = 0.0;
    float  sumL = 0.0, fRaw = -1.0, uRaw = 0.0;
    uint   dom = RT_AREA_NONE;
    const bool sampleHere = !RtAreaCheckerboard() || (((gid.x ^ gid.y) & 1u) == (gPass.z & RT_DPASS_PARITY));
    if (geo)
    {
        const float4 g0 = InGBuffer0[px], g1 = InGBuffer1[px];
        const float3 albedo = gamma ? RtLinearToSrgb(g0.rgb) : g0.rgb;   // the values the game's pass multiplies
        const float  F0     = gamma ? RtLinearToSrgb(g1.rgb).r : g1.r;
        const float3 V = normalize(gCameraPos.xyz - P);
        const uint K = RtAreaExact();
        uint  rng = RtRngInit(px, 21u);
        uint  e[4] = { RT_AREA_NONE, RT_AREA_NONE, RT_AREA_NONE, RT_AREA_NONE };
        float el[4] = { 0.0, 0.0, 0.0, 0.0 }, ef[4] = { 0.0, 0.0, 0.0, 0.0 };
        uint  pick = RT_AREA_NONE;
        float pickF = 0.0, rSum = 0.0, domL = 0.0;
        [loop] for (uint word = 0u; word < 2u; ++word)
        {
            uint m = gsAMask[word];
            [loop] while (m != 0u)
            {
                const uint i = word * 32u + firstbitlow(m);
                m &= m - 1u;
                const RtLightGpu L = Lights[first + 2u * i], X = Lights[first + 2u * i + 1u];
                const RtAreaPanel pn = RtAreaPanelOf(L);
                const float mask = RtAreaMask(L, X, pn, P);
                if (!(mask > 0.0)) continue;
                float ff;
                const float3 B = saturate(L.cosOuter) * RtAreaGameTerm(L, X, pn, mask, P, n, V, albedo, F0, g1.a, ff);
                const float  l = RtLampLum(B);
                if (!(l > 1.0e-6) || !all(isfinite(B))) continue;
                stA += 1u;
                sumB += B; sumL += l;
                if (l > domL) { domL = l; dom = i; }
                // insert into the sorted top K; what drops out (or never got in) goes into the weighted reservoir
                uint c = i; float cl = l, cf = ff;
                [unroll] for (uint k = 0u; k < 4u; ++k)
                {
                    if (k < K && cl > el[k])
                    {
                        const uint t = e[k]; const float tl = el[k], tf = ef[k];
                        e[k] = c; el[k] = cl; ef[k] = cf; c = t; cl = tl; cf = tf;
                    }
                }
                if (c != RT_AREA_NONE && cl > 0.0) { rSum += cl; if (RtRand(rng) * rSum < cl) { pick = c; pickF = cf; } }
            }
        }
        if (sumL > 0.0) stA += 0x10000u;
        if (sumL > 0.0 && sampleHere)
        {
            const float3 origin = RtRayOrigin(P, n, length(vp));
            const uint seed = RtRngInit(px, 22u);
            uint stNo = 0u;
            float s = 0.0, u = 0.0;
            [loop] for (uint k = 0u; k < 5u; ++k)
            {
                const uint  i  = k < 4u ? e[k] : pick;
                const float li = k < 4u ? el[k] : rSum;
                const float fi = k < 4u ? ef[k] : pickF;
                if (i == RT_AREA_NONE || !(li > 0.0)) continue;
                const RtLightGpu L = Lights[first + 2u * i];
                const RtAreaPanel pn = RtAreaPanelOf(L);
                const float3 s0 = pn.c - pn.T * pn.ha - pn.Bv * pn.hb;
                float S;
                const float3 q = RtAreaSampleRect(origin, s0, pn.T * (2.0 * pn.ha), pn.Bv * (2.0 * pn.hb), RtAreaR2(px, L.cookie, gSize.w), S);
                const float3 toL = q - origin;
                const float  dist = length(toL);
                if (!(dist > 1.0e-4)) continue;
                const float3 dir = toL / dist;
                const float  cw = dot(n, dir);
                if (!(cw > 0.0)) continue;                                // below the surface: no light from this point
                const float  c = min(cw * S / (RT_AREA_PI * max(fi, 1.0e-6)), 8.0);   // cosine weight / its mean over the panel
                const float  endBias = L.cosInner > 0.0 ? L.cosInner : RT_AREA_END_BIAS;
                bool blocked = false;
                if (dist > gSun.z + endBias)
                {
                    RayDesc ray;
                    ray.Origin = origin; ray.Direction = dir; ray.TMin = gSun.z; ray.TMax = dist - endBias;
                    blocked = RtTraceBlocked(ray, RT_RAY_LAMP, seed, stNo);
                    stB += blocked ? 0x10001u : 1u;
                }
                const float a = li * c;
                u += a;
                s += blocked ? a : 0.0;
            }
            if (u > 0.0) { uRaw = u / sumL; fRaw = saturate(s / u); }
        }
    }
    if (inside)
    {
        AreaSumB[px] = float4(sumB, fRaw);
        AreaFilt[px] = fRaw >= 0.0 ? uRaw : -1.0;                     // this frame's u for CSAreaTemporal (scratch rows 0..H-1)
        const uint id16 = dom != RT_AREA_NONE ? RtAreaIdHash(Lights[first + 2u * dom].cookie) : 0u;
        AreaId[uint2(px.x, px.y + cur)] = sumL > 0.0 ? (id16 | (f32tof16(sumL) << 16)) : 0u;
    }
    if (RtStatsOn())
    {
        const uint R = RT_STATS_REGION_DIRECT;
        RtStatAdd(R, gid, RT_STAT_AREA_PX, stA >> 16);
        RtStatAdd(R, gid, RT_STAT_AREA_ROWS, stA & 0xFFFFu);
        RtStatAdd(R, gid, RT_STAT_AREA_RAYS, stB & 0xFFFFu);
        RtStatAdd(R, gid, RT_STAT_AREA_BLOCK, stB >> 16);
    }
}

// ---- CSAreaTemporal --------------------------------------------------------------------------------------------------
void RtAreaTemporal(uint2 px, uint2 gid, uint gi)
{
    const uint H    = gSize.y;
    const uint cur  = (gPass.z & RT_DPASS_PARITY) != 0u ? H : 0u;
    const uint prev = H - cur;
    // this frame's raw f around the group (8x8 + 2 on each side) for the history clamp
    const int2 org = int2(gid) * 8 - 2;
    [unroll] for (uint k = 0u; k < 3u; ++k)
    {
        const uint t = gi + k * 64u;
        if (t < 144u)
        {
            const int2 q = org + int2(t % 12u, t / 12u);
            gsAF[t] = (all(q >= 0) && all(q < (int2)gSize.xy)) ? AreaSumB[uint2(q)].a : -1.0;
        }
    }
    GroupMemoryBarrierWithGroupSync();
    if (any(px >= RtSize())) return;

    const float dd = InDepth[px];
    const uint  idc = AreaId[uint2(px.x, px.y + cur)];
    const float absZ = RtIsSky(dd) ? 0.0 : abs(RtViewPos(px, dd).z);
    if (idc == 0u) { AreaHist[uint2(px.x, px.y + cur)] = float4(0.0, 0.0, 0.0, absZ); return; }   // no panel light here
    const float sumL = f16tof32(idc >> 16);
    const float3 P = RtWorldPos(RtViewPos(px, dd));
    float Sp = 0.0, Up = 0.0, np = 0.0;
    if ((gPass.z & RT_DPASS_HISTORY) != 0u)
    {
        const float4 prevC = mul(gPrevWorldToClip, float4(P, 1.0));
        if (prevC.w > 1.0e-5)
        {
            const float2 prevUv = RtNdcToUv(prevC.xy / prevC.w);
            const float2 curUv  = RtProjectUv(gWorldToClip, P);
            const float2 pp = (float2(px) + 0.5) + (prevUv - curUv) * float2(gSize.xy) - 0.5;
            const float zPrev = abs(mul(gPrevWorldToView, float4(P, 1.0)).z);
            const int2  b  = (int2)floor(pp);
            const float2 fr = pp - float2(b);
            float ws = 0.0, ss = 0.0, us = 0.0, ns = 0.0;
            [unroll] for (uint k = 0u; k < 4u; ++k)
            {
                const int2 q = b + int2(k & 1u, k >> 1);
                if (any(q < 0) || any(q >= (int2)gSize.xy)) continue;
                const uint2 qh = uint2(q.x, (uint)q.y + prev);
                const uint  idp = AreaId[qh];
                if ((idp & 0xFFFFu) != (idc & 0xFFFFu)) continue;                      // the dominant panel changed
                const float4 h = AreaHist[qh];
                if (!(h.b > 0.0)) continue;
                if (abs(h.a - zPrev) > 0.02 * zPrev + 0.05) continue;                  // another surface
                const float lp = f16tof32(idp >> 16);
                if (max(lp, sumL) > 4.0 * min(lp, sumL)) continue;                     // the light here changed a lot
                const float wb = ((k & 1u) != 0u ? fr.x : 1.0 - fr.x) * ((k >> 1) != 0u ? fr.y : 1.0 - fr.y);
                ws += wb; ss += wb * h.r; us += wb * h.g; ns += wb * h.b;
            }
            if (ws > 0.05) { Sp = ss / ws; Up = us / ws; np = ns / ws; }
        }
    }
    const bool dropped = !(np > 0.0);
    const float fRaw = AreaSumB[px].a;
    const float uRaw = AreaFilt[px];
    const bool  traced = fRaw >= 0.0 && uRaw > 0.0;
    // The history's f within this frame's neighbourhood of raw f (pixels that traced this frame only). Only a pixel that
    // traced this frame is clamped: in a checkerboard frame the window of a skipped group holds only the border samples of
    // its neighbours, which would pull its history toward their single-frame noise. A history the clamp moved is stale
    // there (a moving occluder): it is shortened so this frame's samples take over within a few frames.
    if (!dropped && Up > 0.0 && traced)
    {
        const int2 lc = int2(px) - org;
        float mn = 2.0, mx = -1.0;
        uint cnt = 0u;
        [unroll] for (int dy = -2; dy <= 2; ++dy)
            [unroll] for (int dx = -2; dx <= 2; ++dx)
            {
                const float v = gsAF[(uint)((lc.y + dy) * 12 + lc.x + dx)];
                if (v >= 0.0) { mn = min(mn, v); mx = max(mx, v); cnt += 1u; }
            }
        if (cnt >= 3u)
        {
            const float fh = Sp / Up;
            const float fc = clamp(fh, mn - RT_AREA_CLAMP, mx + RT_AREA_CLAMP);
            if (fc != fh) { Sp = max(fc, 0.0) * Up; np = min(np, RT_AREA_CLAMP_HIST); }
        }
    }
    float S = Sp, U = Up, nn = np;
    if (traced)
    {
        const float nh = min(np, RtAreaHistCap() - 1.0);
        const float a = 1.0 / (nh + 1.0);
        S = lerp(Sp, fRaw * uRaw, a);
        U = lerp(Up, uRaw, a);
        nn = nh + 1.0;
    }
    AreaHist[uint2(px.x, px.y + cur)] = float4(S, U, nn, absZ);
    if (RtStatsOn()) RtStatAdd(RT_STATS_REGION_DIRECT, gid, RT_STAT_AREA_DROP, dropped ? 1u : 0u);
}

// ---- CSAreaFilterA / CSAreaFilterB -----------------------------------------------------------------------------------
// The variance of f expected from n frames of 1-sample estimates (Bernoulli-like, 0.25 for the first frames), as
// direct_filter.hlsl RtDirectFVar.
float RtAreaFVar(float f, float n)
{
    n = max(n, 1.0);
    const float a = 1.0 / n;
    return max((n < 4.0 ? 0.25 : f * (1.0 - f)) * a / (2.0 - a), 1.0e-4);
}
void RtAreaAtrous(uint2 px, uint2 gid, uint gi, const bool last)
{
    const uint H   = gSize.y;
    const uint cur = (gPass.z & RT_DPASS_PARITY) != 0u ? H : 0u;
    const uint tile = last ? 16u : 12u;
    const int2 org = int2(gid) * 8 - (last ? 4 : 2);
    [unroll] for (uint k = 0u; k < 4u; ++k)
    {
        const uint t = gi + k * 64u;
        if (!last && t >= 144u) break;                                // pass A: 3 rounds of 64 cover its 144 texels
        const int2 q = org + int2(t % tile, t / tile);
        float fv = -1.0, z = 0.0;
        float3 nq = 0.0;
        if (all(q >= 0) && all(q < (int2)gSize.xy) && AreaId[uint2(q.x, (uint)q.y + cur)] != 0u)
        {
            const float4 h = AreaHist[uint2(q.x, (uint)q.y + cur)];
            fv = last ? AreaFilt[uint2(q)] : (h.b > 0.0 && h.g > 0.0 ? saturate(h.r / h.g) : -1.0);
            z  = h.a;
            nq = InGBuffer2[uint2(q)].xyz * 2.0 - 1.0;
            nq = dot(nq, nq) > 1.0e-6 ? normalize(nq) : float3(0.0, 1.0, 0.0);
        }
        if (last) { gsAF[t] = fv; gsAZ[t] = z; gsANx[t] = nq.x; gsANy[t] = nq.y; gsANz[t] = nq.z; }
        else      { gsAFa[t] = fv; gsAZa[t] = z; gsANxa[t] = nq.x; gsANya[t] = nq.y; gsANza[t] = nq.z; }
    }
    GroupMemoryBarrierWithGroupSync();
    if (any(px >= RtSize())) return;

    const uint2 oF = last ? uint2(px.x, px.y + H) : px;               // where this pass writes f
    if (AreaId[uint2(px.x, px.y + cur)] == 0u) { AreaFilt[oF] = last ? 0.0 : -1.0; return; }
    const float4 hc = AreaHist[uint2(px.x, px.y + cur)];
    if (hc.b >= 4.0 && (hc.r <= 0.0 || hc.r >= hc.g))                  // converged fully lit / fully shadowed: kept as is
    {
        AreaFilt[oF] = hc.r <= 0.0 ? 0.0 : 1.0;
        return;
    }
    const int  step = last ? 2 : 1;
    const int2 lc   = int2(px) - org;
    const uint ic   = (uint)(lc.y * (int)tile + lc.x);
    const float fC  = RtAfF(ic, last);
    const bool  haveC = fC >= 0.0;
    const float isig = haveC ? 1.0 / (3.0 * sqrt(RtAreaFVar(fC, hc.b) * (last ? 0.5 : 1.0))) : 0.0;
    const float  dC  = InDepth[px];
    const float3 v0  = RtViewPos(px, dC);
    const float  iz  = 1.0 / max(abs(v0.z), 1.0e-6);
    const float3 r0  = v0 * iz;
    const float3 rdx = RtViewPos(px + uint2(1, 0), dC) * iz - r0;
    const float3 rdy = RtViewPos(px + uint2(0, 1), dC) * iz - r0;
    const float  zC  = RtAfZ(ic, last);
    const float3 nC  = RtAfN(ic, last);
    const float3 nV  = mul((float3x3)gWorldToView, nC);
    const float  ipl = 1.0 / (0.03 + 0.01 * zC);
    const float  kw[5] = { 1.0 / 16.0, 1.0 / 4.0, 3.0 / 8.0, 1.0 / 4.0, 1.0 / 16.0 };
    float ws = 0.0, fs = 0.0;
    [unroll] for (int dy = -2; dy <= 2; ++dy)
    {
        [unroll] for (int dx = -2; dx <= 2; ++dx)
        {
            const int2 l = lc + int2(dx, dy) * step;
            const uint i = (uint)(l.y * (int)tile + l.x);
            const float fq = RtAfF(i, last);
            if (!(fq >= 0.0)) continue;
            float w = kw[dx + 2] * kw[dy + 2];
            if (dx != 0 || dy != 0)
            {
                const float nd = saturate(dot(nC, RtAfN(i, last)));
                const float nd2 = nd * nd, nd4 = nd2 * nd2, nd8 = nd4 * nd4, nd16 = nd8 * nd8;
                const float3 vq = (r0 + float(dx * step) * rdx + float(dy * step) * rdy) * RtAfZ(i, last);
                const float3 vc = r0 * zC;
                w *= nd16 * nd16 * exp(-(abs(dot(nV, vq - vc)) * ipl + abs(fq - fC) * isig));
            }
            ws += w; fs += w * fq;
        }
    }
    const float f = ws > 1.0e-6 ? fs / ws : -1.0;
    AreaFilt[oF] = last ? (f >= 0.0 ? f : -1.0) : f;                  // last pass: -1 = no value at all (nothing subtracted)
}

// ---- CSAreaApply (list D) --------------------------------------------------------------------------------------------
void RtAreaApply(uint2 px)
{
    if (any(px >= RtSize())) return;
    const uint   view = gMode.y;
    const float4 sb   = AreaSumB[px];
    const float  fRaw = AreaFilt[uint2(px.x, px.y + gSize.y)];
    const float  f    = saturate(fRaw);
    const float3 deficit = f * max(sb.rgb, 0.0);
    if (view == RT_DEBUG_AREA_DEFICIT) { ColorRW[px] = float4(deficit * 4.0, 1.0); return; }
    if (view == RT_DEBUG_AREA_B)       { ColorRW[px] = float4(max(sb.rgb, 0.0), 1.0); return; }
    if (view == RT_DEBUG_AREA_F)       { ColorRW[px] = float4(any(sb.rgb > 0.0) && fRaw < 0.0 ? float3(1.0, 0.0, 0.0) : f.xxx, 1.0); return; }
    if (!any(deficit > 0.0)) return;                                  // lit (or no panel light): the colour is not touched
    float4 c = ColorRW[px];
    c.rgb = max(c.rgb - deficit, 0.0);                                // never negative (negative lights can leave less than the deficit)
    ColorRW[px] = c;
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceArea(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gi : SV_GroupIndex) { RtTraceArea(id.xy, gid.xy, gi); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSAreaTemporal(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gi : SV_GroupIndex) { RtAreaTemporal(id.xy, gid.xy, gi); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSAreaFilterA(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gi : SV_GroupIndex) { RtAreaAtrous(id.xy, gid.xy, gi, false); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSAreaFilterB(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gi : SV_GroupIndex) { RtAreaAtrous(id.xy, gid.xy, gi, true); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSAreaApply(uint3 id : SV_DispatchThreadID) { RtAreaApply(id.xy); }
