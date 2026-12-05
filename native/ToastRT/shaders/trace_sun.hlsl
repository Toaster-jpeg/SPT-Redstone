// trace_sun.hlsl - sun (dominant light) shadow ray per pixel -> the denoiser's "dominant light visibility" input.
// @entry CSTraceSun
// @entry CSSunFoliage   (foliage transmission: back-facing foliage rays; optional kernel, list A after the sun apply)
//
// Dispatch W x H (8x8 groups), list A after CSPrepare. One closest-hit ray per pixel towards a point uniformly sampled in
// the sun's cone (angular radius gSunDir.w = the value native passes to RR as angularRadius). Output SunNoisyOut (R16_FLOAT):
//   blocker hit distance in metres (RR estimates the penumbra from it), RT_FP16_MAX = lit (miss, sky, light off),
//   0 = surface faces away from the sun (N.L <= 0: fully shadowed); 1.5.1: foliage back faces RT_FP16_MAX (see CSTraceSun).
// White noise per pixel/frame (RtRngInit stream 1), no reuse across pixels or frames (RR expects uncorrelated samples).
// Reads only the raw inputs (InDepth, InGBuffer2), so it does not depend on CSPrepare's guides.
// Ray statistics go to u10 (Bindings.hlsli RT_STAT_SUN_*), one atomic per counter per wave.
// Scope view only (RT_CF_VIEW_SCOPE with RT_CF_CHECKERBOARD, both set by native): checkerboard sun. Dispatch ((W + 1) / 2) x H;
// each thread traces RtCheckerPixel(id) and writes at the packed position id (RR's half-width checkerboard layout, context SB
// created with the checkerboard flag). The main view never has both bits, so its path is unchanged.
#include "Bindings.hlsli"
#include "Rays.hlsli"      // the only TraceRayInline
#include "Lights.hlsli"    // lamps + indoor factor
#include "Dynamic.hlsli"   // first-person motion fix

#define RT_STREAM_SUN_NONOPAQUE 7u   // seed of the stochastic non-opaque test
#include "SunRelight.hlsli"  // RtSunPbrFol (words) + MatView.hlsli RtMatClassOf

#define RT_STREAM_SUN 1u

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceSun(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID)
{
    const bool  cbSun = RtHas(RT_CF_VIEW_SCOPE) && RtHas(RT_CF_CHECKERBOARD);
    const uint2 px = cbSun ? RtCheckerPixel(id.xy) : id.xy;
    if (any(px >= RtSize())) return;

    float result = RT_FP16_MAX;                                   // lit
    uint  stSky = 0u, stEarly = 0u, stBack = 0u, stTraced = 0u, stHit = 0u, stBad = 0u, stT = 0u;
    uint  stNo = 0u;                                              // non-opaque candidates (not counted in SUN stats)
    const float deviceDepth = InDepth[px];
    const bool  sky = RtIsSky(deviceDepth);
    if (!sky && RtHas(RT_CF_SUN) && gSunColor.w > 0.0)
    {
        const float3 viewPos  = RtViewPos(px, deviceDepth);
        const float3 worldPos = RtWorldPos(viewPos);
        float3 n = InGBuffer2[px].xyz * 2.0 - 1.0;
        const float nLen2 = dot(n, n);
        n = nLen2 > 1.0e-6 ? n * rsqrt(nLen2) : normalize(gCameraPos.xyz - worldPos);   // no normal written: face the camera

        const float3 sunDir = gSunDir.xyz;
        if (dot(n, sunDir) <= 0.0)
        {
            // DENOISE (1.5.1): back-facing FOLIAGE (leaf cards, grass blades: mixed normals at pixel scale) is written lit.
            // A 0 there is not a shadow our rays found, and RR's spatial filter spread it into the neighbouring sun-facing
            // leaves (dark speckles on lit crowns in debug view 6; re-blurred every frame while running = tree flicker; the
            // SUNSTEP reset-frame dip is the same mechanism). The game's own sun term is N.L-limited there anyway, and
            // CSSunFoliage traces the leaf's sun side itself. Only with RT_EXT_SUNPBR (this frame's GBuffer1 is current:
            // the class needs F0 / smoothness); solid back faces keep 0.
            const float stc = (RtSunPbrF0() > 0.0 || RtSunPbrFol() > 0.0) ? StencilMask[px] : 0.0;   // t26 is this frame's then
            const bool fol = RtExt(RT_EXT_SUNPBR) && RtIsFoliageClass(RtMatClassOf(InGBuffer0[px], InGBuffer1[px], InGBuffer2[px].xyz, stc));
            result = fol ? RT_FP16_MAX : 0.0;                     // self-shadowed: blocker at 0 m
            stBack = 1u;
        }
        else
        {
            uint rng = RtRngInit(px, RT_STREAM_SUN);
            float2 u;
            u.x = RtRand(rng);
            u.y = RtRand(rng);

            RayDesc ray;
            ray.Origin    = RtRayOrigin(worldPos, n, length(viewPos));
            ray.Direction = RtConeSample(sunDir, gSunDir.w, u);
            ray.TMin      = gSun.z;
            ray.TMax      = gTrace.y;

            RtHit h;                                              // closest hit: RR uses the blocker distance
            const uint seed = RtRngInit(px, RT_STREAM_SUN_NONOPAQUE);
            const bool hit = RtTraceClosest(ray, RT_RAY_SUN, seed, stNo, h);
            stTraced = 1u;
            stBad = RtFiniteRay(ray) ? 0u : 1u;
            if (hit)
            {
                result = min(h.t, RT_FP16_MAX - 1.0);             // a hit never reads as "lit"
                stHit = 1u;
                stT = (uint)min(h.t + 0.5, 65535.0);
            }
        }
    }
    else
    {
        stSky = sky ? 1u : 0u;
        stEarly = sky ? 0u : 1u;
    }
    SunNoisyOut[cbSun ? id.xy : px] = result;

    if (RtStatsOn())
    {
        RtStatAdd(RT_STATS_REGION_SUN, gid.xy, RT_STAT_SUN_PIXELS, 1u);
        RtStatAdd(RT_STATS_REGION_SUN, gid.xy, RT_STAT_SUN_SKY, stSky);
        RtStatAdd(RT_STATS_REGION_SUN, gid.xy, RT_STAT_SUN_EARLY, stEarly);
        RtStatAdd(RT_STATS_REGION_SUN, gid.xy, RT_STAT_SUN_BACK, stBack);
        RtStatAdd(RT_STATS_REGION_SUN, gid.xy, RT_STAT_SUN_TRACED, stTraced);
        RtStatAdd(RT_STATS_REGION_SUN, gid.xy, RT_STAT_SUN_HIT, stHit);
        RtStatAdd(RT_STATS_REGION_SUN, gid.xy, RT_STAT_SUN_BADRAY, stBad);
        RtStatAdd(RT_STATS_REGION_SUN, gid.xy, RT_STAT_SUN_TSUM, stT);
    }
}

