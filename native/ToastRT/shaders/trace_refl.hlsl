// trace_refl.hlsl - glossy / specular reflection rays from the G-buffer -> the denoiser's noisy indirect specular input.
// @entry CSTraceRefl
// @entry CSTraceReflNoLamps
// @entry CSTraceReflFewLamps
// @entry CSTraceReflSpec
// @entry CSTraceReflNoLampsSpec
// @entry CSTraceReflFewLampsSpec
// Three kernels from one body, picked by native per frame like the GI kernels: no lamps / 1..8 lights (exact loop) /
// more (wave CDF + RIS). Dispatch W x H (full resolution, never checkerboarded), list B after the GI trace.
// Per pixel (not sky, |view z| < gRefl2.w, perceptual roughness pr = 1 - GBuffer1.a below the cut-off band gRefl.y):
//   gReflK.x rays, directions from the GGX visible-normal distribution (alpha = pr^2; Unity's GGX roughness) around the
//   G-buffer normal, white noise (own stream). Hit: the GI kernel's hit shading (HitShade.hlsli: sky at hit x indoor factor,
//   sun with a shadow ray, lamp bounce), linear, then into the frame's space (RtFrameGamma when RT_CF_GAMMA_FRAME, as the
//   composite treats the GI). Miss: the game's own sky cubemap in that direction (frame space, its bottom shade), x the same
//   indoor sky factor as GI misses (guards against sky light leaking through gaps in the BVH). Each sample clamped to
//   max(gGi2.z, 1).
// rain: while the rain word's ripple strength (gSpecOcc.z) is above 0, pixels below perceptual roughness
// RT_RAIN_MIRROR_PR (0.07) trace the exact mirror direction instead of a GGX sample (see Refl.hlsli RtReflRipple).
// With gSpecOcc.w (the rain word's "skip character" bit) the rays of pixels with perceptual roughness below 0.15
// leave RT_MASK_CHARACTER out: the character capsule proxies are not the characters' shapes and would show as capsules in
// near-mirror puddles; rougher (blurred) reflections keep them, so the occlusion they give stays.
// ReflNoisyOut.rgb = mean radiance in the frame's space (demodulated: no Fresnel / specular albedo; the composite applies the
// game's weighting), .a = mean hit distance of the rays that hit (RT_FP16_MAX when all missed; RR's specular reprojection
// uses it). Pixels without our reflection: (0, 0, 0, RT_FP16_MAX) (the composite leaves the game's term there).
// 1.4: a pixel whose GBuffer1 is all 0 (no specular at all: grass, and where SpeedTree writes 0) traces no
// reflection ray; the game's weighting of its reflection is exactly 0 (F = 0 at every angle). At every preset such pixels are
// already above the roughness cut-off (perceptual roughness 1), so this changes nothing there; it only makes the rule explicit.
// 1.4 (feature "material-spec"): with RT_EXT_SPEC_TABLE (strength asfloat(gExtFlags.y)) a hit also shows its
// material's specular from the t24 table (Spec.hlsli RtHitSpec: F0 linear, smoothness), Unity's BRDF1 in linear space:
//   sky: the game's sky cube in the mirror direction at the roughness mip (RtReflGameEnv, linear) x FresnelLerp(F0, grazing,
//        N.V) x the surface reduction 1 / (roughness^2 + 1) x the pixel's sky factor (as the hit's diffuse sky);
//   sun: Smith-joint GGX visibility x GGX D x pi x N.L x Schlick(F0, L.H) x gSun.x x sun colour (0 below RT_SPEC_SUN_MIN of
//        the sun: the narrow lobe misses it), x the visibility and cloud cookie of the hit's diffuse sun term (one shadow ray
//        for both since 1.4; RtReflShadeHitSpec).
// 1.4 (perf pass, all settings on): the ray loop re-reads the pixel's setup per ray instead of carrying it across the
// hit shading (RGA gfx1201: CSTraceReflSpec 121 -> 102 VGPRs, 10 -> 12 waves; the few / no-lamp entries reach 16 waves).
// Without the bit (or a row without data) nothing is added and the kernel's output is unchanged. The specular code lives only in
// the *Spec entries (template SPEC = true); native (Frame.cpp) picks them only on main-view frames with RT_EXT_SPEC_TABLE and a
// strength above 0, so the three entries above compile without it (no fixed cost while the feature is off).
// 1.5: with RT_EXT_REFL_FOG (gExtFlags.x, feature "refl-rough") each hit's radiance gets the game's TOD
// height fog over its ray length (RtReflFogAmount / RtReflFogColour below). Like the rain word, each entry picks one of two
// instantiations per dispatch (uniform branch, template FOG): without the bit it runs exactly the 1.4 body (a cost A/B showed
// that even skipped fog code in the same body cost the many-lamps *Spec kernel ~0.05 ms); RGA gfx1201: the FOG body sits 1-3
// VGPRs below the 1.4 one, so every entry keeps its 1.4 VGPR count and waves.
#include "Bindings.hlsli"
#include "Rays.hlsli"
#include "Lights.hlsli"
#include "Dynamic.hlsli"
#include "HitShade.hlsli"
#include "Refl.hlsli"
#include "Spec.hlsli"

