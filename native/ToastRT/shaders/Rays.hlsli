// Rays.hlsli - every ray query of the kernels goes through here (the only place that calls TraceRayInline): instance masks
// per ray kind, and the stochastic test for alpha-tested (leaf) and glass geometry. Included by the kernels after
// Bindings.hlsli.
//
// Leaves and other alpha-tested geometry (built NON_OPAQUE, RT_SUB_ALPHA_TESTED) are resolved stochastically by the ray
// kinds whose RT_RF_* bit is set in gRay.x; every other kind culls them (CULL_NON_OPAQUE).
//   - RT_RF_* bit = 1 << kind (RT_RAY_SUN 0 .. RT_RAY_LAMP 4).
//   - opacity o = Materials[Instances[inst].materialBase + geom].a (the RT_MAT_OPACITY byte / 255; a row without a byte reads
//     1.0, the opaque default, and counts as 0.5) x gFoliage.x, clamped to [gFoliage.y, gFoliage.z].
//   - commit when hash(ray seed, instance, primitive) < o: deterministic per (ray, triangle), so a candidate reported twice
//     gets the same answer and N layers pass with (1 - o)^N. The ray seed mixes the caller's per-pixel seed with the ray's
//     direction bits and its kind, so the GI, AO and shadow rays of one pixel are independent.
//   - gFoliage.w > 0 ("Leaf distance (m)"): rays starting farther than this from the camera cull leaves; 0 = no limit.
// Masks: gMasks per kind (gMasks.x == 0 -> RT_INSTANCE_MASK for every kind).
// gMasks.x bits 0..7 = the primary sun ray, bits 8..15 = extra bits of the sun-at-hit rays (ToastRT.h RT_MASK_SUNLESS:
//   the game's sun skips its CullingMask layers as casters; our primary sun ray may too, while bounce light keeps those walls closed).
// Glass = non-opaque rows with a >= 2, resolved by the same stochastic test (RtCandidateOpacity) with the probability
//   1 - T x (1 - o_row) for the kinds in gRay.y; every other kind (and every kind with gRay.y = 0) passes it. So glass is
//   seen exactly where leaves are resolved (kind bit, leaf distance, GI leaf range) and is transparent elsewhere.
// 1.4 shadow-only rows (feature "shadow-only-rows", RT_MAT_SHADOW_ONLY; the game's ShadowsOnly shadow proxies):
//   Materials[row].a = -1 - o (o = the row's opacity byte / 255, 0 on an opaque row). Native makes every instance whose rows
//   all carry the flag non-opaque in the TLAS (FORCE_NON_OPAQUE), so its triangles reach the candidate loops below.
//   - Sun rays (RT_RAY_SUN, RT_RAY_SUNHIT) and light-shadow rays (RT_RAY_LAMP inside the light-shadow passes RT_PASS_TRACE_DIRECT
//     and RT_PASS_AREA) keep the row: an opaque row (o = 0) always commits, an alpha-tested one (o > 0) as a leaf of opacity o.
//   - GI, AO, reflection and lamp rays (every other kind / pass) skip it (never commit).
//   - A kind that culls leaves (CULL_NON_OPAQUE) would cull the proxies too: while the scene has shadow-only instances (native
//     sets RT_EXT_SHADOW_ONLY in gExtFlags.x) the keeping kinds trace without the cull and commit only opaque shadow-only rows.
//   - Bounce rays (RtTraceClosestSolid / RtTraceBlockedSolid) force leaves solid with RAY_FLAG_FORCE_OPAQUE; that also makes a
//     proxy solid for a GI bounce ray that sees leaves (known limit, bounces >= 2 only). Their sun-at-hit rays that cull leaves
//     keep the proxies like the other sun rays.
#ifndef TOASTRT_RAYS_HLSLI
#define TOASTRT_RAYS_HLSLI

#ifndef RT_EXT_SHADOW_ONLY
#define RT_EXT_SHADOW_ONLY 0x40u   // 1.4: gExtFlags.x bit 6, set by native while the scene has shadow-only instances
#endif
// Does this kind (in this pass) keep shadow-only rows? Sun rays always; lamp rays only in the light-shadow passes.
bool RtKeepsShadowOnly(uint kind)
{
    if (kind == RT_RAY_SUN || kind == RT_RAY_SUNHIT) return true;
    return kind == RT_RAY_LAMP && (gPass.x == RT_PASS_TRACE_DIRECT || gPass.x == RT_PASS_AREA);
}
// The scene has shadow-only instances and this kind keeps them: trace without CULL_NON_OPAQUE even when it culls leaves.
bool RtSeesShadowOnly(uint kind) { return (gExtFlags.x & RT_EXT_SHADOW_ONLY) != 0u && RtKeepsShadowOnly(kind); }
// A non-opaque candidate of a kind that culls leaves but keeps shadow-only rows: only an opaque shadow-only row commits.
bool RtShadowOnlySolid(uint inst, uint geom)
{
    const float a = Materials[Instances[inst].materialBase + geom].a;
    return a < 0.0 && a > -1.001;
}

