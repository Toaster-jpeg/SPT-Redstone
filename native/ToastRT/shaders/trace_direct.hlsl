// trace_direct.hlsl - ray-traced shadows of the game's own direct lights (list B, W x H, only on frames with direct-shadow rows).
// The game keeps drawing every light; this pass computes what its light pass added in the shadow and writes that deficit
// (u14), which CSCompositeDirect subtracts from the colour at AfterLighting. Two tiers (Lights.hlsli, "direct-light shadows"):
//   exact rows (RT_LIGHTF_DIRECT, gReserved0.w <= 16): one ray per light and pixel, deficit = sum w (1 - V) B (RtDirectDeficit);
//   stochastic rows (RT_LIGHTF_DIRECT_MANY, gLights.w bits 8..15 <= 64): a few rays per pixel give a shadow fraction f, which is
//   accumulated over frames here and filtered by direct_filter.hlsl; the filter adds saturate(f) x sum(w B) to the deficit.
// CSTraceDirect compiles the stochastic code away (frames with exact rows only); CSTraceDirectMany has both.
// Stochastic rows are culled per 8x8 group: the group's world-space box (min / max of its pixels' positions) against each
// row's range sphere and spot cone, one row per thread into a 64-bit groupshared mask; each pixel walks the mask in row order.
// Glowing surfaces (gPass.z RT_DPASS_EMIT): the exact block's RT_LIGHTF_EMIT_ADD rows add light; this pass writes their
// shadowed irradiance and the per-pixel cap into u27 (Lights.hlsli RtGlowAt), the composite adds it.
// Contract: shaders/Bindings.hlsli (u14..u18, u27, t22, gPass.z RT_DPASS_*). Nothing global is added here.
// @entry CSTraceDirect
// @entry CSTraceDirectMany
#include "Bindings.hlsli"
#include "Rays.hlsli"      // the only TraceRayInline
#include "Lights.hlsli"    // RtGameLightTerm, RtDirectDeficit, RtDirectMany*

#define RT_DIR_NONE 0xFFFFFFFFu

groupshared uint gsBoxMin[3];
groupshared uint gsBoxMax[3];
groupshared uint gsRowMask[2];

// Float <-> uint with the same order (groupshared atomics on positions).
uint  RtOrdF(float f)   { const uint u = asuint(f); return (u & 0x80000000u) != 0u ? ~u : (u | 0x80000000u); }
float RtOrdFInv(uint u) { return asfloat((u & 0x80000000u) != 0u ? (u & 0x7FFFFFFFu) : ~u); }

// Can the light reach any point of the box? Range sphere vs box, and for spots the cone vs the box's bounding sphere.
bool RtDirectRowReachesBox(RtLightGpu L, float3 bmin, float3 bmax)
{
    const float3 d = clamp(L.pos, bmin, bmax) - L.pos;
    if (dot(d, d) > L.range * L.range) return false;
    if ((L.typeFlags & 0xFFu) == RT_LIGHT_SPOT)
    {
        const float3 c  = 0.5 * (bmin + bmax);
        const float  r  = length(0.5 * (bmax - bmin));
        const float3 v  = c - L.pos;
        const float  vl = dot(v, L.dir);
        if (vl < -r) return false;                                      // behind the spot
        const float co = clamp(L.cosOuter, -1.0, 1.0);
        const float si = sqrt(max(1.0 - co * co, 0.0));
        const float ax = sqrt(max(dot(v, v) - vl * vl, 0.0));           // distance from the axis
        if (co * ax - vl * si > r) return false;                       // outside the cone
    }
    return true;
}

// One shadow ray from origin to light L (a random point on its emitter sphere when sizeA > 0), as RtDirectDeficit does.
bool RtDirectRayBlocked(RtLightGpu L, float3 origin, inout uint rng, uint seed, inout uint stNo, out bool traced)
{
    float2 u; u.x = RtRand(rng); u.y = RtRand(rng);
    const float3 target = L.sizeA > 0.0 ? RtLampPoint(L, u) : L.pos;
    const float3 toL = target - origin;
    const float  dist = length(toL);
    const float  endBias = L.boxX > 0.0 ? L.boxX : max(gLamp.y, 0.02);
    traced = false;
    if (!(dist > gSun.z + endBias)) return false;
    RayDesc ray;
    ray.Origin    = origin;
    ray.Direction = toL / dist;
    ray.TMin      = gSun.z;
    ray.TMax      = dist - endBias;
    traced = true;
    return RtTraceBlockedMask(ray, RT_RAY_LAMP, RtDirectRowMask(L.typeFlags), seed, stNo);   // SKIP_LOCAL rows: not shadowed by the player's own gun / body
}

