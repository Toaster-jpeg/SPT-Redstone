// shafts.hlsl - light shafts (list B, stage RT_STAGE_TRACE_SHAFTS = 15, only on frames with RT_LIGHTF_SHAFT rows).
//   CSShaftMaps : one thread per map texel (S x S per row, z = row): the distance from the light to the first occluder along
//                 the texel's ray into u24. The lamp ray mask without glass instances (glass never stops a shaft); leaves
//                 resolved stochastically like the sun's rays (fixed seed per light, so the map is stable over frames);
//                 rays start `hardness` metres out (the lamp's own housing) and end at the range.
//   CSShaftMarch: one thread per pixel of the volume buffer ((W / f) x (H / f)) -> u23: the single-scattered light of every
//                 shaft row along the pixel's camera ray (Shafts.hlsli), summed.
// gPass.z = S (map texels per slot side). Contract: Bindings.hlsli (u23, u24), include/ToastRT.h "light shafts".
// @entry CSShaftMaps
// @entry CSShaftMarch
// @entry CSShaftMerge
#include "Bindings.hlsli"
#include "Rays.hlsli"
#include "Lights.hlsli"
#include "ShaftCommon.hlsli"
#include "Shafts.hlsli"

// Closest occluder for a shaft map texel. Glass candidates (Materials.a >= 2) never commit; leaf candidates commit with the
// foliage opacity when the sun's rays see leaves (gRay.x RT_RF_SUN, leaf distance from the camera); else leaves are culled.
float RtShaftMapTrace(RayDesc ray, uint seed)
{
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_CULL_BACK_FACING_TRIANGLES> q;
    const bool leaves = RtRaySeesLeaves(ray, RT_RAY_SUN);
    const uint mask = RtRayMask(RT_RAY_LAMP) & ~RT_MASK_GLASS;
    q.TraceRayInline(Scene, leaves ? RAY_FLAG_NONE : RAY_FLAG_CULL_NON_OPAQUE, mask, ray);   // no leaves: no glass either (passes)
    const uint rs = RtRaySeed(seed, ray, RT_RAY_SUN);
    while (q.Proceed())
    {
        if (q.CandidateType() != CANDIDATE_NON_OPAQUE_TRIANGLE) continue;
        const uint inst = q.CandidateInstanceID();
        const float a = Materials[Instances[inst].materialBase + q.CandidateGeometryIndex()].a;
        if (a >= 2.0 || !leaves) continue;                                       // glass; leaves this ray does not see
        if (RtLeafCommit(rs, inst, q.CandidatePrimitiveIndex(), RtLeafOpacity(inst, q.CandidateGeometryIndex())))
            q.CommitNonOpaqueTriangleHit();
    }
    return q.CommittedStatus() == COMMITTED_TRIANGLE_HIT ? q.CommittedRayT() : RT_SHAFT_NONE;
}

