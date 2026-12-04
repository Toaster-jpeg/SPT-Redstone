// trace_gi.hlsl - indirect diffuse (GI) and ambient occlusion rays from the G-buffer -> the denoiser's noisy GI / AO inputs.
// @entry CSTraceGi
// @entry CSTraceGiNoLamps
// @entry CSTraceGiFewLamps
// @entry CSTraceGiCap
// @entry CSTraceGiNoLampsCap
// @entry CSTraceGiFewLampsCap
// @entry CSTraceGiMb
// @entry CSTraceGiNoLampsMb
// @entry CSTraceGiFewLampsMb
// @entry CSTraceGiMbCap
// @entry CSTraceGiNoLampsMbCap
// @entry CSTraceGiFewLampsMbCap
// @entry CSTraceGiR1
// @entry CSTraceGiFewLampsR1
// @entry CSTraceGiMbR1
// @entry CSTraceGiNoLampsMbR1
// @entry CSTraceGiFewLampsMbR1
// All kernels share one templated body (TraceGiBody); native picks the variant per frame:
//   - lamps: CSTraceGiNoLamps (no lamp code at all: RT_CF_LAMPS off or gLights.x == 0), CSTraceGiFewLamps (1..8 lights:
//     exact reservoir loop, fewer registers), CSTraceGi (> 8 lights: the light grid + RIS). The lamp code's registers slow every
//     GI ray of its kernel (leaf walk included), whether lamps are in reach or not, hence separate kernels.
//   - *Mb: multi-bounce, picked when "Bounces" (gKnobs.w bits 8..11, RT_GI_BOUNCES) is 2..4: the "sky at the hit" SH term
//     of each GI ray is replaced by RtMbIndirect (the light that really reaches the hit, traced through Bounces - 1 more
//     vertices). Bounces 1 dispatches the single-bounce kernels.
//   - *R1 (1.4): one GI ray per pixel (gKnobs.x <= 1: the Low / Medium / High presets), picked by native when the PSO
//     exists. Same body with the ray loop's state (running sums, origin / normal of the next ray) compiled out: about 25
//     fewer registers through the bounce path, bit-identical output. The dedicated AO rays (gKnobs.y) are traced before the
//     GI rays in every kernel (own stream, so the order changes nothing).
//   - *Cap: frame capture. Same body, dispatched in addition after the normal kernel; it writes no GiNoisy / AoNoisy /
//     statistics, only the unclamped parts into RtCapOut (u11): slice 0 miss sky (a raw AO), 1 hit sky (a max per-ray lum
//     of L), 2 sun at hit (a rays clamped), 3 lamps (a max per-ray lamp lum). Used only while a capture records.
//
// Dispatch traceW x H (gSize.z x gSize.y, 8x8 groups), list B. Full res by default; with RT_CF_CHECKERBOARD each thread
// traces the pixel RtCheckerPixel(id) and writes at the packed position id (RR half-width checkerboard layout).
// Per traced pixel: gKnobs.x (1..4) cosine-weighted rays from the G-buffer surface, white noise (RtRngInit, own stream per
// ray kind), no reuse across pixels or frames (RR expects uncorrelated samples).
// Everything is linear, in the game's SH units (SH9(n) = irradiance / pi; sun: Unity's _LightColor x N.L, linearised):
//   hit : face normal (TriNormals, oriented against the ray), albedo (Materials row, linear);
//         L = albedo x (gSun.x x sunColor x N.L x shadowRay [RT_CF_SUN_AT_HIT] + gGi2.x x SH9(n))
//         = the hit surface's diffuse light as the game draws it (sun + its ambient), one bounce
//   miss: L = gGi.w x RtShRadiance(dir)   (sky radiance: an open hemisphere averages to exactly SH9(N), the game's value)
// GiNoisyOut.rgb = mean of clamp(L, 0, gGi2.z), demodulated: never multiplied by this pixel's albedo (CSComposite does
//   that, and the gamma encode). With pdf = cos/pi the mean of L_in is the estimator of irradiance / pi.
// GiNoisyOut.a   = mean hit distance of the rays that hit, RT_FP16_MAX when every ray missed.
// AoNoisyOut     = 1 open .. 0 occluded: gKnobs.y == 0 -> mean saturate(t / aoRadius) of the GI rays (miss = 1);
//                  gKnobs.y = N > 0 -> N dedicated cosine rays of length aoRadius (gGi.y).
// Sky pixels, pixels beyond the GI max view distance (gGi2.y, RR passthrough there) and the odd-width padding column of the
// checkerboard get (0,0,0,RT_FP16_MAX) and AO 1.
// Reads only the raw inputs (InDepth, InGBuffer2), so list B does not depend on CSPrepare's guides.
// Ray statistics go to u10 (Bindings.hlsli RT_STAT_GI_*), one atomic per counter per wave.
#include "Bindings.hlsli"
#include "Rays.hlsli"      // the only TraceRayInline
#include "Lights.hlsli"    // lamps + indoor factor
#include "Dynamic.hlsli"   // first-person motion fix
#include "Clouds.hlsli"    // 1.4: the sun's cloud cookie on sun-at-hit (RT_EXT_CLOUD_SUN_AT_HIT)