struct RtHit { float t; uint inst; uint geom; uint prim; float3x4 worldToObject; };

// gMasks per kind; gMasks.x == 0 -> RT_INSTANCE_MASK for every kind.
uint RtRayMask(uint kind)
{
    if (gMasks.x == 0u) return RT_INSTANCE_MASK;
    switch (kind)
    {
    case RT_RAY_SUN:    return gMasks.x & 0xFFu;
    case RT_RAY_SUNHIT: return (gMasks.x | (gMasks.x >> 8u)) & 0xFFu;   // bits 8..15 = extra bits of the sun-at-hit rays
    case RT_RAY_GI:     return gMasks.y;
    case RT_RAY_AO:     return gMasks.z;
    default:            return gMasks.w;   // RT_RAY_LAMP
    }
}

// Does this ray resolve non-opaque (leaf) candidates?
bool RtRaySeesLeaves(RayDesc ray, uint kind)
{
    if ((gRay.x & (1u << kind)) == 0u) return false;
    if (gFoliage.w > 0.0)
    {
        const float3 d = ray.Origin - gCameraPos.xyz;
        if (dot(d, d) > gFoliage.w * gFoliage.w) return false;
    }
    return true;
}

uint RtRaySeed(uint seed, RayDesc ray, uint kind)
{
    const uint3 b = asuint(ray.Direction);
    return RtPcg(seed ^ RtPcg(b.x ^ (b.y * 0x9E3779B9u) ^ (b.z * 0x85EBCA6Bu) ^ (kind * 0xC2B2AE35u)));
}

float RtLeafOpacity(uint inst, uint geom)
{
    float a = Materials[Instances[inst].materialBase + geom].a;
    if (a < 0.0)                                   // shadow-only row (callers: light shafts, a light-shadow kind): kept
    {
        const float o = -1.0 - a;
        return o <= 0.0 ? 1.0 : clamp(o * gFoliage.x, gFoliage.y, gFoliage.z);
    }
    a = a >= 1.0 ? 0.5 : a;                       // alpha-tested geometry, row without an opacity byte -> 0.5
    return clamp(a * gFoliage.x, gFoliage.y, gFoliage.z);
}

// The chance that a ray of this kind stops on this non-opaque candidate (ToastRT.h RT_GLASS_*):
// leaf rows (a <= 1) as above; glass rows (a = 2 + o_row) 1 - T x (1 - o_row) for the kinds in gRay.y, 0 (pass) for the
// others, never the foliage scale / clamp. One row read per candidate.
float RtCandidateOpacity(uint inst, uint geom, uint kind)
{
    const float a = Materials[Instances[inst].materialBase + geom].a;
    if (a < 0.0)                                   // 1.4 shadow-only row: kept (opaque: 1, alpha-tested: as a leaf) or skipped
    {
        if (!RtKeepsShadowOnly(kind)) return 0.0;
        const float o = -1.0 - a;
        return o <= 0.0 ? 1.0 : clamp(o * gFoliage.x, gFoliage.y, gFoliage.z);
    }
    if (a >= 2.0)
    {
        if ((gRay.y & (1u << kind)) == 0u) return 0.0;
        const float T = float(gRay.y >> RT_GLASS_T_SHIFT) * (1.0 / 65535.0);
        return saturate(1.0 - T * (1.0 - saturate(a - 2.0)));
    }
    const float l = a >= 1.0 ? 0.5 : a;
    return clamp(l * gFoliage.x, gFoliage.y, gFoliage.z);
}

bool RtLeafCommit(uint raySeed, uint inst, uint prim, float o)
{
    const uint h = RtPcg(raySeed ^ (inst * 0x9E3779B9u) ^ (prim * 0x85EBCA6Bu));
    return float(h >> 8) * (1.0 / 16777216.0) < o;
}

