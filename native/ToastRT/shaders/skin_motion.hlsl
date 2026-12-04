// skin_motion.hlsl - character motion vectors from the skinned BLAS (1.4, feature "skin-motion";
// pass 12 RT_PASS_SKIN_MOTION, t27 SkinPrevPos, u30 SkinMotionOut -> RT_SHARED_SKIN_MOTION).
// Native: Skin.cpp SkinMotionRecord, list A inside RT_STAGE_SCENE_UPDATE after the TLAS update (main view only, only with
// RT_FF_SKIN_MOTION and RT_EXT_SKIN_MOTION).
//
//   CSSkinMotion       frame root signature (RT_ROOTSIG), one thread per render pixel, gPass = (12, 0, valid slots, first pixel).
//                      1.4: only pixels whose depth point lies within the ray window of a valid slot's world box (t27
//                      header) trace; every other pixel is RT_SKM_NONE at once (the ray could not have matched a slot there).
//                      gPass.w = first pixel of the dispatch (x | y << 16): Skin.cpp dispatches only the rectangle that holds
//                      every valid slot's projected box plus the pixels where the previous pass may have left values (the
//                      rest of u30 holds RT_SKM_NONE already), and nothing at all when both are empty.
//                      The pixel's surface point comes from the depth (t0, the same reconstruction as CSPrepare). A short
//                      ray from the camera through that point (a window of +-RtSkmWindow(d) around it, mask
//                      RT_MASK_CHARACTER) finds the skin slot triangle under the pixel; the hit's barycentrics on the same
//                      triangle's PREVIOUS root-space positions (t27, written by CSSkinMotionStore last frame) and the slot's
//                      previous root-to-world give where that surface point was last frame. The point's displacement is
//                      added to the depth point (so a still pose gives exactly the camera motion) and both are projected
//                      unjittered (gWorldToClip / gPrevWorldToClip, as CSPrepare): u30 = curUV - prevUV (Unity's sign:
//                      current - previous, the game's motion-vector convention; RR's convention in CSPrepare is the
//                      negative). Every other pixel (sky, no hit, a slot without last-frame data, behind last frame's
//                      camera) gets RT_SKM_NONE: "no character motion here, keep the game's".
//   CSSkinMotionStore  own root signature (space 5, root descriptors only), one thread per triangle of one composition:
//                      its three root-space positions (12 B each, Skin.cpp's skinned position buffer via the composition's
//                      index list) -> the slot's region of the t27 buffer, for the next frame's CSSkinMotion.
//
// t27 SkinPrevPos layout (ByteAddressBuffer; Skin.cpp kSkmHeaderBytes / kSkmSlotBytes):
//   header, one 96-byte record per slot with last-frame data, packed: records 0 .. gPass.z - 1 (1.4; at most
//   RT_SKIN_MAX_SLOTS; only slots whose instance mask this frame has RT_MASK_CHARACTER, the only ones this pass's ray can hit):
//     uint4  x Instances row (CommittedInstanceID) of the slot
//            y first TriNormals row of the slot (Geometries[].triangleBase of its geometry 0 minus its local start)
//            z byte offset of the slot's triangle records in this buffer, w triangle count
//     float4 x3 the slot's previous root-to-world (rows 0..2, Unity's 3x4)
//     float4 x2 (1.4) world-space box (min.xyz, max.xyz) holding every triangle of the slot as the TLAS has it THIS
//            frame (CPU bound: palette sphere radii x bone matrices, + 2 cm), so a depth point farther than the ray window from
//            every box cannot match a slot: it is "no character" without a ray (the result is the same as with the ray)
//   triangle records: 36 bytes per local triangle t (float3 a, b, c in root space, the vertex order of the BLAS index list)
// u30 SkinMotionOut (RG16F, render size): float2 UV motion, or RT_SKM_NONE (65504, 65504) = not a character pixel.
//   CSSkinMotionMerge  own root signature (space 6, a 2-descriptor table), one thread per pixel: the FSR / FG motion copy M
//                      (u0) takes S (t0 = RT_SHARED_SKIN_MOTION) where RtSkinMotionValid(S), every other texel is not written
//                      (store only). Skin.cpp SkinMotionMergeFsr (Fsr.cpp calls it via g_skinMotionMerge, before the FSR dispatch).
// @entry CSSkinMotion
// @entry CSSkinMotionStore
// @entry CSSkinMotionMerge
#include "Bindings.hlsli"
#include "SkinMotion.hlsli"

// ---- CSSkinMotion -------------------------------------------------------------------------------------------------------
// The depth window of the matching ray: the game may draw a coarser LOD than our skinned LOD 0 (a few cm), and the depth
// carries the raster's own error; 3 cm + 0.5 % of the distance (4 cm at 2 m, 28 cm at 50 m).
float RtSkmWindow(float dist) { return 0.03 + 0.005 * dist; }