#define RT_STREAM_GI         2u
#define RT_STREAM_SUN_AT_HIT 3u
#define RT_STREAM_AO         4u
#define RT_STREAM_LAMP       5u   // rngLamp
#define RT_STREAM_NONOPAQUE  6u   // seed of the stochastic non-opaque test
#define RT_STREAM_MB         7u   // bounce directions after the first GI hit
#define RT_GI_MAX_BOUNCES    4u   // ToastRT.h RT_GI_BOUNCES_MAX
#define RT_MB_SUB_ALPHA_TESTED 0x1u // ToastRT.h RT_SUB_ALPHA_TESTED (Geometries[].flags: leaves / alpha-tested)
#define RT_GI_MAX_RAYS       4u
#define RT_AO_MAX_RAYS       8u

// NaN / Inf guard by exponent bits (fast-math cannot fold it away). RR must never see a non-finite sample.
bool RtFinite3(float3 v) { return all((asuint(v) & 0x7F800000u) != 0x7F800000u); }

// 1.4: the small per-lane ray counters packed 4 x 8 bits into three words (each counter's maximum per pixel is
// 4 GI rays x 4 vertices, 8 AO rays, <= 2 lamp rays per lamp vertex: < 64, far below 255), so the 14 counters that live
// through every trace cost 3 registers instead of 14 (VGPR pressure decides the GI kernels' occupancy). stT (hit distance
// sum) and stNo (non-opaque candidates, unbounded) stay full words. Unpacked once at the end: the statistics are unchanged.
#define GI_ST_TRACED    (1u << 0)    // stA: GI rays traced (every bounce segment)
#define GI_ST_HIT       (1u << 8)    //      of those, hit
#define GI_ST_SUN       (1u << 16)   //      sun-at-hit rays
#define GI_ST_SUNBLK    (1u << 24)   //      of those, blocked
#define GI_ST_AONEAR    (1u << 0)    // stB: GI hits nearer than the AO radius
#define GI_ST_AOTRACED  (1u << 8)    //      dedicated AO rays
#define GI_ST_AOHIT     (1u << 16)   //      of those, hit
#define GI_ST_BAD       (1u << 24)   //      non-finite rays
#define GI_ST_LAMP      (1u << 0)    // stC: lamp shadow rays
#define GI_ST_LAMPBLK   (1u << 8)    //      of those, blocked
#define GI_ST_SKY       (1u << 16)   //      sky pixel (0 / 1)
#define GI_ST_FAR       (1u << 17)   //      beyond the GI view distance
#define GI_ST_OFF       (1u << 18)   //      outside / GI off
uint GiStField(uint w, uint shift) { return (w >> shift) & 0xFFu; }