// Closest hit. true = hit (h filled; inst = CommittedInstanceID = Instances row).
// GI leaf range: a GI ray that resolves leaves does so only over its first asfloat(gRay.w) metres (C# "GI leaf range (m)",
// 0 = whole ray); if that segment hits nothing, the same query object is re-traced over the rest with CULL_NON_OPAQUE (one
// RayQuery: a second object would cost registers in every ray). Biased brighter for crowns beyond the range.
// RtTraceClosestMask: RtTraceClosest with an explicit instance mask (RAIN reflection rays of near-mirror pixels drop
// RT_MASK_CHARACTER). RtTraceClosest(ray, kind, ...) = RtTraceClosestMask(ray, kind, RtRayMask(kind), ...).
bool RtTraceClosestMask(RayDesc ray, uint kind, uint mask, uint seed, inout uint stNonOpaque, out RtHit h)
{
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_CULL_BACK_FACING_TRIANGLES> q;
    bool leaves = RtRaySeesLeaves(ray, kind);
    const bool so = RtSeesShadowOnly(kind);        // 1.4: a kind that culls leaves still sees opaque shadow-only rows
    const float range = asfloat(gRay.w);
    const bool split = leaves && kind == RT_RAY_GI && range > ray.TMin && range < ray.TMax;
    RayDesc r = ray;
    if (split) r.TMax = range;
    const uint rs = RtRaySeed(seed, ray, kind);
    [loop] for (uint seg = 0u; seg < 2u; ++seg)
    {
        q.TraceRayInline(Scene, (leaves || so) ? RAY_FLAG_NONE : RAY_FLAG_CULL_NON_OPAQUE, mask, r);
        if (leaves)
        {
            while (q.Proceed())
            {
                if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
                {
                    stNonOpaque += 1u;
                    const uint inst = q.CandidateInstanceID();
                    if (RtLeafCommit(rs, inst, q.CandidatePrimitiveIndex(), RtCandidateOpacity(inst, q.CandidateGeometryIndex(), kind)))
                        q.CommitNonOpaqueTriangleHit();
                }
            }
        }
        else if (so)
        {
            while (q.Proceed())
            {
                if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE && RtShadowOnlySolid(q.CandidateInstanceID(), q.CandidateGeometryIndex()))
                    q.CommitNonOpaqueTriangleHit();
            }
        }
        else
        {
            while (q.Proceed()) { }
        }
        if (!split || seg == 1u || q.CommittedStatus() == COMMITTED_TRIANGLE_HIT) break;
        r.TMin = range; r.TMax = ray.TMax; leaves = false;
    }
    h.t = 0.0; h.inst = 0u; h.geom = 0u; h.prim = 0u; h.worldToObject = (float3x4)0;
    if (q.CommittedStatus() != COMMITTED_TRIANGLE_HIT) return false;
    h.t = q.CommittedRayT();
    h.inst = q.CommittedInstanceID();
    h.geom = q.CommittedGeometryIndex();
    h.prim = q.CommittedPrimitiveIndex();
    h.worldToObject = q.CommittedWorldToObject3x4();
    return true;
}
bool RtTraceClosest(RayDesc ray, uint kind, uint seed, inout uint stNonOpaque, out RtHit h)
{
    return RtTraceClosestMask(ray, kind, RtRayMask(kind), seed, stNonOpaque, h);
}

// Any hit with an explicit instance mask (the kind still decides the leaf and glass handling). true = blocked.
// Skinned characters: the direct-shadow rows of the player's own lights drop RT_MASK_LOCAL (Lights.hlsli RtDirectRowMask).
bool RtTraceBlockedMask(RayDesc ray, uint kind, uint mask, uint seed, inout uint stNonOpaque)
{
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_CULL_BACK_FACING_TRIANGLES> q;
    const bool leaves = RtRaySeesLeaves(ray, kind);
    const bool so = RtSeesShadowOnly(kind);        // 1.4: a kind that culls leaves still sees opaque shadow-only rows
    // A kind that culls leaves but keeps shadow-only rows used to walk EVERY non-opaque candidate (all leaf cards)
    // to find the few shadow-only rows. Now: opaque geometry first (non-opaque culled); then, only if that misses, the
    // non-opaque walk restricted to the instance-mask bits that carry shadow-only instances (native: extFlags.x bits 24..31).
    // Unchanged answer when those bits exclude RT_MASK_FOLIAGE; if a foliage instance is shadow-only the walk includes leaves.
    const uint soMask = so && !leaves ? (mask & (gExtFlags.x >> 24u)) : mask;
    q.TraceRayInline(Scene, ((leaves || (so && soMask == mask)) ? RAY_FLAG_NONE : RAY_FLAG_CULL_NON_OPAQUE) | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH,
                     mask, ray);
    if (!leaves && so && soMask != mask)
    {
        while (q.Proceed()) { }
        if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT || soMask == 0u) return q.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
        q.TraceRayInline(Scene, RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH, soMask, ray);
    }
    if (!leaves && so)
    {
        while (q.Proceed())
        {
            if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE && RtShadowOnlySolid(q.CandidateInstanceID(), q.CandidateGeometryIndex()))
            {
                q.CommitNonOpaqueTriangleHit();
                q.Abort();
            }
        }
    }
    else if (leaves)
    {
        const uint rs = RtRaySeed(seed, ray, kind);
        while (q.Proceed())
        {
            if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
            {
                stNonOpaque += 1u;
                const uint inst = q.CandidateInstanceID();
                if (RtLeafCommit(rs, inst, q.CandidatePrimitiveIndex(), RtCandidateOpacity(inst, q.CandidateGeometryIndex(), kind)))
                {
                    q.CommitNonOpaqueTriangleHit();
                    q.Abort();
                }
            }
        }
    }
    else
    {
        while (q.Proceed()) { }
    }
    return q.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
}
// Any hit with the kind's own mask. true = blocked.
bool RtTraceBlocked(RayDesc ray, uint kind, uint seed, inout uint stNonOpaque)
{
    return RtTraceBlockedMask(ray, kind, RtRayMask(kind), seed, stNonOpaque);
}

