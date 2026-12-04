// sunshafts.hlsl - sun shafts (SunShafts.hlsli): three kernels in list B inside stage RT_STAGE_TRACE_SHAFTS, after the lamp
// shafts (shafts.hlsl), only on frames with the sun row.
//   CSSunState : one thread: the quantised sun basis, this frame's map window and whether every cell must be re-traced (u26).
//   CSSunMap   : one thread per map texel (N x N): re-traces the texel's world cell when needed (u25).
//   CSSunMarch : one thread per pixel of the game's volume buffer (W/2 x H/2, or W/4 x H/4): single-scatter march with the
//                game's dither and depth rule, the game's fog transmittance, our own (thin) extinction, Henyey-Greenstein phase and
//                the soft cap; writes u23 (gPass.y RT_PASS_Y_SUN_ADD: adds to this frame's lamp shafts).
// gPass: x = RT_PASS_SUNSHAFTS, y bit 1 = add to the lamp shafts, z bit 0 = full re-trace (set by native: new resources,
// no sun on the previous frame, a new scene).
// @entry CSSunState
// @entry CSSunMap
// @entry CSSunMarch
#include "Bindings.hlsli"
#include "Rays.hlsli"
#include "Lights.hlsli"
#include "Shafts.hlsli"
#include "SunShafts.hlsli"
#include "Clouds.hlsli"    // 1.4: the sun's cloud cookie along the march (RT_EXT_CLOUD_SHAFTS)