// Sun visibility from a GI hit point: any-hit shadow ray inside the sun cone (0 = blocked, 1 = lit).
float RtSunShadowAt(float3 origin, uint seed, inout uint rng, inout uint stB, inout uint stNo)
{
    float2 u;
    u.x = RtRand(rng);
    u.y = RtRand(rng);
    RayDesc ray;
    ray.Origin    = origin;
    ray.Direction = RtConeSample(gSunDir.xyz, gSunDir.w, u);
    ray.TMin      = gSun.z;
    ray.TMax      = gTrace.y;
    const bool blocked = RtTraceBlocked(ray, RT_RAY_SUNHIT, seed, stNo);
    stB += RtFiniteRay(ray) ? 0u : GI_ST_BAD;
    return blocked ? 0.0 : 1.0;
}

// Multi-bounce: lamps / dynamic lights at the second vertex x2. Many lights (> 8): the first hit's light grid
// (Lights.hlsli RtLampsAtHitN, one pick); its cost does not depend on where the hit is, so x2 costs what x1 does.
// Few lights: RIS over RT_MB_LAMP_M uniform candidates (p = 1/n, exact weight RtLampWeight), one pick, then the shared
// RtLampShade (exact E, firefly clamp, shadow-ray roulette, shadow ray). Unbiased (p > 0 for every light).
#define RT_MB_LAMP_M 4u
#define RT_MB_RR_MIN_ALB 0.05   // the x2 roulette floor is at most 20 x the first hit's
float3 RtMbLampsAt(float3 hp, float3 nh, float restLum, uint seed, inout uint rng, inout uint stLampRays, inout uint stLampBlock,
                   inout uint stNo)
{
    const uint n = min(gLights.x, RT_MAX_LIGHTS);
    if (n == 0u || gLamp.x <= 0.0) return 0.0;
    const uint base = gLights.z;
    float rs = 0.0, wp = 0.0;
    uint pick = 0xFFFFFFFFu;
    [loop] for (uint m = 0u; m < RT_MB_LAMP_M; ++m)
    {
        const uint j = min((uint)(RtRand(rng) * float(n)), n - 1u);
        const float w = RtLampWeight(Lights[base + j], hp, nh);
        if (!(w > 0.0)) continue;
        const float r = w * float(n);                                 // w / p
        rs += r;
        if (RtRand(rng) * rs < r) { pick = j; wp = w; }
    }
    return RtLampShade(hp, nh, restLum, seed, 1u, pick, 0xFFFFFFFFu, wp, 0.0, rs * (1.0 / float(RT_MB_LAMP_M)), RT_LG_INVALID,
                       RT_LG_NOENTRY, RT_LG_NOENTRY, 0u, rng, stLampRays, stLampBlock, stNo);
}

// GI bounces from gKnobs.w bits 8..11 (ToastRT.h RT_GI_BOUNCES_*): 0 / 1 = one bounce (single-bounce kernels).
uint RtGiBounces() { return clamp((gKnobs.w >> 8) & 0xFu, 1u, RT_GI_MAX_BOUNCES); }