// 1.4: can the march read map texel `dir` of row s this frame? The march reads the map only at points it
// samples (Shafts.hlsli RtShaftRowInScatter): on camera rays through volume-pixel centres, so inside the four side planes of
// the unjittered view frustum (RtShaftViewRay's own model: |x| <= -z / |m00|, |y| <= -z / |m11| in view space), and less than
// `range` from the light (the falloff is 0 beyond, and the sample is skipped before RtShaftVis). Such a point reads the
// texel only if its direction lies within the texel's bilinear footprint (1.5 texels from its centre; angle <= tanFoot, the
// footprint radius in map tangent units). Those points lie in the truncated cone around `dir` (apex at the light, axial
// length range, half-angle tan = tanFoot), which is the convex hull of the apex and the disc at distance range: a plane
// rejects the cone when both its value at the apex and its maximum over the disc rim lie outside (with a 2 cm margin).
// A texel no side plane rejects is traced as before; a rejected one is never read: bit-identical shafts, fewer map rays for
// lamps beside or behind the camera.
bool RtShaftTexelSeen(RtShaft s, float3 dir, float tanFoot)
{
    const float3 a = mul(gWorldToView, float4(s.pos, 1.0)).xyz;          // the light, view space
    const float3 d = mul((float3x3)gWorldToView, dir);                    // the texel direction, view space (rigid)
    const float  r = s.range, rad = r * tanFoot;
    const float3 c = a + r * d;                                            // the disc centre
    const float  sx = abs(gViewToClip._m00), sy = abs(gViewToClip._m11);
    const float3 nrm[4] = { float3(-sx, 0.0, -1.0), float3(sx, 0.0, -1.0), float3(0.0, -sy, -1.0), float3(0.0, sy, -1.0) };
    [unroll] for (uint k = 0u; k < 4u; ++k)
    {
        const float3 n = nrm[k];                                           // inside: dot(n, v) >= 0
        const float margin = 0.02 * length(n);
        const float3 np = n - dot(n, d) * d;                               // n across the cone axis
        if (dot(n, a) < -margin && dot(n, c) + rad * length(np) < -margin) return false;
    }
    return true;
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSShaftMaps(uint3 id : SV_DispatchThreadID)
{
    const uint S = gPass.z, row = id.z;
    if (id.x >= S || id.y >= S || row >= RtShaftCount() || row >= RtShaftSlots(S)) return;
    const RtLightGpu L = Lights[RtShaftFirst() + row];
    if ((L.typeFlags & RT_LIGHTF_SHAFT) == 0u) return;
    const RtShaft s = RtShaftLoad(L);
    const uint2 at = RtShaftSlotOrigin(row, S) + id.xy;
    float3 dir;
    if (!RtShaftMapDir(s, id.xy, S, dir)) { ShaftMaps[at] = RT_SHAFT_NONE; return; }
    float d = RT_SHAFT_NONE;
    // footprint radius in tangent units: 2 texels (1.5 + margin); spot: a texel is 2 tanMap / S, cube face: 2 / floor(S / 3)
    const float tanFoot = 2.0 * (s.spot ? 2.0 * s.tanMap / float(S) : 2.0 / float(S / 3u));
    if (s.range > s.gap + 1.0e-3 && RtShaftTexelSeen(s, dir, tanFoot))
    {
        RayDesc ray;
        ray.Origin = s.pos + dir * s.gap;
        ray.Direction = dir;
        ray.TMin = 0.0;
        ray.TMax = s.range - s.gap;
        const float t = RtShaftMapTrace(ray, RtPcg(L.cookie * 0x9E3779B9u + 0x32u));
        d = t < RT_SHAFT_NONE ? min(t + s.gap, RT_SHAFT_NONE) : RT_SHAFT_NONE;
    }
    ShaftMaps[at] = d;
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSShaftMarch(uint3 id : SV_DispatchThreadID)
{
    const uint2 vs = RtShaftSize();
    if (any(id.xy >= vs)) return;
    const uint  code = RtShaftResCode();
    const float depth = code == 1u ? RtShaftQuarterDepth(id.xy) : RtShaftHalfDepth(id.xy, vs);   // the game's volume depth
    const RtShaftView view = RtShaftViewRay(id.xy, vs, depth);
    const float xi = RtShaftDither(id.xy);                                    // one offset per pixel, shared by all rows
    const uint  S = gPass.z, slots = RtShaftSlots(S), rows = RtShaftCount(), first = RtShaftFirst();
    const float strength = RtShaftStrength();
    float3 rgb = 0.0;
    [loop] for (uint i = 0u; i < rows; ++i)
        rgb += RtShaftRowInScatter(Lights[first + i], i, i < slots && strength > 0.0, strength, S, view, xi);
    // Output contract: rgb finite and >= 0 (added to the game's volume buffer), alpha 1, or the depth replica for code 3.
    ShaftsOut[id.xy] = float4(min(rgb, RT_SHAFT_HALF_MAX), code == 3u ? depth : 1.0);
}

// shafts-merge (list C, lights.w bit 30): the game's volume buffer (u28, copied in by C# before FRAME_END, alpha = the game's
// transmittance) plus this frame's shafts (u23, gPass.z bit 0: list B drew them; else only the game's), written into u23, which
// C# copies back over the game's buffer after FRAME_END. An exact add with the game's own volumetric lights present, without
// the game's Hidden/BlitAdd (its once-per-frame GrabPass would break the game's composite).
[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSShaftMerge(uint3 id : SV_DispatchThreadID)
{
    const uint2 vs = RtShaftSize();
    if (any(id.xy >= vs)) return;
    const float4 game = ShaftsGame[id.xy];
    const float3 ours = (gPass.z & 1u) != 0u ? min(max(ShaftsOut[id.xy].rgb, 0.0), 64.0) : 0.0;
    ShaftsOut[id.xy] = float4(game.rgb + ours, game.a);
}