// ---- foliage transmission: CSSunFoliage -----------------------------------------------------------------------------------------
// Dispatch W x H in list A right after CSSunApply / CSSunApplySelect, main view, only on frames whose foliage word survived native's
// ExtTake (then t26 holds this frame's character mask and t28 will get the sun's mask). For every foliage pixel (RtMatClassOf:
// grass, SpeedTree; never characters / hands) seen from its shadow side (N turned to face the camera, N.L < 0):
//   - SunApplyOut = neutral (MULTIPLY / SELECT (0,0,0,0), REPLACE (1,1,1,1)): the blit leaves the game's own mask there. The game's
//     sun term is 0 at N.L < 0 anyway, and the mask C# copies at the end of E2 then holds the game's own canopy shadow (leaves are
//     in the game's shadow map, not in our sun rays) for the transmission.
//   - SunNoisyOut = our sun ray from the leaf's sun side (origin pushed through the leaf along -N): RT_FP16_MAX = lit, else the
//     blocker distance. RR used SunNoisy earlier in this list; the composite reads it again only for these pixels (debug view 6
//     shows them too).
#define RT_STREAM_SUN_FOL 11u

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSSunFoliage(uint3 id : SV_DispatchThreadID)
{
    const uint2 px = id.xy;
    if (any(px >= RtSize())) return;
    if (!(RtSunPbrFol() > 0.0) || !RtHas(RT_CF_SUN) || !(gSunColor.w > 0.0)) return;
    const float4 gb0 = InGBuffer0[px];
    if (gb0.a > 0.0) return;                                          // grass and SpeedTree write occlusion 0: everything else leaves here
    const float4 gb1 = InGBuffer1[px];
    if (gb1.a > 0.0) return;                                          // foliage smoothness 0 (terrain, props, water: > 0)
    const float deviceDepth = InDepth[px];
    if (RtIsSky(deviceDepth)) return;
    const float3 gb2 = InGBuffer2[px].xyz;
    float3 n = gb2 * 2.0 - 1.0;
    const float l2 = dot(n, n);
    if (l2 <= 1.0e-6) return;
    n *= rsqrt(l2);
    const float3 viewPos  = RtViewPos(px, deviceDepth);
    const float3 worldPos = RtWorldPos(viewPos);
    const float3 V  = normalize(gCameraPos.xyz - worldPos);
    const float3 nf = dot(n, V) < 0.0 ? -n : n;                       // the side the camera sees
    const float3 L  = gSunDir.xyz;
    if (dot(nf, L) >= 0.0) return;                                    // lit side: the game's own sun term
    const uint cls = RtMatClassOf(gb0, gb1, gb2, StencilMask[px]);
    if (cls != RT_MATC_TREE && cls != RT_MATC_GRASS) return;
    SunApplyOut[px] = (gKnobs.z & RT_SUNAPPLY_MODE_MASK) == RT_SUNAPPLY_REPLACE ? float4(1.0, 1.0, 1.0, 1.0) : float4(0.0, 0.0, 0.0, 0.0);
    uint rng = RtRngInit(px, RT_STREAM_SUN_FOL);
    float2 u;
    u.x = RtRand(rng);
    u.y = RtRand(rng);
    RayDesc ray;
    ray.Origin    = RtRayOrigin(worldPos, -nf, length(viewPos));      // through the leaf to its sun side
    ray.Direction = RtConeSample(L, gSunDir.w, u);
    ray.TMin      = gSun.z;
    ray.TMax      = gTrace.y;
    RtHit h;
    uint stNo = 0u;
    const bool hit = RtTraceClosest(ray, RT_RAY_SUN, RtRngInit(px, RT_STREAM_SUN_NONOPAQUE), stNo, h);
    SunNoisyOut[px] = hit ? min(h.t, RT_FP16_MAX - 1.0) : RT_FP16_MAX;
}
// ---- end foliage transmission