#define RT_STREAM_REFL       7u
#define RT_STREAM_REFL_SUN   8u
#define RT_STREAM_REFL_LAMP  9u
#define RT_STREAM_REFL_SEED  10u
#define RT_REFL_MAX_RAYS     4u

// rain: the rain word's ripple strength or skip-character bit is set (uniform over the dispatch). Without it the kernel
// runs the instantiation without the rain code, which compiles to the dry 1.1 reflection loop.
bool RtReflRainWord() { return gSpecOcc.z > 0.0 || gSpecOcc.w > 0.5; }

bool RtReflFinite3(float3 v) { return all((asuint(v) & 0x7F800000u) != 0x7F800000u); }

// ---- 1.5: the game's TOD height fog on the reflected segment (RT_EXT_REFL_FOG) ----------------------------------------------
// The game fogs each screen pixel over the camera -> surface distance after our composite (TOD_Scattering, outdoor pixels:
// out = lerp(src, C(view dir), f), f = 1 - e^-tau, tau = min(10, dist x max(GlobalDensity, 0.001) / (1 + max(0, (y_end -
// ZeroLevel) x HeightFalloff))), y_end = the height of the far end; game shader Hidden/Time of Day/Scattering, LDR GAMMA pass 0).
// A reflected surface is that much farther away, so each hit's radiance (frame space) gets the same fog over its ray length t
// with the hit's height, and the in-scatter colour of the reflected direction: the game's sky cube there (sky only, the TOD
// sky formula the fog colour also uses), at mip RT_REFL_FOG_MIP, below the horizon its horizon colour. Indoors the amount
// is scaled like the hit's sky light (skyK: the game shortens the fog distance under its indoor mask). Misses are sky and stay
// unfogged (the game skips sky pixels). gExtFlags.z = asuint(GlobalDensity), .w = f16 HeightFalloff | f16 ZeroLevel << 16 (C#
// RtReflRough reads the live TOD_Scattering; native keeps z / w only with the bit). Puddles then reflect a building at
// 100 m about as hazed as the building looks directly.
#define RT_REFL_FOG_MIP 3.0
bool RtReflFogOn() { return (gExtFlags.x & RT_EXT_REFL_FOG) != 0u; }
// The fog amount f = k (1 - e^-tau) of a reflected segment of length t ending at height hitY (world).
float RtReflFogAmount(float t, float hitY, float k)
{
    const float falloff = f16tof32(gExtFlags.w & 0xFFFFu), zero = f16tof32(gExtFlags.w >> 16u);
    const float tau = min(10.0, t * max(asfloat(gExtFlags.z), 0.001) / (1.0 + max(0.0, (hitY - zero) * falloff)));
    return k * (1.0 - exp2(-1.44269504 * tau));
}
// The in-scatter colour toward dir (frame space): the game's sky cube, its horizon colour below the horizon.
float3 RtReflFogColour(float3 dir) { return RtReflCubeSample(float3(dir.x, max(dir.y, 0.0), dir.z), RT_REFL_FOG_MIP); }
// ---- end reflection fog

