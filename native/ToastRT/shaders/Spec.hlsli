// Spec.hlsli - the material spec table at ray hits (1.4, feature "material-spec").
//
// t24 MaterialSpec (StructuredBuffer<float4>, Bindings.hlsli): one row per global material row, rgb = specular F0 (linear),
// a = smoothness 0..1, both from the game's material properties (smoothness = _SpecMap.r x _Specularness,
// F0 = _MainTex.a x _Glossness x fs x _SpecColor - the property names are swapped against their meaning). C# fills it through
// export 53 RtSceneSetMaterialSpec (Scene.cpp); a row never set, and every row without a table (null view), reads 0.
// The table is used only while gExtFlags.x has RT_EXT_SPEC_TABLE (strength asfloat(gExtFlags.y)); without the bit every
// function here returns 0 and nothing changes (trace_refl.hlsl skips its specular term).
//
// Interface (the only thing other kernels may use):
//   float4 RtHitSpec(uint matRow)
//     matRow:  the hit's global material row (inst.materialBase + GeometryIndex()).
//     returns: rgb = specular F0 (linear), a = smoothness 0..1 of that row; 0 = no entry (no table, row not set, or
//              RT_EXT_SPEC_TABLE off).
//   float4 RtDebugHitSpec(uint2 px)
//     px:      the pixel of debug view 36 (RT_DEBUG_HIT_SPEC).
//     returns: the colour the composite shows, frame space (rgb, a = 1); 0 = nothing to show. The material row of the primary
//              surface comes from a camera ray to the pixel's depth (the RT_RAY_GI kind: shadow-only rows are skipped, as the
//              camera never draws them). Left half of the screen: F0 as stored by the game (sRGB-encoded linear F0: a
//              dielectric 0.04 shows as 0.22 grey, metals bright); right half: smoothness as grey. Rows without data and the
//              sky: 0. Shown regardless of RT_EXT_SPEC_TABLE (the view shows the table, not its use).
// Include after Bindings.hlsli (and Rays.hlsli, which this file includes itself).
#ifndef TOASTRT_SPEC_HLSLI
#define TOASTRT_SPEC_HLSLI
#include "Rays.hlsli"

// The table row itself (no gate): 0 without a table or for a row never set.
float4 RtSpecRow(uint matRow) { return MaterialSpec[matRow]; }

bool RtSpecOn() { return (gExtFlags.x & RT_EXT_SPEC_TABLE) != 0u && asfloat(gExtFlags.y) > 0.0; }

float4 RtHitSpec(uint matRow)
{
    if (!RtSpecOn()) return 0.0;
    const float4 s = RtSpecRow(matRow);
    return float4(saturate(s.rgb), saturate(s.a));   // the table is clamped by native; saturate also drops NaN
}

float4 RtDebugHitSpec(uint2 px)
{
    if (any(px >= RtSize())) return 0.0;
    const float deviceDepth = InDepth[px];
    if (RtIsSky(deviceDepth)) return 0.0;
    const float3 P = RtWorldPos(RtViewPos(px, deviceDepth));
    const float3 toP = P - gCameraPos.xyz;
    const float dist = length(toP);
    if (!(dist > 1.0e-3)) return 0.0;
    RayDesc ray;
    ray.Origin    = gCameraPos.xyz;
    ray.Direction = toP / dist;
    ray.TMin      = 0.0;
    ray.TMax      = dist * 1.01 + 0.05;
    uint stNo = 0u;
    RtHit h;
    if (!RtTraceClosest(ray, RT_RAY_GI, RtRngInit(px, 16u), stNo, h)) return 0.0;
    const float4 s = RtSpecRow(Instances[h.inst].materialBase + h.geom);
    if (all(s == 0.0)) return 0.0;
    const float3 c = px.x < RtSize().x / 2u ? RtLinearToSrgb(saturate(s.rgb)) : saturate(s.a).xxx;
    return float4(c, 1.0);
}

#endif // TOASTRT_SPEC_HLSLI