// Debug view 33: the emission rays see at the surface of this pixel (a primary ray from the camera, the hit material's row).
float3 RtEmissionSeen(uint2 px, float3 P)
{
    const float3 toP = P - gCameraPos.xyz;
    const float  dist = length(toP);
    if (!(dist > 1.0e-3)) return 0.0;
    RayDesc ray;
    ray.Origin    = gCameraPos.xyz;
    ray.Direction = toP / dist;
    ray.TMin      = 0.0;
    ray.TMax      = dist * 1.01 + 0.05;
    const uint seed = RtRngInit(px, 16u);
    uint stNo = 0u;
    RtHit h;
    if (!RtTraceClosest(ray, RT_RAY_GI, seed, stNo, h)) return 0.0;
    const RtInstanceRecord inst = Instances[h.inst];
    return max(MaterialEmission[inst.materialBase + h.geom].rgb, 0.0);
}

void RtTraceDirect(uint2 px, uint2 gid, uint gi, const bool many)
{
    const bool  inside = all(px < RtSize());
    const float dd     = inside ? InDepth[px] : 0.0;
    const bool  geo    = inside && !RtIsSky(dd);
    const bool  gamma  = RtHas(RT_CF_GAMMA_FRAME);
    float3 vp = 0.0, P = 0.0, n = float3(0.0, 1.0, 0.0);
    if (geo)
    {
        vp = RtViewPos(px, dd);
        P  = RtWorldPos(vp);
        n  = InGBuffer2[px].xyz * 2.0 - 1.0;
        const float nl2 = dot(n, n);
        n = nl2 > 1.0e-6 ? n * rsqrt(nl2) : normalize(gCameraPos.xyz - P);
    }
    uint stExRays = 0u, stExBlock = 0u;
    // glowing surfaces (frames with glow rows, RT_DPASS_EMIT): the light they add, for the composite (u27); debug view 33
    // instead writes the emission the rays see at this pixel's surface.
    // 1.4: before the deficit, not after it: the glow loop then runs with nothing of the deficit live
    // (RGA gfx1201: CSTraceDirect 97 -> 86 VGPRs = 12 -> 16 waves). Own random streams (15 / 16 vs 11 / 12), separate outputs:
    // bit-identical.
    if ((gPass.z & RT_DPASS_EMIT) != 0u && inside)
    {
        float4 glow = 0.0;
        if (geo && gMode.y == RT_DEBUG_EMISSION) glow = float4(RtEmissionSeen(px, P), 0.0);
        else if (geo) glow = RtGlowAt(P, n, length(vp), gamma, px, stExRays);
        EmitAdd[px] = glow;
    }
    float3 deficit = 0.0;
    if (geo) deficit = RtDirectDeficit(px, P, n, length(vp), gamma, stExRays, stExBlock);
    if (inside) DirectDeficit[px] = float4(deficit, 0.0);              // the filter adds the stochastic part

    uint stManyPx = 0u, stRows = 0u, stManyRays = 0u, stManyBlock = 0u, stDrop = 0u;
    if (many)
    {
        // ---- group culling: the group's world box, then one row per thread into the mask --------------------------------
        if (gi == 0u)
        {
            gsBoxMin[0] = gsBoxMin[1] = gsBoxMin[2] = 0xFFFFFFFFu;
            gsBoxMax[0] = gsBoxMax[1] = gsBoxMax[2] = 0u;
            gsRowMask[0] = gsRowMask[1] = 0u;
        }
        GroupMemoryBarrierWithGroupSync();
        if (geo)
        {
            InterlockedMin(gsBoxMin[0], RtOrdF(P.x)); InterlockedMin(gsBoxMin[1], RtOrdF(P.y)); InterlockedMin(gsBoxMin[2], RtOrdF(P.z));
            InterlockedMax(gsBoxMax[0], RtOrdF(P.x)); InterlockedMax(gsBoxMax[1], RtOrdF(P.y)); InterlockedMax(gsBoxMax[2], RtOrdF(P.z));
        }
        GroupMemoryBarrierWithGroupSync();
        const uint nMany = RtDirectManyCount();
        const uint first = RtDirectManyFirst();
        if (gi < nMany && gsBoxMin[0] != 0xFFFFFFFFu)
        {
            const RtLightGpu L = Lights[first + gi];
            const float3 bmin = float3(RtOrdFInv(gsBoxMin[0]), RtOrdFInv(gsBoxMin[1]), RtOrdFInv(gsBoxMin[2]));
            const float3 bmax = float3(RtOrdFInv(gsBoxMax[0]), RtOrdFInv(gsBoxMax[1]), RtOrdFInv(gsBoxMax[2]));
            if ((L.typeFlags & RT_LIGHTF_DIRECT_MANY) != 0u && saturate(L.boxY) > 0.0 && RtDirectRowReachesBox(L, bmin, bmax))
                InterlockedOr(gsRowMask[gi >> 5], 1u << (gi & 31u));
        }
        GroupMemoryBarrierWithGroupSync();

        // ---- per pixel: sum(w B), the top (rays - 1) lights exact, one weighted pick among the rest ------------------------
        float3 sumB = 0.0;
        float  sumL = 0.0, f = 0.0;
        uint   dom = RT_DIR_NONE;
        // Checkerboard option: only half the 8x8 groups trace this frame (alternating); the others keep their history. Whole
        // groups, not pixels: a wave with half its lanes tracing would still wait for its slowest ray.
        const bool sampleHere = !RtDirectManyCheckerboard() || (((gid.x ^ gid.y) & 1u) == (gPass.z & RT_DPASS_PARITY));
        if (geo)
        {
            const float4 g0 = InGBuffer0[px], g1 = InGBuffer1[px];
            const float3 albedo = gamma ? RtLinearToSrgb(g0.rgb) : g0.rgb;
            const float3 spec   = gamma ? RtLinearToSrgb(g1.rgb) : g1.rgb;
            const float3 V = normalize(gCameraPos.xyz - P);
            const uint K = RtDirectManyRays() - 1u;                     // lights traced exactly (0..2)
            uint  rng = RtRngInit(px, 13u);
            uint  e0 = RT_DIR_NONE, e1 = RT_DIR_NONE, pick = RT_DIR_NONE;
            float l0 = 0.0, l1 = 0.0, rSum = 0.0, domL = 0.0;
            [loop] for (uint word = 0u; word < 2u; ++word)
            {
                uint m = gsRowMask[word];
                [loop] while (m != 0u)
                {
                    const uint i = word * 32u + firstbitlow(m);
                    m &= m - 1u;
                    const RtLightGpu L = Lights[first + i];
                    const float3 B = saturate(L.boxY) * RtGameLightTerm(L, P, n, V, albedo, spec, g1.a);
                    const float  l = RtLampLum(B);
                    if (!(l > 1.0e-6)) continue;
                    stRows += 1u;
                    sumB += B; sumL += l;
                    if (l > domL) { domL = l; dom = i; }
                    // insert into the sorted top K; what drops out (or never got in) goes into the weighted reservoir
                    uint  c = i;
                    float cl = l;
                    if (K >= 1u && cl > l0) { const uint t = e0; const float tl = l0; e0 = c; l0 = cl; c = t; cl = tl; }
                    if (K >= 2u && cl > l1) { const uint t = e1; const float tl = l1; e1 = c; l1 = cl; c = t; cl = tl; }
                    if (c != RT_DIR_NONE && cl > 0.0) { rSum += cl; if (RtRand(rng) * rSum < cl) pick = c; }
                }
            }
            if (sumL > 0.0) stManyPx = 1u;
            if (sumL > 0.0 && sampleHere)
            {
                const float3 origin = RtRayOrigin(P, n, length(vp));
                const uint seed = RtRngInit(px, 14u);
                uint stNo = 0u;
                float blockedL = 0.0;
                bool traced;
                if (e0 != RT_DIR_NONE)
                {
                    const bool bl = RtDirectRayBlocked(Lights[first + e0], origin, rng, seed, stNo, traced);
                    stManyRays += traced ? 1u : 0u; if (bl) { stManyBlock += 1u; blockedL += l0; }
                }
                if (e1 != RT_DIR_NONE)
                {
                    const bool bl = RtDirectRayBlocked(Lights[first + e1], origin, rng, seed, stNo, traced);
                    stManyRays += traced ? 1u : 0u; if (bl) { stManyBlock += 1u; blockedL += l1; }
                }
                if (pick != RT_DIR_NONE)
                {
                    const bool bl = RtDirectRayBlocked(Lights[first + pick], origin, rng, seed, stNo, traced);
                    stManyRays += traced ? 1u : 0u; if (bl) { stManyBlock += 1u; blockedL += rSum; }
                }
                f = saturate(blockedL / sumL);
            }
        }

        // ---- temporal accumulation (bilinear reprojection by the camera motion, history dropped per pixel) ----------------
        if (inside)
        {
            const uint  H    = gSize.y;
            const uint  cur  = (gPass.z & RT_DPASS_PARITY) != 0u ? H : 0u;
            const uint  prev = H - cur;
            const float absZ = abs(vp.z);
            const uint  id16 = dom != RT_DIR_NONE ? RtDirectIdHash(Lights[first + dom].cookie) : 0u;
            float fPrev = 0.0, nPrev = 0.0;
            if ((gPass.z & RT_DPASS_HISTORY) != 0u && sumL > 0.0)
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
                    float ws = 0.0, fs = 0.0, ns = 0.0;
                    [unroll] for (uint k = 0u; k < 4u; ++k)
                    {
                        const int2 q = b + int2(k & 1u, k >> 1);
                        if (any(q < 0) || any(q >= (int2)gSize.xy)) continue;
                        const uint2 qh = uint2(q.x, (uint)q.y + prev);
                        const float4 h = DirectHist[qh];
                        if (!(h.g > 0.0) || DirectId[qh] != id16) continue;                 // the dominant light changed
                        if (abs(h.a - zPrev) > 0.02 * zPrev + 0.05) continue;               // another surface
                        if (max(h.b, sumL) > 4.0 * min(h.b, sumL)) continue;                // the light here changed a lot
                        const float wb = ((k & 1u) != 0u ? fr.x : 1.0 - fr.x) * ((k >> 1) != 0u ? fr.y : 1.0 - fr.y);
                        ws += wb; fs += wb * h.r; ns += wb * h.g;
                    }
                    if (ws > 0.05) { fPrev = fs / ws; nPrev = ns / ws; }
                }
            }
            if (sumL > 0.0 && !(nPrev > 0.0)) stDrop = 1u;
            // a pixel that traced adds its sample; one that skipped (checkerboard) keeps its history, or has none yet
            // (count 0: the filter fills it from its neighbours)
            const float nh = sampleHere ? min(nPrev, RtDirectManyHistCap() - 1.0) : nPrev;
            const float fT = sampleHere ? lerp(fPrev, f, 1.0 / (nh + 1.0)) : fPrev;
            const uint2 ph = uint2(px.x, px.y + cur);
            DirectHist[ph] = sumL > 0.0 ? float4(fT, sampleHere ? nh + 1.0 : nh, sumL, absZ) : float4(0.0, 0.0, 0.0, absZ);
            DirectId[ph]   = sumL > 0.0 ? id16 : 0u;
            DirectSumB[px] = float4(sumB, sampleHere ? f : fT);
        }
    }

    if (RtStatsOn())
    {
        const uint R = RT_STATS_REGION_DIRECT;
        RtStatAdd(R, gid, RT_STAT_DIR_PIXELS, geo ? 1u : 0u);
        RtStatAdd(R, gid, RT_STAT_DIR_EX_RAYS, stExRays);
        RtStatAdd(R, gid, RT_STAT_DIR_EX_BLOCK, stExBlock);
        if (many)
        {
            RtStatAdd(R, gid, RT_STAT_DIR_MANY_PX, stManyPx);
            RtStatAdd(R, gid, RT_STAT_DIR_MANY_ROWS, stRows);
            RtStatAdd(R, gid, RT_STAT_DIR_MANY_RAYS, stManyRays);
            RtStatAdd(R, gid, RT_STAT_DIR_MANY_BLOCK, stManyBlock);
            RtStatAdd(R, gid, RT_STAT_DIR_HIST_DROP, stDrop);
        }
    }
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceDirect(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gi : SV_GroupIndex) { RtTraceDirect(id.xy, gid.xy, gi, false); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceDirectMany(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gi : SV_GroupIndex) { RtTraceDirect(id.xy, gid.xy, gi, true); }
