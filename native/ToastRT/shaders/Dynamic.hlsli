// Dynamic.hlsli - motion-vector correction for the first-person view model. Included after Bindings.hlsli.
// RT_CF_FP_MOTION (C# "First-person motion fix", off by default): pixels nearer than gDyn.x metres (0.7: the local player's
// arms and weapon, drawn within ~1 m) move with the camera, so their screen position does not change from one frame to the
// next: motion = 0 (rg = prevUV - curUV = 0, b = prevZ - curZ = 0). Our motion vectors are otherwise camera-only (the
// static-scene reprojection), which smears RR's history on the weapon while turning.
// 1.4 (feature "stencil-mask"): with RT_EXT_STENCIL_FP_MOTION the "hands" pixels come from the game's stencil as
// C# wrote it into t26 StencilMask (RT_SHARED_STENCIL: 0 none, 0.5 character, 1 hands; hands = >= 0.75) instead of the depth
// rule, and the fix runs with that bit alone (the C# test setting) or with RT_CF_FP_MOTION. Native sets the bit only on frames
// with RT_FF_STENCIL and the texture present (Frame.cpp ExtTake). Without the bit: exactly the 1.3 rule.
#ifndef TOASTRT_DYNAMIC_HLSLI
#define TOASTRT_DYNAMIC_HLSLI

float4 RtFpMotionFix(uint2 px, float3 viewPos, float4 motion)
{
    if (RtExt(RT_EXT_STENCIL_FP_MOTION))
        return StencilMask[px] >= 0.75 ? float4(0.0, 0.0, 0.0, motion.w) : motion;
    if (RtHas(RT_CF_FP_MOTION) && -viewPos.z < gDyn.x) return float4(0.0, 0.0, 0.0, motion.w);
    return motion;
}

#endif // TOASTRT_DYNAMIC_HLSLI
