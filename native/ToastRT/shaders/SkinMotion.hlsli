// SkinMotion.hlsli - character motion vectors from the skinned BLAS (1.4, feature "skin-motion").
// The pass itself is skin_motion.hlsl (RT_PASS_SKIN_MOTION); composite.hlsl calls
// RtDebugSkinMotion for debug view 38 (RT_DEBUG_SKIN_MOTION).
//
// Interface (the only thing other kernels may use):
//   float4 RtDebugSkinMotion(uint2 px)
//     px:      the pixel of debug view 38.
//     returns: the colour the composite shows: r = |x motion|, g = |y motion| in render pixels / 10 (1.0 = 10 px per frame,
//              "x 10" of a 1-px motion), b = 0.15 on every pixel the pass matched to a skin slot (so a still character shows
//              blue), a = 1 there; 0 everywhere else, and 0 on frames without RT_EXT_SKIN_MOTION (u30 is a null view then).
//   bool RtSkinMotionValid(float2 m): m is a motion value (not RT_SKM_NONE).
// u30 SkinMotionOut values: UV motion current - previous (Unity's sign), or RT_SKM_NONE = (65504, 65504) (largest finite
// half): "no character here, keep the game's motion". Consumers test |x| < RT_SKM_LIMIT.
// Include after Bindings.hlsli.
#ifndef TOASTRT_SKINMOTION_HLSLI
#define TOASTRT_SKINMOTION_HLSLI

#define RT_SKM_NONE           float2(65504.0, 65504.0)
#define RT_SKM_LIMIT          1000.0                   // |UV motion| below this = a value (a whole screen is 1.0)
#define RT_SKM_SLOTS          48u                      // = RT_SKIN_MAX_SLOTS (most header records in t27)
#define RT_SKM_HEADER_STRIDE  96u                      // bytes per header record (Skin.cpp kSkmSlotBytes; 64 before 1.4)

bool RtSkinMotionValid(float2 m) { return all(abs(m) < RT_SKM_LIMIT); }

float4 RtDebugSkinMotion(uint2 px)
{
    if (!RtExt(RT_EXT_SKIN_MOTION)) return 0.0;
    const float2 m = SkinMotionOut[px];
    if (!RtSkinMotionValid(m)) return 0.0;
    const float2 pxMotion = abs(m) * float2(RtSize());
    return float4(saturate(pxMotion * 0.1), 0.15, 1.0);
}

#endif // TOASTRT_SKINMOTION_HLSLI