[RootSignature(RT_ROOTSIG)]
[numthreads(1, 1, 1)]
void CSSunState(uint3 id : SV_DispatchThreadID)
{
    if (!RtSunOn()) return;
    const RtSun p = RtSunLoad();
    int2 epoch;
    const float3 s = RtSunQuantise(Lights[RtSunRow()].dir, epoch);
    const float3 R = RtSunRight(s), U = cross(s, R);
    const float tau = 2.0 * p.half / float(p.N);
    const int2 org = int2(floor(float2(dot(gCameraPos.xyz, R), dot(gCameraPos.xyz, U)) / tau)) - int(p.N / 2u);
    const bool valid = SunState.Load(20) == RT_SUN_STATE_MAGIC;
    const uint epochBits = (uint(epoch.x) & 0xFFFFu) | (uint(epoch.y) << 16);   // |steps| < 1441: 16 bits each
    const float c = dot(gCameraPos.xyz, s), c0Old = asfloat(SunState.Load(28));
    const bool full = (gPass.z & 1u) != 0u || !valid || SunState.Load(24) != epochBits ||
                      SunState.Load(56) != asuint(tau) || SunState.Load(60) != p.N || !(abs(c - c0Old) <= RT_SUN_REANCHOR * p.top);
    const float c0 = full ? c : c0Old;
    const int2 prev = full ? org : asint(SunState.Load2(0));
    // Room dust needs a ceiling: the game's Environment flag (I_cam) follows its IndoorTrigger volumes (audio / exposure
    // zones), which also cover open yards. The camera counts as indoors only under opaque geometry straight above it.
    RayDesc up;
    up.Origin = gCameraPos.xyz + float3(0.0, 0.05, 0.0); up.Direction = float3(0.0, 1.0, 0.0); up.TMin = 0.0; up.TMax = RT_SUN_COVER_M;
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_CULL_NON_OPAQUE | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
    q.TraceRayInline(Scene, RAY_FLAG_NONE, RtRayMask(RT_RAY_SUN), up);
    q.Proceed();
    const bool covered = q.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
    SunState.Store2(0, asuint(org));
    SunState.Store2(8, asuint(prev));
    SunState.Store(16, (full ? 1u : 0u) | (covered ? 2u : 0u));
    SunState.Store(20, RT_SUN_STATE_MAGIC);
    SunState.Store(24, epochBits);
    SunState.Store(28, asuint(c0));
    SunState.Store3(32, asuint(s));
    SunState.Store3(44, asuint(R));
    SunState.Store(56, asuint(tau));
    SunState.Store(60, p.N);
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSSunMap(uint3 id : SV_DispatchThreadID)
{
    if (!RtSunOn()) return;
    const RtSunState st = RtSunStateLoad();
    if (any(id.xy >= st.N)) return;
    const RtSun p = RtSunLoad();
    // the world cell this texel holds in this frame's window (toroidal: cell = texel mod N)
    const int2 c = st.org + int2((uint2(int2(id.xy) - st.org)) & (st.N - 1u));
    const bool entered = any(c < st.prevOrg) || any(c >= st.prevOrg + int(st.N));
    if (!st.full && !entered && (id.y % p.R) != (gSize.w % p.R)) return;
    const float2 ab = (float2(c) + 0.5) * st.tau;
    const float  top = st.c0 + p.top;   // the anchored start plane: the same ray for a cell whenever it is traced
    RayDesc ray;
    ray.Origin = ab.x * st.R + ab.y * st.U + top * st.s;
    ray.Direction = -st.s;
    ray.TMin = 0.0;
    ray.TMax = 2.0 * p.top;
    // leaves and glass as the sun ray sees them (gRay.x RT_RF_SUN), within the leaf distance measured across the sun axis
    const float2 dc = ab - float2(dot(gCameraPos.xyz, st.R), dot(gCameraPos.xyz, st.U));
    const bool leaves = (gRay.x & RT_RF_SUN) != 0u && (gFoliage.w <= 0.0 || dot(dc, dc) <= gFoliage.w * gFoliage.w);
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_CULL_FRONT_FACING_TRIANGLES> q;
    q.TraceRayInline(Scene, leaves ? RAY_FLAG_NONE : RAY_FLAG_CULL_NON_OPAQUE, RtRayMask(RT_RAY_SUN), ray);
    const uint rs = RtPcg(uint(c.x) * 0x9E3779B9u ^ RtPcg(uint(c.y) + 5u));   // fixed per world cell
    while (q.Proceed())
    {
        if (q.CandidateType() != CANDIDATE_NON_OPAQUE_TRIANGLE) continue;
        const uint inst = q.CandidateInstanceID();
        if (RtLeafCommit(rs, inst, q.CandidatePrimitiveIndex(), RtCandidateOpacity(inst, q.CandidateGeometryIndex(), RT_RAY_SUN)))
            q.CommitNonOpaqueTriangleHit();
    }
    SunMap[id.xy] = q.CommittedStatus() == COMMITTED_TRIANGLE_HIT ? top - q.CommittedRayT() : RT_SUN_NONE;
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSSunMarch(uint3 id : SV_DispatchThreadID)
{
    const uint2 vs = RtShaftSize();
    if (any(id.xy >= vs)) return;
    const bool add = (gPass.y & RT_PASS_Y_SUN_ADD) != 0u;
    const bool quarter = RtShaftResCode() == 1u;
    const float depth = quarter ? RtShaftQuarterDepth(id.xy) : RtShaftHalfDepth(id.xy, vs);
    const float alpha = RtShaftResCode() == 3u ? depth : 1.0;
    // Output contract (the game's BlitAdd: volume = src.rgb + volume.rgb x src.a, then frame = volume.rgb + frame x volume.a):
    // rgb finite and >= 0, a = 1, so the sun can only add light; without a usable sun row / state the texel is neutral.
    const bool on = RtSunOn();
    RtSun p = (RtSun)0;
    if (on) p = RtSunLoad();
    const RtSunState st = RtSunStateLoad();
    if (!on || !st.valid || st.N != p.N)
    {
        const float3 keep = add ? min(max(ShaftsOut[id.xy].rgb, 0.0), 64.0) : 0.0;   // the lamp shafts as they are (finite)
        ShaftsOut[id.xy] = float4(keep, alpha);
        return;
    }
    const float camIndoor = st.covered ? p.camIndoor : 0.0;   // I_cam only under a ceiling
    // the game's ray: unjittered projection through the volume-buffer pixel centre (as CSShaftMarch)
    const float2 ndc = float2((float(id.x) + 0.5) / float(vs.x) * 2.0 - 1.0, 1.0 - (float(id.y) + 0.5) / float(vs.y) * 2.0);
    const float3 vdir = float3(ndc.x / gViewToClip[0][0], ndc.y / gViewToClip[1][1], -1.0);
    const float3 dir = normalize(mul((float3x3)gViewToWorld, vdir));
    const float3 fwd = -float3(gViewToWorld[0][2], gViewToWorld[1][2], gViewToWorld[2][2]);
    const float4 vz = mul(gClipToViewJit, float4(0.0, 0.0, depth, 1.0));
    const float  len = RtIsSky(depth) ? p.range : clamp((-vz.z / vz.w) / max(dot(fwd, dir), 1.0e-3), 0.0, p.range);
    const float  indoorPx = RtHas(RT_CF_INDOOR) ? saturate(InIndoor[min(id.xy * RtShaftDown(), gSize.xy - 1u)].a) : camIndoor;
    const float  dither = RtShaftDither(id.xy);
    const float  n = float(p.steps), fadeLen = 0.2 * p.range;
    const float3 cam = gCameraPos.xyz;
    float acc = 0.0, od = 0.0, visSum = 0.0, dtSum = 0.0;
    const bool cloudOn = RtExt(RT_EXT_CLOUD_SHAFTS);           // 1.4 (uniform): the cookie scales each lit sample
    [loop] for (uint k = 0u; k < p.steps; ++k)
    {
        const float u = (float(k) + dither) / n;
        const float t = len * u * u;                              // quadratic spacing: more samples near the camera
        const float dt = len * (2.0 * u) / n;                     // d t / d k
        const float3 P = cam + dir * t;
        const float I = RtSunIndoor(camIndoor, indoorPx, t, len);
        const float H = 1.0 / (1.0 + max(0.0, p.heightFalloff * (P.y - p.zero)));
        const float sig = lerp(p.sigOut * H, p.sigIn, I) * saturate((p.range - t) / fadeLen);
        float v = RtSunVis(st, P);
        if (cloudOn && v > 0.0) v *= lerp(1.0, saturate(RtCloudCookie(P)), saturate(gCloud.x));
        acc += sig * dt * v * RtSunGameT(p, t, P.y) * exp(-od);
        od += RT_SUN_EXT_RATIO * sig * dt;
        visSum += v * dt; dtSum += dt;
    }
    float3 L;
    if (gMode.y == RT_DEBUG_SUNSHAFT_VIS) L = (dtSum > 0.0 ? visSum / dtSum : 1.0).xxx;
    else L = RtSunCap(acc * RtSunPhase(p.g, dot(st.s, dir)) * p.color, p.cap);
    L = RtSunSafe(L);
    if (add) L += min(max(ShaftsOut[id.xy].rgb, 0.0), 64.0);   // + this frame's lamp shafts (finite, >= 0)
    ShaftsOut[id.xy] = float4(L, alpha);
}