// ---- rays of the extra GI bounces (trace_gi.hlsl RtMbIndirect) ---------------------------------------------------------
// Alpha-tested geometry (leaves) is solid for them (RAY_FLAG_FORCE_OPAQUE: no stochastic leaf test, no any-hit work) when the
// kind would see leaves (RtRaySeesLeaves: gRay.x bit, leaf distance), else culled as for every other kind. A canopy is then a
// closed layer for bounce light (darker, never brighter, than the stochastic test) at a fraction of the leaf cost: the
// stochastic test on bounce rays roughly tripled the GI trace cost in forests.
uint RtSolidLeafFlags(RayDesc ray, uint kind)
{
    return RtRaySeesLeaves(ray, kind) ? RAY_FLAG_FORCE_OPAQUE : RAY_FLAG_CULL_NON_OPAQUE;
}
// Bounce rays force non-opaque geometry solid (leaves), which would turn window panes into walls; they skip the glass
// instances instead (RT_MASK_GLASS), i.e. glass is fully clear for bounce light.
// Door / lamp-fixture glass stays inside its own instance and is solid for bounce rays (small, inside the leaf range only).
uint RtMbRayMask(uint kind) { return RtRayMask(kind) & ~RT_MASK_GLASS; }
bool RtTraceClosestSolid(RayDesc ray, uint kind, out RtHit h)
{
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_CULL_BACK_FACING_TRIANGLES> q;
    q.TraceRayInline(Scene, RtSolidLeafFlags(ray, kind), RtMbRayMask(kind), ray);
    while (q.Proceed()) { }
    h.t = 0.0; h.inst = 0u; h.geom = 0u; h.prim = 0u; h.worldToObject = (float3x4)0;
    if (q.CommittedStatus() != COMMITTED_TRIANGLE_HIT) return false;
    h.t = q.CommittedRayT();
    h.inst = q.CommittedInstanceID();
    h.geom = q.CommittedGeometryIndex();
    h.prim = q.CommittedPrimitiveIndex();
    h.worldToObject = q.CommittedWorldToObject3x4();
    return true;
}
bool RtTraceBlockedSolid(RayDesc ray, uint kind)
{
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_CULL_BACK_FACING_TRIANGLES> q;
    const bool so = !RtRaySeesLeaves(ray, kind) && RtSeesShadowOnly(kind);   // 1.4: culls leaves, keeps opaque shadow-only rows
    const uint mb = RtMbRayMask(kind), soMask = so ? (mb & (gExtFlags.x >> 24u)) : mb;   // opaque first, then the shadow-only bits
    q.TraceRayInline(Scene, ((so && soMask == mb) ? RAY_FLAG_NONE : RtSolidLeafFlags(ray, kind)) | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH, mb, ray);
    if (so && soMask != mb)
    {
        while (q.Proceed()) { }
        if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT || soMask == 0u) return q.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
        q.TraceRayInline(Scene, RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH, soMask, ray);
    }
    while (q.Proceed())
    {
        if (so && q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE && RtShadowOnlySolid(q.CandidateInstanceID(), q.CandidateGeometryIndex()))
        {
            q.CommitNonOpaqueTriangleHit();
            q.Abort();
        }
    }
    return q.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
}

// Does any glass instance (RT_MASK_GLASS only) lie on the segment? Every glass triangle counts, both faces
// (FORCE_OPAQUE: no stochastic glass test). Debug view 42 (MatView.hlsli RtMatGlassInFront) and, since 1.5.1, CSSunApplySelect
// inside its band only (glass between the pixel and the sun keeps the game's mask).
bool RtTraceGlassOnly(RayDesc ray)
{
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_FORCE_OPAQUE | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
    q.TraceRayInline(Scene, RAY_FLAG_NONE, RT_MASK_GLASS, ray);
    while (q.Proceed()) { }
    return q.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
}

#endif // TOASTRT_RAYS_HLSLI