// Multi-bounce: the light arriving at a GI hit x1 (point p1 = hit + normal bias, normal n1) along ONE cosine-sampled
// direction, traced through `extra` (1..3) more vertices. It replaces the single-bounce term skyK x gGi2.x x SH9(n1) ("sky
// at the hit", the game's ambient of that surface, unoccluded), which stands for exactly this light. Per vertex x_v (v >= 2):
//   - sun with a shadow ray (the sun-at-hit rules: RT_CF_SUN_AT_HIT, gSun.x, the RT_RAY_SUNHIT kind);
//   - lamps / dynamic lights (one sample: the light grid, or RtMbLampsAt with few lights) at x2 only: deeper lamp light is
//     < albedo^2 of it;
//   - the last vertex keeps the single-bounce approximation skyHitK x SH9(n) (the game's ambient there, one level deeper),
//     so Bounces 2 still includes the sky's later bounces the way Bounces 1 does;
//   - a miss = sky radiance x skyHitK (skyK x gGi2.x, the sky-at-hit scale): an open hemisphere averages to the
//     single-bounce term exactly (open areas unchanged in expectation), and "Underground maps: no sky light at hits"
//     (gGi2.x = 0) holds at every depth;
//   - foliage / alpha: a first GI hit on alpha-tested geometry (a leaf) keeps the single-bounce SH term (no path: thin, lit
//     from both sides, the game's ambient is a fair answer, and forests are where the path costs most); the bounce rays and
//     their sun shadow rays see alpha-tested geometry as solid (Rays.hlsli RtTraceClosestSolid / RtTraceBlockedSolid:
//     canopies close, never leak sky light; culled where the kind does not see leaves: "Foliage in rays" off, leaf
//     distance); masks of the GI / sun-at-hit kinds (gMasks.y / .x); lamp shadow rays at x2 as everywhere (RT_RAY_LAMP).
// Returned unclamped and without x1's albedo; the caller's per-sample clamp (gGi2.z) bounds the whole GI sample.
// Statistics: bounce rays add to GI traced / hit / hit-distance sum, their sun / lamp shadow rays to the sun-at-hit / lamp
// counters (with Bounces > 1 "GI rays" counts every segment).
// 1.4: x2's albedo is read again after its lamp sample (not live through the lamp shadow ray); the counters are packed
// (GI_ST_*). Peeling x2 out of the loop saved another ~16 registers but moved 3 AO pixels of a test scene by 1 LSB (compiler
// rounding), so it is not in.
template<uint LAMPS>
float3 RtMbIndirect(float3 p1, float3 n1, uint extra, float skyHitK, bool sunAtHit, float3 sunRadiance, uint seed,
                    inout uint rngMb, inout uint rngSun, inout uint rngLamp, inout uint stA, inout uint stB, inout uint stC,
                    inout uint stT, inout uint stNo)
{
    float3 acc = 0.0, thr = 1.0;
    float3 p = p1, n = n1;
    [loop] for (uint b = 1u; b <= extra; ++b)
    {
        float2 u;
        u.x = RtRand(rngMb);
        u.y = RtRand(rngMb);
        RayDesc ray;
        ray.Origin    = p;
        ray.Direction = RtCosineSample(n, u);
        ray.TMin      = gSun.z;
        ray.TMax      = gTrace.x;   // full GI ray length: a shorter cap for bounce rays saved too little to be worth the bias
        RtHit h;
        const bool hit = RtTraceClosestSolid(ray, RT_RAY_GI, h);
        stA += GI_ST_TRACED;
        stB += RtFiniteRay(ray) ? 0u : GI_ST_BAD;
        if (!hit)
        {
            acc += thr * (skyHitK * RtShRadiance(ray.Direction));
            break;
        }
        const RtInstanceRecord inst = Instances[h.inst];
        const RtGeometryRecord geom = Geometries[inst.geometryBase + h.geom];
        float3 nh = RtNormalToWorld(RtUnpackTriNormal(TriNormals[geom.triangleBase + h.prim]), h.worldToObject);
        nh = dot(nh, ray.Direction) > 0.0 ? -nh : nh;
        const uint   matRow = inst.materialBase + h.geom;
        const float3 hp  = ray.Origin + ray.Direction * h.t + nh * gTrace.z;
        stA += GI_ST_HIT;
        stT += (uint)min(h.t + 0.5, 65535.0);

        float3 E = b == extra ? skyHitK * RtShadeSH9(nh) : 0.0;          // last vertex: the single-bounce sky-at-hit term
        if (sunAtHit)
        {
            const float ndl = dot(nh, gSunDir.xyz);
            if (ndl > 0.0)
            {
                float2 us;
                us.x = RtRand(rngSun);
                us.y = RtRand(rngSun);
                RayDesc sray;
                sray.Origin    = hp;
                sray.Direction = RtConeSample(gSunDir.xyz, gSunDir.w, us);
                sray.TMin      = gSun.z;
                sray.TMax      = gTrace.y;
                const float vis = RtTraceBlockedSolid(sray, RT_RAY_SUNHIT) ? 0.0 : 1.0;
                stB += RtFiniteRay(sray) ? 0u : GI_ST_BAD;
                stA += vis > 0.5 ? GI_ST_SUN : (GI_ST_SUN | GI_ST_SUNBLK);
                const float cloud = vis > 0.0 ? RtCloud(hp, RT_EXT_CLOUD_SUN_AT_HIT) : 1.0;   // 1.4: the sun's cloud cookie
                E += RtNonLampScale() * (sunRadiance * (ndl * vis * cloud));
            }
        }
        if (LAMPS != 0u && b == 1u && RtHas(RT_CF_LAMPS))                // lamps + dynamic lights at x2
        {
            // judged by what the sample adds to the pixel: x2's albedo scales it once more than at x1 (roulette floor / albedo)
            s_lampRrFloor = RT_LAMP_RR_FLOOR / max(RtLampLum(saturate(Materials[matRow].rgb)), RT_MB_RR_MIN_ALB);
            uint lr = 0u, lb = 0u;
            // the same RIS candidate count as at x1 (a single candidate measured slower and noisier)
            if (LAMPS == 2u) E += RtLampsAtHitN(hp, nh, RtLampLum(E), seed, 1u, RT_LAMP_RIS_M, rngLamp, lr, lb, stNo);
            else             E += RtMbLampsAt(hp, nh, RtLampLum(E), seed, rngLamp, lr, lb, stNo);
            stC += lr * GI_ST_LAMP + lb * GI_ST_LAMPBLK;
            s_lampRrFloor = RT_LAMP_RR_FLOOR;
        }
        const float3 alb = saturate(Materials[matRow].rgb);
        acc += thr * (alb * E);
        thr *= alb;
        p = hp;
        n = nh;
    }
    return acc;
}