// ---- 1.4: the hit material's specular (see the header) -------------------------------------------------------------------
#define RT_SPEC_SUN_MIN 0.002   // sun specular below this share of the sun's light: no shadow ray, nothing added
float RtSpecPow5(float x) { const float x2 = x * x; return x2 * x2 * x; }
// The exact inverse of Unity's LinearToGammaSpace curve (RtLinearToGamma): the game's cube is in the frame's gamma space.
float3 RtSpecGammaToLinear(float3 c) { return pow((max(c, 0.0) + 0.055) * (1.0 / 1.055), 2.4); }
// 1.4: the *Spec entries shade a hit with RtReflShadeHitSpec = HitShade.hlsli RtShadeHit (same terms, same order, same
// random numbers) + the material specular above, in one function: the hit's instance / geometry rows and normal are read once
// (before, RtReflHitSpecular read them again after RtShadeHit and kept the hit's 3x4 transform live across all of the hit
// shading), and the specular sun term reuses the diffuse sun term's shadow ray and cloud cookie (same origin, same sun cone,
// same condition N.L > 0; before, a second shadow ray). The specular sun is then weighted by the same visibility sample as the
// diffuse sun: the same expected value, one ray less per sunlit hit. Keep the diffuse part in step with RtShadeHit.
template<uint LAMPS>
float3 RtReflShadeHitSpec(RayDesc ray, RtHit h, float skyK, uint seed, inout uint rngSun, inout uint rngLamp,
                          inout uint stLampRays, inout uint stLampBlock, inout uint stNo)
{
    const RtInstanceRecord inst = Instances[h.inst];
    const RtGeometryRecord geom = Geometries[inst.geometryBase + h.geom];
    float3 nHit = RtNormalToWorld(RtUnpackTriNormal(TriNormals[geom.triangleBase + h.prim]), h.worldToObject);
    nHit = dot(nHit, ray.Direction) > 0.0 ? -nHit : nHit;              // two-sided + mirrored instances: face the ray
    const uint matRow = inst.materialBase + h.geom;
    const bool sunOn = RtHas(RT_CF_SUN_AT_HIT) && gSunColor.w > 0.0 && gSun.x > 0.0;
    const float ndl = dot(nHit, gSunDir.xyz);
    // the material's specular (RtReflHitSpecular before): S = sky term, sunSpec = the unshadowed sun term (x the diffuse
    // sun's visibility below); both 0 without an entry
    float3 S = 0.0, sunSpec = 0.0;
    {
        const float4 sp = RtHitSpec(matRow);
        const float3 f0 = sp.rgb;
        const float f0max = max(f0.r, max(f0.g, f0.b));
        if (f0max > 0.0)                                                // else no entry, or a material without specular
        {
            const float3 V = -ray.Direction;
            const float nv = max(dot(nHit, V), 1.0e-4);
            const float pr = 1.0 - sp.a;
            const float rough = max(pr * pr, 0.002);                    // Unity: PerceptualRoughnessToRoughness, floor 0.002
            float3 env = RtReflGameEnv(reflect(ray.Direction, nHit), pr);
            if (RtHas(RT_CF_GAMMA_FRAME)) env = RtSpecGammaToLinear(env);
            const float3 Fenv = lerp(f0, saturate(sp.a + f0max).xxx, RtSpecPow5(1.0 - nv));
            S = skyK * (1.0 / (rough * rough + 1.0)) * Fenv * env;
            if (sunOn && ndl > 0.0)
            {
                const float3 Ls = gSunDir.xyz;
                const float3 Hv = normalize(Ls + V);
                const float nh = saturate(dot(nHit, Hv)), lh = saturate(dot(Ls, Hv));
                const float lambdaV = ndl * (nv * (1.0 - rough) + rough), lambdaL = nv * (ndl * (1.0 - rough) + rough);
                const float vis = 0.5 / (lambdaV + lambdaL + 1.0e-5);   // Unity SmithJointGGXVisibilityTerm
                const float a2 = rough * rough, d = (nh * a2 - nh) * nh + 1.0;
                const float D = 0.31830988618 * a2 / (d * d + 1.0e-7);  // Unity GGXTerm
                const float term = max(0.0, vis * D * 3.14159265359 * ndl);
                const float3 Fs = f0 + (1.0 - f0) * RtSpecPow5(1.0 - lh);
                if (term * max(Fs.r, max(Fs.g, Fs.b)) > RT_SPEC_SUN_MIN)   // else the narrow lobe misses the sun
                    sunSpec = RtNonLampScale() * (gSun.x * gSunColor.rgb * term) * Fs;
            }
        }
    }

    float3 E = skyK * (gGi2.x * RtShadeSH9(nHit));                      // sky at the hit (unoccluded)
    if (sunOn)
    {
        if (ndl > 0.0)
        {
            const float3 hitPos = ray.Origin + ray.Direction * h.t + nHit * gTrace.z;
            const float vis = RtHsSunShadowAt(hitPos, seed, rngSun, stNo);
            const float cloud = vis > 0.0 ? RtCloud(hitPos, RT_EXT_CLOUD_SUN_AT_HIT) : 1.0;   // 1.4: the sun's cloud cookie
            E += RtNonLampScale() * (gSun.x * gSunColor.rgb * (ndl * vis * cloud));
            S += sunSpec * (vis * cloud);                                // the specular sun: the same shadow ray
        }
    }
    if (LAMPS != 0u && RtHas(RT_CF_LAMPS))
    {
        const float3 hitPosL = ray.Origin + ray.Direction * h.t + nHit * gTrace.z;
        if (LAMPS == 2u) E += RtLampsAtHit(hitPosL, nHit, RtLampLum(E), seed, rngLamp, stLampRays, stLampBlock, stNo);
        else             E += RtLampsAtHitFew(hitPosL, nHit, RtLampLum(E), seed, rngLamp, stLampRays, stLampBlock, stNo);
    }
    const float3 albedo = saturate(Materials[matRow].rgb);
    const float3 emission = max(MaterialEmission[matRow].rgb, 0.0);    // glowing surfaces: what the surface itself shows
    return (albedo * E + emission) + asfloat(gExtFlags.y) * S;
}

