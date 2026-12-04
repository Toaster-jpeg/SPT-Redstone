// HitShade.hlsli - the radiance a ray sees at a scene hit, used by the reflection kernel. It is exactly the GI kernel's hit
// shading (trace_gi.hlsl TraceGiBody, the giHit branch, single bounce) as a function:
//   L = albedo x (skyK x gGi2.x x SH9(n) + [RT_CF_SUN_AT_HIT] gSun.x x sunColor x N.L x shadow ray + [LAMPS] lamp bounce)
//       + emission (glowing surfaces: the material row's linear radiance in MaterialEmission, t22; 0 without a table)
// Linear, in the game's SH units. Keep it in step with trace_gi's branch when either changes.
// 1.4: the sun term x RtCloud (Clouds.hlsli; 1 unless RT_EXT_CLOUD_SUN_AT_HIT), as in trace_gi.
// Include after Bindings.hlsli, Rays.hlsli, Lights.hlsli.
#ifndef TOASTRT_HITSHADE_HLSLI
#define TOASTRT_HITSHADE_HLSLI
#include "Clouds.hlsli"

// Sun visibility from a hit point: any-hit shadow ray inside the sun cone (0 = blocked, 1 = lit). = trace_gi's RtSunShadowAt.
float RtHsSunShadowAt(float3 origin, uint seed, inout uint rng, inout uint stNo)
{
    float2 u;
    u.x = RtRand(rng);
    u.y = RtRand(rng);
    RayDesc ray;
    ray.Origin    = origin;
    ray.Direction = RtConeSample(gSunDir.xyz, gSunDir.w, u);
    ray.TMin      = gSun.z;
    ray.TMax      = gTrace.y;
    return RtTraceBlocked(ray, RT_RAY_SUNHIT, seed, stNo) ? 0.0 : 1.0;
}

// LAMPS: 0 none, 1 few (exact loop), 2 many (world-space light grid + resampling, Lights.hlsli; RtLampsStage(gtid) is a no-op kept for the callers).
template<uint LAMPS>
float3 RtShadeHit(RayDesc ray, RtHit h, float skyK, uint seed, inout uint rngSun, inout uint rngLamp,
                  inout uint stLampRays, inout uint stLampBlock, inout uint stNo)
{
    const RtInstanceRecord inst = Instances[h.inst];
    const RtGeometryRecord geom = Geometries[inst.geometryBase + h.geom];
    const float3 nObj = RtUnpackTriNormal(TriNormals[geom.triangleBase + h.prim]);
    float3 nHit = RtNormalToWorld(nObj, h.worldToObject);
    nHit = dot(nHit, ray.Direction) > 0.0 ? -nHit : nHit;            // two-sided + mirrored instances: face the ray
    const uint   matRow = inst.materialBase + h.geom;
    const float3 albedo = saturate(Materials[matRow].rgb);
    const float3 emission = max(MaterialEmission[matRow].rgb, 0.0);   // glowing surfaces: what the surface itself shows

    float3 E = skyK * (gGi2.x * RtShadeSH9(nHit));                    // sky at the hit (unoccluded)
    if (RtHas(RT_CF_SUN_AT_HIT) && gSunColor.w > 0.0 && gSun.x > 0.0)
    {
        const float ndl = dot(nHit, gSunDir.xyz);
        if (ndl > 0.0)
        {
            const float3 hitPos = ray.Origin + ray.Direction * h.t + nHit * gTrace.z;
            const float vis = RtHsSunShadowAt(hitPos, seed, rngSun, stNo);
            const float cloud = vis > 0.0 ? RtCloud(hitPos, RT_EXT_CLOUD_SUN_AT_HIT) : 1.0;   // 1.4: the sun's cloud cookie
            E += RtNonLampScale() * (gSun.x * gSunColor.rgb * (ndl * vis * cloud));
        }
    }
    if (LAMPS != 0u && RtHas(RT_CF_LAMPS))
    {
        const float3 hitPosL = ray.Origin + ray.Direction * h.t + nHit * gTrace.z;
        if (LAMPS == 2u) E += RtLampsAtHit(hitPosL, nHit, RtLampLum(E), seed, rngLamp, stLampRays, stLampBlock, stNo);
        else             E += RtLampsAtHitFew(hitPosL, nHit, RtLampLum(E), seed, rngLamp, stLampRays, stLampBlock, stNo);
    }
    return albedo * E + emission;
}

#endif // TOASTRT_HITSHADE_HLSLI