float3 RtSkmLoad3(uint off) { return asfloat(SkinPrevPos.Load3(off)); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSSkinMotion(uint3 id : SV_DispatchThreadID)
{
    const uint2 px = id.xy + uint2(gPass.w & 0xFFFFu, gPass.w >> 16);   // 1.4: the dispatch covers a pixel rectangle from here
    if (any(px >= RtSize())) return;
    float2 outv = RT_SKM_NONE;
    const float deviceDepth = InDepth[px];
    if (gPass.z != 0u && !RtIsSky(deviceDepth))
    {
        const float3 viewPos  = RtViewPos(px, deviceDepth);
        const float3 worldPos = RtWorldPos(viewPos);
        const float3 ro = gCameraPos.xyz;
        float3 dir = worldPos - ro;
        const float dist = length(dir);
        const float win = RtSkmWindow(dist);
        bool nearSlot = false;   // 1.4: the depth point within the window of a valid slot's box (else no ray: NONE)
        [loop] for (uint k = 0u; k < gPass.z && !nearSlot; ++k)
        {
            const uint b = k * RT_SKM_HEADER_STRIDE + 64u;
            const float3 lo = asfloat(SkinPrevPos.Load3(b)) - win, hi = asfloat(SkinPrevPos.Load3(b + 16u)) + win;
            nearSlot = all(worldPos >= lo) && all(worldPos <= hi);
        }
        if (nearSlot && dist > 1.0e-4)
        {
            dir /= dist;
            RayDesc r;
            r.Origin = ro; r.Direction = dir; r.TMin = max(dist - win, 0.0); r.TMax = dist + win;
            RayQuery<RAY_FLAG_FORCE_OPAQUE | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> q;
            q.TraceRayInline(Scene, RAY_FLAG_NONE, RT_MASK_CHARACTER, r);
            q.Proceed();
            if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
            {
                const uint inst = q.CommittedInstanceID();
                uint s = 0xFFFFFFFFu;
                [loop] for (uint k = 0u; k < gPass.z; ++k)   // the packed records (no other slot can be hit by this ray)
                    if (SkinPrevPos.Load(k * RT_SKM_HEADER_STRIDE) == inst) { s = k; break; }
                if (s != 0xFFFFFFFFu)
                {
                    const uint4 h = SkinPrevPos.Load4(s * RT_SKM_HEADER_STRIDE);
                    const RtGeometryRecord geom = Geometries[Instances[inst].geometryBase + q.CommittedGeometryIndex()];
                    const uint lt = geom.triangleBase + q.CommittedPrimitiveIndex() - h.y;   // local triangle of the composition
                    if (lt < h.w)
                    {
                        const uint o = h.z + lt * 36u;
                        const float3 a = RtSkmLoad3(o), b = RtSkmLoad3(o + 12u), c = RtSkmLoad3(o + 24u);
                        const float2 bc = q.CommittedTriangleBarycentrics();
                        const float3 pl = a * (1.0 - bc.x - bc.y) + b * bc.x + c * bc.y;
                        const uint ro0 = s * RT_SKM_HEADER_STRIDE + 16u;
                        const float3x4 prevRoot = float3x4(asfloat(SkinPrevPos.Load4(ro0)), asfloat(SkinPrevPos.Load4(ro0 + 16u)),
                                                           asfloat(SkinPrevPos.Load4(ro0 + 32u)));
                        const float3 prevHit = mul(prevRoot, float4(pl, 1.0));
                        const float3 curHit  = ro + dir * q.CommittedRayT();
                        const float3 prevPos = worldPos + (prevHit - curHit);      // the depth point, moved as its surface moved
                        const float2 curUv  = RtProjectUv(gWorldToClip, worldPos);
                        const float4 prevC  = mul(gPrevWorldToClip, float4(prevPos, 1.0));
                        if (prevC.w > 1.0e-5)
                        {
                            const float2 mv = curUv - RtNdcToUv(prevC.xy / prevC.w);
                            if (all(isfinite(mv)) && all(abs(mv) < RT_SKM_LIMIT)) outv = mv;
                        }
                    }
                }
            }
        }
    }
    SkinMotionOut[px] = outv;
}

// ---- CSSkinMotionStore --------------------------------------------------------------------------------------------------
#define RT_ROOTSIG_SKM "RootConstants(num32BitConstants=4, b0, space=5), SRV(t0, space=5), SRV(t1, space=5), UAV(u0, space=5)"
cbuffer SkmC : register(b0, space5) { uint4 gSkm; };   // x triangle count, y byte offset of the slot's records in Out, z w 0
ByteAddressBuffer   SkmStatic : register(t0, space5);  // the composition: indices (3 x uint per triangle, BLAS order) first
ByteAddressBuffer   SkmPos    : register(t1, space5);  // skinned positions in root space (12 B per vertex), this frame
RWByteAddressBuffer SkmOut    : register(u0, space5);  // the t27 buffer

[RootSignature(RT_ROOTSIG_SKM)]
[numthreads(64, 1, 1)]
void CSSkinMotionStore(uint3 id : SV_DispatchThreadID)
{
    const uint t = id.x;
    if (t >= gSkm.x) return;
    const uint3 i = SkmStatic.Load3(t * 12u);
    const uint o = gSkm.y + t * 36u;
    SkmOut.Store3(o,       SkmPos.Load3(i.x * 12u));
    SkmOut.Store3(o + 12u, SkmPos.Load3(i.y * 12u));
    SkmOut.Store3(o + 24u, SkmPos.Load3(i.z * 12u));
}

// ---- CSSkinMotionMerge --------------------------------------------------------------------------------------------------
#define RT_ROOTSIG_SKMM "RootConstants(num32BitConstants=4, b0, space=6), " \
                        "DescriptorTable(SRV(t0, space=6, flags=DATA_VOLATILE), UAV(u0, space=6, flags=DATA_VOLATILE))"
cbuffer SkmmC : register(b0, space6) { uint4 gSkmm; };   // xy size, zw 0
Texture2D<float2>   SkmmSrc : register(t0, space6);      // RT_SHARED_SKIN_MOTION (or the self-check pattern)
RWTexture2D<float2> SkmmDst : register(u0, space6);      // the motion copy FSR / FG read (R16G16_FLOAT)

[RootSignature(RT_ROOTSIG_SKMM)]
[numthreads(8, 8, 1)]
void CSSkinMotionMerge(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= gSkmm.xy)) return;
    const float2 m = SkmmSrc[id.xy];
    if (RtSkinMotionValid(m)) SkmmDst[id.xy] = m;
}