// The pixel's ray setup (origin, shading normal, direction to the eye). Recomputed per ray inside the ray loop from the same
// reads instead of carried across the hit shading (1.4: the carried state cost ~30 VGPRs).
void RtReflPixelSetup(uint2 px, out float3 origin, out float3 n, out float3 V)
{
    const float3 viewPos = RtViewPos(px, InDepth[px]);
    const float3 worldPos = RtWorldPos(viewPos);
    n = InGBuffer2[px].xyz * 2.0 - 1.0;
    const float nLen2 = dot(n, n);
    V = normalize(gCameraPos.xyz - worldPos);
    n = nLen2 > 1.0e-6 ? n * rsqrt(nLen2) : V;
    origin = RtRayOrigin(worldPos, n, length(viewPos));
}

template<uint LAMPS, bool RAIN, bool SPEC, bool FOG>
void TraceReflBody(uint3 id, uint gtid)
{
    if (LAMPS == 2u) RtLampsStage(gtid);
    const uint2 px = id.xy;
    if (any(px >= RtSize())) return;
    float4 o = float4(0.0, 0.0, 0.0, RT_FP16_MAX);
    const float deviceDepth = InDepth[px];
    if (RtReflOn() && !RtIsSky(deviceDepth))
    {
        const float4 gb1 = InGBuffer1[px];
        const float pr = 1.0 - saturate(gb1.a);
        const float3 viewPos = RtViewPos(px, deviceDepth);
        if (RtReflShare(pr) > 0.0 && abs(viewPos.z) < gRefl2.w && any(gb1 != 0.0))   // 1.4: GB1 = 0 -> no rays
        {
            const uint rays = clamp(gReflK.x, 1u, RT_REFL_MAX_RAYS);
            uint rng = RtRngInit(px, RT_STREAM_REFL), rngSun = RtRngInit(px, RT_STREAM_REFL_SUN), rngLamp = RtRngInit(px, RT_STREAM_REFL_LAMP);
            const uint seed = RtRngInit(px, RT_STREAM_REFL_SEED);
            const bool gamma = RtHas(RT_CF_GAMMA_FRAME);
            const float clampL = max(gGi2.z, 1.0);
            uint stLampRays = 0u, stLampBlock = 0u, stNo = 0u;
            float3 sumL = 0.0; float sumT = 0.0; uint hits = 0u;
            for (uint k = 0u; k < rays; ++k)
            {
                const uint2 pk = px + (k * (gReflK.x >> 16u)).xx;            // = px (opaque to the compiler: nothing is hoisted)
                float3 origin, n, V;
                RtReflPixelSetup(pk, origin, n, V);
                const float prk = 1.0 - saturate(InGBuffer1[pk].a);
                const float skyK = RtIndoorSkyScale(pk) * RtNonLampScale();
                // rain: exact mirror rays below RT_RAIN_MIRROR_PR while the rain word asks for ripple detail (Refl.hlsli
                // RtReflRipple re-injects their high-pass, which must be free of sampling noise); no character proxies in
                // near-mirror reflections
                const bool mirror = RAIN && gSpecOcc.z > 0.0 && prk < RT_RAIN_MIRROR_PR;
                const uint mask = (RAIN && gSpecOcc.w > 0.5 && prk < 0.15) ? (RtRayMask(RT_RAY_GI) & ~RT_MASK_CHARACTER) : RtRayMask(RT_RAY_GI);
                float2 u; u.x = RtRand(rng); u.y = RtRand(rng);
                RayDesc ray;
                ray.Origin    = origin;
                ray.Direction = RAIN && mirror ? reflect(-V, n) : RtReflSampleDir(n, V, prk, u);
                ray.TMin      = gSun.z;
                ray.TMax      = gRefl.w;
                RtHit h;
                float3 L;
                if (RAIN ? RtTraceClosestMask(ray, RT_RAY_GI, mask, seed, stNo, h) : RtTraceClosest(ray, RT_RAY_GI, seed, stNo, h))
                {
                    // Reflection fog (FOG instantiation only; before the shading): the in-scatter goes into the sum now. The
                    // transmittance must survive the hit shading, and the trace kernels sit at their VGPR edges (a separate register,
                    // or the hits counter's high half, cost +1 VGPR in RGA): the fog amount rides in the 10 low mantissa bits of the
                    // hit-distance sum (f quantized to 1/1023; the sum loses < 1.3e-4 relative, the denoiser's hit distance only).
                    // Then fogged = (1 - f) x clamp(L) + f x C (C <= clampL): the surface's radiance clamped, then fogged.
                    if (FOG)
                    {
                        const float f = RtReflFogAmount(h.t, ray.Origin.y + ray.Direction.y * h.t, skyK);
                        if (f > 1.0e-4) sumL += f * min(RtReflFogColour(ray.Direction), clampL);
                        sumT = asfloat((asuint(sumT + h.t) & ~0x3FFu) | (uint)(saturate(f) * 1023.0 + 0.5));
                    }
                    // *Spec entries: native picks them only with the table on (RtHitSpec returns 0 without it: RtShadeHit's value)
                    const float3 lin = SPEC ? RtReflShadeHitSpec<LAMPS>(ray, h, skyK, seed, rngSun, rngLamp, stLampRays, stLampBlock, stNo)
                                            : RtShadeHit<LAMPS>(ray, h, skyK, seed, rngSun, rngLamp, stLampRays, stLampBlock, stNo);
                    L = gamma ? RtFrameGamma(max(lin, 0.0)) : lin;
                    if (FOG)   // fog: (1 - f) x clamp(L); the clamp below leaves it unchanged
                    {
                        L = clamp(L, 0.0, clampL) * (1.0 - float(asuint(sumT) & 0x3FFu) * (1.0 / 1023.0));
                        sumT = asfloat(asuint(sumT) & ~0x3FFu);
                        hits += 1u;
                    }
                    else
                    {
                        sumT += h.t; hits += 1u;                                 // exactly the 1.4 code
                    }
                }
                else
                {
                    L = skyK * RtReflMissRadiance(ray.Direction);
                }
                sumL += clamp(L, 0.0, clampL);
            }
            o.rgb = sumL / float(rays);
            o.a = hits > 0u ? sumT / float(hits) : RT_FP16_MAX;
            if (!RtReflFinite3(o.rgb)) o.rgb = 0.0;
        }
    }
    ReflNoisyOut[px] = o;
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceRefl(uint3 id : SV_DispatchThreadID, uint gtid : SV_GroupIndex)
{
    if (RtReflFogOn())          TraceReflBody<2u, true, false, true>(id, gtid);    // the rain body serves both (its rain code reads the word)
    else if (RtReflRainWord()) TraceReflBody<2u, true, false, false>(id, gtid);
    else                       TraceReflBody<2u, false, false, false>(id, gtid);
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceReflNoLamps(uint3 id : SV_DispatchThreadID, uint gtid : SV_GroupIndex)
{
    if (RtReflFogOn())          TraceReflBody<0u, true, false, true>(id, gtid);    // the rain body serves both (its rain code reads the word)
    else if (RtReflRainWord()) TraceReflBody<0u, true, false, false>(id, gtid);
    else                       TraceReflBody<0u, false, false, false>(id, gtid);
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceReflFewLamps(uint3 id : SV_DispatchThreadID, uint gtid : SV_GroupIndex)
{
    if (RtReflFogOn())          TraceReflBody<1u, true, false, true>(id, gtid);    // the rain body serves both (its rain code reads the word)
    else if (RtReflRainWord()) TraceReflBody<1u, true, false, false>(id, gtid);
    else                       TraceReflBody<1u, false, false, false>(id, gtid);
}

// 1.4: the same three with the hit material's specular (RT_EXT_SPEC_TABLE frames only)
[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceReflSpec(uint3 id : SV_DispatchThreadID, uint gtid : SV_GroupIndex)
{
    if (RtReflFogOn())          TraceReflBody<2u, true, true, true>(id, gtid);    // the rain body serves both (its rain code reads the word)
    else if (RtReflRainWord()) TraceReflBody<2u, true, true, false>(id, gtid);
    else                       TraceReflBody<2u, false, true, false>(id, gtid);
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceReflNoLampsSpec(uint3 id : SV_DispatchThreadID, uint gtid : SV_GroupIndex)
{
    if (RtReflFogOn())          TraceReflBody<0u, true, true, true>(id, gtid);    // the rain body serves both (its rain code reads the word)
    else if (RtReflRainWord()) TraceReflBody<0u, true, true, false>(id, gtid);
    else                       TraceReflBody<0u, false, true, false>(id, gtid);
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSTraceReflFewLampsSpec(uint3 id : SV_DispatchThreadID, uint gtid : SV_GroupIndex)
{
    if (RtReflFogOn())          TraceReflBody<1u, true, true, true>(id, gtid);    // the rain body serves both (its rain code reads the word)
    else if (RtReflRainWord()) TraceReflBody<1u, true, true, false>(id, gtid);
    else                       TraceReflBody<1u, false, true, false>(id, gtid);
}
