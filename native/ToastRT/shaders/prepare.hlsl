// prepare.hlsl - the first kernel of the frame (W x H, list A): device depth + G-buffer -> the five denoiser guide textures
// and our own camera motion vectors (EFT writes its motion vectors only after lighting, too late for us).
// Contract: shaders/Bindings.hlsli (registers, encodings). Nothing global is added here.
// @entry CSPrepare
// @entry CSPrepareDyn
#include "Bindings.hlsli"
#include "Rays.hlsli"      // the only TraceRayInline
#include "Lights.hlsli"    // lamps + indoor factor
#include "Dynamic.hlsli"   // first-person motion fix

// Denoiser history-reset hint for short-lived dynamic lights, in its own kernel CSPrepareDyn, which native dispatches
// instead of CSPrepare only on frames with hint rows (gReserved0.y > 0), so CSPrepare and every other kernel pay nothing
// when it is unused. FSR Ray Regeneration has no reactive / transparency / history-rejection mask (ffx_denoiser.h
// ffxDispatchDescDenoiser; per-pixel inputs are linear depth, motion (rg uv, b depth delta), normals (a = material type),
// albedos; RESET is whole-frame): a light that exists for 1-3 frames is accumulated late and dim, then fades out of the
// history (ghost). C# submits gReserved0.y hint spheres (pos, range) right after this frame's gLights.x light rows: short
// lights on the frame they appear and on the frame after they end. Inside a sphere the pixel's reprojection is made invalid
// through the documented levers, gReserved0.z mode bits (0 = 3):
//   1 = previous uv off screen (motion rg = -4: no history texel; prepare's fast-turn path relies on the same behaviour)
//   2 = depth delta 1000 m (b): fails RR's "disocclusion threshold used for depth comparisons during temporal reprojection"
//   4 = material type 3 (normals.a): RR "will reject mixing between two pixels if their material IDs do not match"
// Cost: the spheres are loaded once per group into groupshared memory (one row per thread, one barrier) and each pixel
// tests them after its world position is known (ALU + LDS broadcast reads). At most RT_HINT_MAX = 8 rows
// (C# RtDynamicLights.MaxHints): the cost grows with the count, 8 covers a burst of flashes.
#define RT_HINT_MAX 8u
groupshared float4 gsHint[RT_HINT_MAX];   // xyz centre, w radius^2

void RtPrepare(uint2 px, const bool dyn, uint nHint)
{
    if (any(px >= RtSize())) return;

    const float deviceDepth = InDepth[px];
    if (RtIsSky(deviceDepth))
    {
        // Sky: outside RR's linearDepthBounds -> passthrough; every other guide zero (as the AMD sample clears them).
        LinearDepthOut[px]    = RT_SKY_LINEAR_DEPTH;
        MotionOut[px]         = 0.0;
        NormalsOut[px]        = 0.0;
        DiffuseAlbedoOut[px]  = 0.0;
        SpecularAlbedoOut[px] = 0.0;
        return;
    }

    // Position: jittered inverse projection (the depth was rendered jittered), then world.
    const float3 viewPos  = RtViewPos(px, deviceDepth);              // Unity view space, z < 0 in front
    const float3 worldPos = RtWorldPos(viewPos);

    // Camera motion (exact for a static scene): rg = prevUV - curUV, both unjittered, so the jitter cancels.
    const float2 curUv  = RtProjectUv(gWorldToClip, worldPos);
    const float4 prevC  = mul(gPrevWorldToClip, float4(worldPos, 1.0));
    // Behind last frame's camera (fast turn): no valid history -> point the history off screen (RR: disocclusion).
    const float2 prevUv = prevC.w > 1.0e-5 ? RtNdcToUv(prevC.xy / prevC.w) : float2(-1.0, -1.0);
    float2 mv = prevUv - curUv;
    if (RtHas(RT_CF_MV_FLIP_Y)) mv.y = -mv.y;

    // Linear depth and its delta (b = prevZ - curZ), in the same sign convention (RT_CF_DEPTH_SIGN: +|z| for both).
    const float prevZ = mul(gPrevWorldToView, float4(worldPos, 1.0)).z;
    const float zSign = RtHas(RT_CF_DEPTH_SIGN) ? -1.0 : 1.0;
    const float linZ  = viewPos.z * zSign;
    const float dz    = (prevZ - viewPos.z) * zSign;

    // G-buffer: GB0 rgb albedo / a occlusion, GB1 rgb F0 / a smoothness, GB2 rgb world normal * 0.5 + 0.5.
    const float4 gb0 = InGBuffer0[px];
    const float4 gb1 = InGBuffer1[px];
    const float3 nRaw = InGBuffer2[px].rgb * 2.0 - 1.0;
    const float3 toCam = -mul((float3x3)gViewToWorld, viewPos);      // camera - world, from the matrices only
    const float3 V = normalize(toCam);
    const float nLen2 = dot(nRaw, nRaw);
    const float3 N = nLen2 > 1.0e-8 ? nRaw * rsqrt(nLen2) : V;       // degenerate normal (cleared GB2): face the camera

    // RR's normals roughness channel and RtEnvBrdfApprox (Karis' fit) both take perceptual roughness 1 - smoothness, as
    // AMD's sample stores it (not the squared GGX roughness).
    const float perceptual = 1.0 - saturate(gb1.a);
    const float NdotV      = saturate(dot(N, V));

    float4 motion = float4(mv, dz, 0.0);
    motion = RtFpMotionFix(px, viewPos, motion);                     // first-person motion fix (unchanged unless RT_CF_FP_MOTION)
    float matType = 0.0;
    if (dyn)                                                         // compiled into CSPrepareDyn only
    {
        bool hinted = false;
        for (uint h = 0u; h < nHint; ++h) { const float3 d = worldPos - gsHint[h].xyz; hinted = hinted || dot(d, d) < gsHint[h].w; }
        const uint hintMode = (gReserved0.z & 0xFFu) == 0u ? 3u : (gReserved0.z & 0xFFu);   // bits 16..31: area records
        if (hinted && (hintMode & 1u)) motion.xy = float2(-4.0, -4.0);
        if (hinted && (hintMode & 2u)) motion.z = 1000.0;
        if (hinted && (hintMode & 4u)) matType = 1.0;                // material type 3 (a = 3/3)
    }
    LinearDepthOut[px]    = linZ;
    MotionOut[px]         = motion;
    NormalsOut[px]        = float4(RtOctEncode(N), perceptual, matType); // b = perceptual roughness; a = material type 0 (hint mode 4: 3)
    DiffuseAlbedoOut[px]  = float4(sqrt(saturate(gb0.rgb)), saturate(gb0.a));
    SpecularAlbedoOut[px] = float4(sqrt(RtEnvBrdfApprox(saturate(gb1.rgb), perceptual, NdotV)), 0.0);
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSPrepare(uint3 id : SV_DispatchThreadID)
{
    RtPrepare(id.xy, false, 0u);
}

// CSPrepare + the history-reset hint (dispatched only on frames with hint rows)
[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSPrepareDyn(uint3 id : SV_DispatchThreadID, uint gi : SV_GroupIndex)
{
    const uint nHint = min(gReserved0.y, RT_HINT_MAX);              // uniform; before any return (barrier)
    if (gi < nHint) { const RtLightGpu L = Lights[gLights.z + gLights.x + gi]; gsHint[gi] = float4(L.pos, L.range * L.range); }
    GroupMemoryBarrierWithGroupSync();
    RtPrepare(id.xy, true, nHint);
}