template<uint LAMPS, uint CAP, uint MB, uint R1>   // LAMPS: 0 none, 1 few (exact loop), 2 many (light grid + RIS); CAP: 1 = capture variant; MB: 1 = Bounces 2..4; R1: 1 = one GI ray (gKnobs.x == 1)
void TraceGiBody(uint3 id, uint3 gid, uint gtid)
{
    const uint2 packedId = id.xy;
    if (packedId.x >= gSize.z || packedId.y >= gSize.y) return;
    const uint2 px = RtHas(RT_CF_CHECKERBOARD) ? RtCheckerPixel(packedId) : packedId;

    float4 gi = float4(0.0, 0.0, 0.0, RT_FP16_MAX);
    float  ao = 1.0;
    // statistics (per lane, packed: GI_ST_*; reduced per wave at the end)
    uint stA = 0u, stB = 0u, stC = 0u, stT = 0u, stNo = 0u;
    // capture (CAP = 1 only): unclamped parts, per-ray maxima, clamp count, raw AO
    float3 cMiss = 0.0, cHitSky = 0.0, cSun = 0.0, cLamp = 0.0;
    float  cMaxL = 0.0, cMaxLamp = 0.0, cClamped = 0.0, cRays = 1.0;

    const float deviceDepth = px.x < gSize.x ? InDepth[px] : 0.0;   // odd W: last packed column may map past the edge
    const bool  inside = px.x < gSize.x;
    const bool  sky = inside && RtIsSky(deviceDepth);
    stC += sky ? GI_ST_SKY : 0u;
    stC += (!inside || (!sky && !RtHas(RT_CF_GI))) ? GI_ST_OFF : 0u;
    if (inside && RtHas(RT_CF_GI) && !sky)
    {
        const float3 viewPos = RtViewPos(px, deviceDepth);
        stC += abs(viewPos.z) < gGi2.y ? 0u : GI_ST_FAR;
        if (abs(viewPos.z) < gGi2.y)
        {
            const float3 worldPos = RtWorldPos(viewPos);
            float3 n = InGBuffer2[px].xyz * 2.0 - 1.0;
            const float nLen2 = dot(n, n);
            n = nLen2 > 1.0e-6 ? n * rsqrt(nLen2) : normalize(gCameraPos.xyz - worldPos);

            const float3 origin    = RtRayOrigin(worldPos, n, length(viewPos));
            const float  aoRadius  = max(gGi.y, 1.0e-3);
            const uint   giRays    = R1 != 0u ? 1u : clamp(gKnobs.x, 1u, RT_GI_MAX_RAYS);
            const uint   aoRays    = min(gKnobs.y, RT_AO_MAX_RAYS);
            const bool   sunAtHit  = RtHas(RT_CF_SUN_AT_HIT) && gSunColor.w > 0.0 && gSun.x > 0.0;
            const float3 sunRadiance = gSun.x * gSunColor.rgb;

            uint rngGi  = RtRngInit(px, RT_STREAM_GI);
            uint rngSun = RtRngInit(px, RT_STREAM_SUN_AT_HIT);
            uint rngLamp = RtRngInit(px, RT_STREAM_LAMP);
            const uint seed = RtRngInit(px, RT_STREAM_NONOPAQUE);
            uint rngMb = MB != 0u ? RtRngInit(px, RT_STREAM_MB) : 0u;
            const float skyK = RtIndoorSkyScale(px) * RtNonLampScale();   // indoor factor x lamps-only debug switch

            // dedicated AO rays first (own stream rngAo; stNo is a sum): bit-identical to tracing them after the GI rays, and
            // origin / n are dead once the GI rays are cast
            if (aoRays != 0u)
            {
                uint  rngAo = RtRngInit(px, RT_STREAM_AO);
                float aoSum = 0.0;
                for (uint j = 0u; j < aoRays; ++j)
                {
                    float2 u;
                    u.x = RtRand(rngAo);
                    u.y = RtRand(rngAo);
                    RayDesc ray;
                    ray.Origin    = origin;
                    ray.Direction = RtCosineSample(n, u);
                    ray.TMin      = gSun.z;
                    ray.TMax      = aoRadius;
                    RtHit ha;                                               // closest hit: distance ramp like the GI mode
                    const bool aoHit = RtTraceClosest(ray, RT_RAY_AO, seed, stNo, ha);
                    stB += RtFiniteRay(ray) ? GI_ST_AOTRACED : (GI_ST_AOTRACED | GI_ST_BAD);
                    stB += aoHit ? GI_ST_AOHIT : 0u;
                    aoSum += aoHit ? saturate(ha.t / aoRadius) : 1.0;
                }
                ao = aoSum / float(aoRays);
            }

            float3 sumL  = 0.0;
            float  sumT  = 0.0;
            uint   hits  = 0u;
            float  sumAo = 0.0;

            for (uint k = 0u; k < giRays; ++k)
            {
                float2 u;
                u.x = RtRand(rngGi);
                u.y = RtRand(rngGi);
                RayDesc ray;
                ray.Origin    = origin;
                ray.Direction = RtCosineSample(n, u);
                ray.TMin      = gSun.z;
                ray.TMax      = gTrace.x;

                RtHit h;
                const bool giHit = RtTraceClosest(ray, RT_RAY_GI, seed, stNo, h);
                stA += GI_ST_TRACED;
                stB += RtFiniteRay(ray) ? 0u : GI_ST_BAD;

                float3 L;
                if (giHit)
                {
                    const float t       = h.t;
                    const RtInstanceRecord inst = Instances[h.inst];
                    const RtGeometryRecord geom = Geometries[inst.geometryBase + h.geom];
                    const float3 nObj = RtUnpackTriNormal(TriNormals[geom.triangleBase + h.prim]);
                    float3 nHit = RtNormalToWorld(nObj, h.worldToObject);
                    nHit = dot(nHit, ray.Direction) > 0.0 ? -nHit : nHit;   // two-sided + mirrored instances: face the ray
                    const uint   matRow = inst.materialBase + h.geom;      // albedo read after the bounce path (fewer live registers)
                    const bool   leaf   = (geom.flags & RT_MB_SUB_ALPHA_TESTED) != 0u;
                    const float3 hitPos = ray.Origin + ray.Direction * t + nHit * gTrace.z;

                    float3 E;
                    if (MB == 0u)
                        E = skyK * (gGi2.x * RtShadeSH9(nHit));              // sky at the hit (unoccluded), x skyK
                    else                                                     // multi-bounce: the light that really reaches the hit
                    {
                        const uint extra = RtGiBounces() - 1u;
                        const float skyHitK = skyK * gGi2.x;
                        // (a per-lane 50 % roulette of the path saves little: the wave waits for its slowest lane)
                        // a leaf: the single-bounce term (see RtMbIndirect)
                        if (extra == 0u || leaf) E = skyHitK * RtShadeSH9(nHit);
                        else E = RtMbIndirect<LAMPS>(hitPos, nHit, extra, skyHitK, sunAtHit, sunRadiance, seed, rngMb, rngSun, rngLamp,
                                                     stA, stB, stC, stT, stNo);
                    }
                    const float3 eSky = E;                                   // capture: sky-at-hit part
                    float3 eSun = 0.0;
                    if (sunAtHit)
                    {
                        const float ndl = dot(nHit, gSunDir.xyz);
                        if (ndl > 0.0)
                        {
                            const float vis = RtSunShadowAt(hitPos, seed, rngSun, stB, stNo);
                            stA += vis > 0.5 ? GI_ST_SUN : (GI_ST_SUN | GI_ST_SUNBLK);
                            const float cloud = vis > 0.0 ? RtCloud(hitPos, RT_EXT_CLOUD_SUN_AT_HIT) : 1.0;   // 1.4: the sun's cloud cookie
                            eSun = RtNonLampScale() * (sunRadiance * (ndl * vis * cloud));
                            E += eSun;
                        }
                    }
                    const float3 albedo = saturate(Materials[matRow].rgb);
                    if (LAMPS != 0u && RtHas(RT_CF_LAMPS))                   // lamp bounce (lamp kernels only)
                    {
                        uint lr = 0u, lb = 0u;
                        float3 eLamp;
                        if (LAMPS == 2u) eLamp = RtLampsAtHit(hitPos, nHit, RtLampLum(E), seed, rngLamp, lr, lb, stNo);
                        else             eLamp = RtLampsAtHitFew(hitPos, nHit, RtLampLum(E), seed, rngLamp, lr, lb, stNo);
                        stC += lr * GI_ST_LAMP + lb * GI_ST_LAMPBLK;
                        E += eLamp;
                        if (CAP != 0u) { cLamp += albedo * eLamp; cMaxLamp = max(cMaxLamp, RtLampLum(max(albedo * eLamp, 0.0))); }
                    }
                    L = albedo * E;
                    sumT  += t;
                    hits  += 1u;
                    sumAo += saturate(t / aoRadius);
                    stA += GI_ST_HIT;
                    stB += t < aoRadius ? GI_ST_AONEAR : 0u;
                    stT += (uint)min(t + 0.5, 65535.0);
                    if (CAP != 0u) { cHitSky += albedo * eSky; cSun += albedo * eSun; }
                }
                else
                {
                    L = skyK * (gGi.w * RtShRadiance(ray.Direction));       // sky radiance (miss), x skyK
                    sumAo += 1.0;
                    if (CAP != 0u) cMiss += L;
                }
                if (CAP != 0u)
                {
                    cMaxL = max(cMaxL, RtLampLum(max(L, 0.0)));
                    cClamped += any(L > gGi2.z) ? 1.0 : 0.0;
                }
                sumL += clamp(L, 0.0, gGi2.z);                              // per-sample clamp (firefly guard), never < 0
            }

            const float invRays = 1.0 / float(giRays);
            cRays = invRays;
            gi.rgb = sumL * invRays;
            gi.a   = hits > 0u ? sumT / float(hits) : RT_FP16_MAX;
            if (!RtFinite3(gi.rgb)) gi.rgb = 0.0;
            if (aoRays == 0u) ao = sumAo * invRays;                         // AO from the GI rays' hit distances

        }
    }
    // The capture variant writes only u11 (it runs in addition to the normal kernel, after it, same inputs / seeds): the
    // denoiser inputs of a captured frame come from the normal kernel itself, bit for bit.
    if (CAP == 0u)
    {
        GiNoisyOut[packedId] = gi;
        AoNoisyOut[packedId] = ao;
    }
    if (CAP != 0u)
    {
        const float H = RT_FP16_MAX;
        RtCapOut[uint3(packedId, 0u)] = float4(min(cMiss * cRays, H), ao);
        RtCapOut[uint3(packedId, 1u)] = float4(min(cHitSky * cRays, H), min(cMaxL, H));
        RtCapOut[uint3(packedId, 2u)] = float4(min(cSun * cRays, H), cClamped);
        RtCapOut[uint3(packedId, 3u)] = float4(min(cLamp * cRays, H), min(cMaxLamp, H));
    }

    if (CAP == 0u && RtStatsOn())
    {
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_PIXELS, 1u);
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_SKY, (stC >> 16) & 1u);
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_TRACED, GiStField(stA, 0u));
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_HIT, GiStField(stA, 8u));
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_AO_NEAR, GiStField(stB, 0u));
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_AO_TRACED, GiStField(stB, 8u));
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_AO_HIT, GiStField(stB, 16u));
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_SUN_RAYS, GiStField(stA, 16u));
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_SUN_BLOCK, GiStField(stA, 24u));
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_BADRAY, GiStField(stB, 24u));
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_TSUM, stT);
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_FAR, (stC >> 17) & 1u);
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_OFF, (stC >> 18) & 1u);
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_LAMP_RAYS, GiStField(stC, 0u));
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_LAMP_BLOCK, GiStField(stC, 8u));
        RtStatAdd(RT_STATS_REGION_GI, gid.xy, RT_STAT_GI_NONOPAQUE, stNo);
    }
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGi(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<2u, 0u, 0u, 0u>(id, gid, gtid); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiNoLamps(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<0u, 0u, 0u, 0u>(id, gid, gtid); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiFewLamps(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<1u, 0u, 0u, 0u>(id, gid, gtid); }

// ---- capture variants (frame capture) ----
[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiCap(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<2u, 1u, 0u, 0u>(id, gid, gtid); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiNoLampsCap(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<0u, 1u, 0u, 0u>(id, gid, gtid); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiFewLampsCap(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<1u, 1u, 0u, 0u>(id, gid, gtid); }

// ---- multi-bounce variants: Bounces 2..4 (native: gKnobs.w bits 8..11 >= 2) ----
[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiMb(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<2u, 0u, 1u, 0u>(id, gid, gtid); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiNoLampsMb(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<0u, 0u, 1u, 0u>(id, gid, gtid); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiFewLampsMb(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<1u, 0u, 1u, 0u>(id, gid, gtid); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiMbCap(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<2u, 1u, 1u, 0u>(id, gid, gtid); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiNoLampsMbCap(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<0u, 1u, 1u, 0u>(id, gid, gtid); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiFewLampsMbCap(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<1u, 1u, 1u, 0u>(id, gid, gtid); }

// ---- 1.4: one-GI-ray twins (native picks them when gKnobs.x == 1: Low / Medium / High; none for the single-bounce
// no-lamp kernel: no measured gain there). The ray loop's state (the
// running sums, origin / normal for the next ray) is not live through the bounce path: about 25 fewer registers. ----
[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiR1(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<2u, 0u, 0u, 1u>(id, gid, gtid); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiFewLampsR1(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<1u, 0u, 0u, 1u>(id, gid, gtid); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiMbR1(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<2u, 0u, 1u, 1u>(id, gid, gtid); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiNoLampsMbR1(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<0u, 0u, 1u, 1u>(id, gid, gtid); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceGiFewLampsMbR1(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex) { TraceGiBody<1u, 0u, 1u, 1u>(id, gid, gtid); }
