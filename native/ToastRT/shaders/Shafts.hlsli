// Shafts.hlsli - the lamp light-shaft march: single scattering along the camera ray through one lamp's lit volume, for one
// volume-buffer pixel.
//
// Model: a homogeneous medium lit by one lamp. Along x(t) = c + t d the in-scattered radiance over [a, b] is
//   L = integral of T(t) sigma_s p(mu) C A(x) K(x) V_s(x) dt,
// with the Henyey-Greenstein phase p, Unity's built-in distance falloff A, the projective spot cookie K, the ray-traced
// visibility V_s, and the transmittance T in the game's form (Beer-Lambert from the camera with the stretch up
// to the first sample at half density, each sample taking the value at the far end of its cell, no light leg). The integral
// is a stratified midpoint sum with one ordered-dither offset per pixel. The lit volume is a sphere (point) or, for a spot,
// the game's 16-sided pyramid entered from outside and left through the true cone and cap; the camera-mode margin is
// in RtShaftCameraInside.
//
// Included by shafts.hlsl and sunshafts.hlsl after Bindings.hlsli, Rays.hlsli and Lights.hlsli. The shared helpers (row block,
// knobs, depth replica RtShaftHalfDepth / RtShaftQuarterDepth, dither RtShaftDither, RtShaft / RtShaftLoad, visibility maps)
// are in ShaftCommon.hlsli; the cookie comes through SpotCookie.hlsli.
#ifndef TOASTRT_SHAFTS_HLSLI
#define TOASTRT_SHAFTS_HLSLI

#include "ShaftCommon.hlsli"
#include "SpotCookie.hlsli"    // cookie interface: float RtShaftCookie(float2 uv), t23 (written by the host, RtSetShaftCookie)

#define RT_SHAFT_INV_4PI     0.0795774715   // 1 / (4 pi)
#define RT_SHAFT_HALF_MAX    65504.0        // largest finite binary16: the output texture is RGBA16F
#define RT_SHAFT_STEPS_MAX   64.0

// ---- the camera ray of one volume pixel ------------------------------------------------------------------------
// The ray starts at the camera (gCameraPos); dir is its unit direction through the volume-pixel centre with the unjittered
// projection. surf is the distance along dir to the scene surface; open = no usable surface (sky, or a depth that does not
// give a finite positive distance), surf is then 0 and unused.
struct RtShaftView { float3 dir; float surf; bool open; };

RtShaftView RtShaftViewRay(uint2 p, uint2 vs, float depth)
{
    // Pixel centre -> NDC (y up) -> view-space direction at z = -1 -> world.
    const float2 cell = (float2(p) + 0.5) / float2(vs);
    const float2 ndc = float2(cell.x, -cell.y) * 2.0 + float2(-1.0, 1.0);
    const float3 eyeDir = float3(ndc / float2(gViewToClip._m00, gViewToClip._m11), -1.0);
    RtShaftView ray;
    ray.dir = normalize(mul((float3x3)gViewToWorld, eyeDir));
    // Eye depth from the jittered inverse projection (only its z and w rows matter at x = y = 0), as a distance along this ray:
    // divide by the cosine to the camera's forward axis (the negated third column of view-to-world).
    const float2 zw = depth * gClipToViewJit._m22_m32 + gClipToViewJit._m23_m33;
    const float  along = (-zw.x / zw.y) / dot(ray.dir, -gViewToWorld._m02_m12_m22);
    ray.open = !(isfinite(along) && along > 0.0);
    ray.surf = ray.open ? 0.0 : along;
    return ray;
}

// ---- phase function ------------------------------------------------------------------------------------------------------
// Henyey-Greenstein: p(mu) = (1 - g^2) / (4 pi (1 + g^2 - 2 g mu)^(3/2)), mu = cosine between the light's propagation direction
// and the direction toward the camera. g is kept inside (-0.999, 0.999), so the denominator stays positive.
float RtShaftHenyeyGreenstein(float mu, float g)
{
    const float gg = clamp(g, -0.999, 0.999);
    const float den = 1.0 + gg * gg - 2.0 * gg * mu;
    return (1.0 - gg * gg) * RT_SHAFT_INV_4PI / (den * sqrt(den));
}

// ---- camera mode ---------------------------------------------------------------------------
// "Inside" when the camera lies within the lamp's volume grown by 1 m (point: radius; spot: along the axis) and, for a spot,
// within 1.5 degrees more than the cookie half-angle of the axis. cosCookie = cos(phi / 2).
// The angle test compares cosines: angle <= alpha + 1.5 deg  <=>  cos(angle) >= cos(alpha) cos(1.5 deg) - sin(alpha) sin(1.5 deg)
// (valid while alpha + 1.5 deg <= 180 deg, i.e. for any real spot).
bool RtShaftCameraInside(RtShaft s, float cosCookie, float3 cam)
{
    const float3 rel = cam - s.pos;
    const float  len = length(rel);
    if (!s.spot) return len < s.range + 1.0;
    const float  axial = dot(rel, s.F);
    if (axial > s.range + 1.0) return false;
    const float  ca = clamp(cosCookie, -1.0, 1.0), sa = sqrt(1.0 - ca * ca);
    const float  cosLimit = ca * 0.99965732 - sa * 0.02617695;               // cos / sin of 1.5 degrees
    return axial >= len * cosLimit;                                           // on the apex (len 0) this holds
}

// ---- ray spans through the lit volume ------------------------------------------------------------------------
// Ball of radius rad around the origin, ray m + t d (d unit), solved geometrically: the half-chord from the miss distance at
// the closest approach, the root of larger magnitude directly and the other from the product of the roots (|m|^2 - rad^2),
// which avoids cancellation. span = (near, far); false = the line misses.
bool RtShaftSphereSpan(float3 m, float3 d, float rad, out float2 span)
{
    span = 0.0;
    const float closest = -dot(m, d);
    const float3 miss = m + closest * d;
    const float halfChord2 = rad * rad - dot(miss, miss);
    if (!(halfChord2 >= 0.0)) return false;
    const float halfChord = sqrt(halfChord2);
    const float outer = closest >= 0.0 ? closest + halfChord : closest - halfChord;
    const float inner = outer != 0.0 ? (dot(m, m) - rad * rad) / outer : outer;
    span = outer < inner ? float2(outer, inner) : float2(inner, outer);
    return true;
}

// Cyrus-Beck clipping state: span = (latest entry, earliest exit) seen so far; entered / left record whether any entering /
// leaving bound has been seen; blocked is set when the ray runs parallel to a plane on its outer side.
struct RtShaftClip { float2 span; bool entered; bool left; bool blocked; };

// Fold one half-space { y : h0 + t h1 <= 0 } (its value at the ray origin and its rate along the ray) into the clip state.
void RtShaftClipPlane(inout RtShaftClip c, float h0, float h1)
{
    if (h1 == 0.0) { c.blocked = c.blocked || h0 > 0.0; return; }
    const float t = -h0 / h1;
    if (h1 < 0.0) { c.span.x = c.entered ? max(c.span.x, t) : t; c.entered = true; }
    else          { c.span.y = c.left ? min(c.span.y, t) : t; c.left = true; }
}

// The game's spot volume: a regular 16-sided pyramid, apex at the light, cap at z = r, cap vertices on the volume cone.
// o, d are the ray in the light frame (x along R, y along U, z along F); k = tan(theta_o) cos(pi / 16) is the face slope.
// Half-spaces: z <= r and, for the 16 face normals at psi_j = (j + 1/2) pi / 8, x cos psi_j + y sin psi_j <= k z. Faces j and
// j + 8 are opposite, so each pass handles one pair. span = (entry, exit); false = the ray misses the pyramid.
bool RtShaftPyramidSpan(float3 o, float3 d, float r, float k, out float2 span)
{
    RtShaftClip c;
    c.span = 0.0; c.entered = false; c.left = false; c.blocked = false;
    RtShaftClipPlane(c, o.z - r, d.z);                                       // the cap
    const float2 slant = k * float2(o.z, d.z);
    [unroll] for (uint pair = 0u; pair < 8u; pair++)
    {
        float2 face;
        sincos((float(pair) + 0.5) * (3.14159265 / 8.0), face.y, face.x);
        const float2 across = float2(dot(o.xy, face), dot(d.xy, face));     // ray origin and rate along the face normal
        RtShaftClipPlane(c, across.x - slant.x, across.y - slant.y);
        RtShaftClipPlane(c, -across.x - slant.x, -across.y - slant.y);       // the opposite face
    }
    span = c.span;
    return c.entered && c.left && !c.blocked && c.span.x <= c.span.y;
}

// Where the ray leaves the true volume cone (half-angle theta_o, tan2 = tan^2 theta_o) closed by the cap z = r, from the ray's
// own intersection with the forward nappe (independent of where the march starts). o, d in the light frame.
// The nappe: f(t) = x^2 + y^2 - tan2 z^2 <= 0 with z >= 0; f(t) = A t^2 + 2 B t + C.
//   A > 0: f <= 0 on [t_lo, t_hi], on the forward nappe when z >= 0 between the roots: leaves at t_hi.
//   A < 0: f <= 0 outside the roots; travelling toward +z the forward part never ends (the cap closes it), toward -z it
//          ends at t_lo.
//   A = 0: one root; it is an exit only when travelling toward -z.
// false = no exit found (only possible through rounding; the caller falls back).
bool RtShaftConeExit(float3 o, float3 d, float r, float tan2, out float tExit)
{
    const float A = d.x * d.x + d.y * d.y - tan2 * d.z * d.z;
    const float B = o.x * d.x + o.y * d.y - tan2 * o.z * d.z;
    const float C = o.x * o.x + o.y * o.y - tan2 * o.z * o.z;
    bool  side = false;
    float tSide = 0.0;
    if (A == 0.0)
    {
        if (d.z < 0.0 && B != 0.0) { tSide = -C / (2.0 * B); side = true; }
    }
    else
    {
        const float disc = B * B - A * C;
        if (disc >= 0.0)
        {
            const float big = -(B + (B >= 0.0 ? sqrt(disc) : -sqrt(disc)));
            const float r0 = big / A;
            const float r1 = big != 0.0 ? C / big : r0;
            const float tLo = min(r0, r1), tHi = max(r0, r1);
            if (A > 0.0)
            {
                if (o.z + d.z * 0.5 * (tLo + tHi) >= 0.0) { tSide = tHi; side = true; }
            }
            else if (d.z < 0.0) { tSide = tLo; side = true; }
        }
    }
    const bool  capped = d.z > 0.0;
    const float tCap = capped ? (r - o.z) / d.z : 0.0;
    tExit = side ? (capped ? min(tSide, tCap) : tSide) : tCap;
    return side || capped;
}

// The march segment seg = (a, b) of one row. false = the pixel is not covered by this row; true with b <= a is an
// empty segment (contributes 0). o, d: the ray relative to the light in the light frame (spot) or in world axes (point).
// ball: the ray's span through the bounding ball (for a point light, the lit sphere itself).
bool RtShaftSegment(RtShaft s, bool inside, float3 o, float3 d, RtShaftView v, float2 ball, out float2 seg)
{
    seg = 0.0;
    float exitT;
    if (!s.spot)
    {
        if (!((inside ? ball.y : ball.x) > 0.0)) return false;
        seg.x = inside ? 0.0 : ball.x;
        exitT = ball.y;
    }
    else
    {
        float2 pyr;
        if (!RtShaftPyramidSpan(o, d, s.range, s.tanMap * cos(3.14159265 / 16.0), pyr)) return false;
        if (inside)
        {
            if (!(pyr.y > 0.0)) return false;
            exitT = pyr.y;                                     // march from the camera to where the pyramid ends
        }
        else
        {
            if (!(pyr.x > 0.0)) return false;
            seg.x = pyr.x;
            float coneOut;
            if (RtShaftConeExit(o, d, s.range, s.tanMap * s.tanMap, coneOut))
                exitT = max(coneOut, pyr.y);                   // the pyramid lies inside the cone: its exit is a lower bound
            else
                exitT = v.open ? pyr.y : v.surf;               // no exit ahead: up to the surface (or the pyramid, under sky)
        }
    }
    seg.y = v.open ? exitT : min(v.surf, exitT);
    return true;
}

// ---- one row's in-scatter at one pixel ------------------------------------------------------------------
// L: the row; slot: its visibility-map slot (= its index in the shaft block); vis: use the visibility map; strength: the
// shadow strength s; xi: the pixel's dither offset. Returns C * S_row, finite and >= 0 (0 when the row does not cover it).
float3 RtShaftRowInScatter(RtLightGpu L, uint slot, bool vis, float strength, uint S, RtShaftView v, float xi)
{
    if ((L.typeFlags & RT_LIGHTF_SHAFT) == 0u || !(L.range > 0.0)) return 0.0;
    const RtShaft s = RtShaftLoad(L);

    // Cheap reject first: every covered pixel's ray meets, ahead of the camera, the ball that bounds the lit volume (point:
    // the lit sphere; spot: the ball through the cap rim, radius r / cos theta_o, holding both the pyramid and the cone).
    const float3 m = gCameraPos.xyz - s.pos;                  // camera relative to the light
    float2 ball;
    if (!RtShaftSphereSpan(m, v.dir, s.spot ? s.range * sqrt(1.0 + s.tanMap * s.tanMap) : s.range, ball) || !(ball.y > 0.0))
        return 0.0;

    // The ray relative to the light, in the spot frame (x along R, y along U, z along F) or in world axes for a point.
    const float3x3 spotFrame = float3x3(s.R, s.U, s.F);
    const float3 o = s.spot ? mul(spotFrame, m) : m;
    const float3 d = s.spot ? mul(spotFrame, v.dir) : v.dir;

    float2 seg;
    if (!RtShaftSegment(s, RtShaftCameraInside(s, L.cosInner, gCameraPos.xyz), o, d, v, ball, seg) || !(seg.y > seg.x))
        return 0.0;

    // Row parameters straight from the row; sigma_s, sigma_t >= 0 keep every term finite and >= 0.
    const float sigS = max(L.sizeA, 0.0), sigT = max(L.sizeB, 0.0);
    const uint  n = L.boxY >= 1.0 ? uint(min(round(L.boxY), RT_SHAFT_STEPS_MAX)) : 1u;
    const float invR2 = 1.0 / (s.range * s.range);
    // Cookie projection: u = 1/2 + x / (2 z tan(phi / 2)), the same for v with y; tan from cos(phi / 2).
    const float ci = clamp(L.cosInner, 1.0e-4, 1.0);
    const float cookieScale = 0.5 * ci / sqrt(max(1.0 - ci * ci, 1.0e-12));

    // Stratified midpoint rule: N cells of width h over [a, b], sample i at a + (i + xi) h.
    const float h = (seg.y - seg.x) / float(n);
    const float halfLead = 0.5 * (seg.x + xi * h);            // camera to first sample at half density
    const float toward = dot(m, v.dir);
    float sum = 0.0;
    for (uint i = 0u; i < n; i++)
    {
        const float t = seg.x + (float(i) + xi) * h;
        const float3 w = m + t * v.dir;                       // light -> sample, world
        float lit = RtUnityAtten(dot(w, w) * invR2);
        if (!(lit > 0.0)) continue;
        if (s.spot)
        {
            const float3 wl = o + t * d;                      // light -> sample, spot frame
            lit = wl.z > 0.0 ? lit * RtShaftCookie(0.5 + wl.xy * (cookieScale / wl.z)) : 0.0;   // behind the light: none
            if (!(lit > 0.0)) continue;
        }
        if (vis)
            lit *= strength * RtShaftVis(s, slot, S, s.pos + w) + (1.0 - strength);
        const float dist = length(w);
        const float mu = dist >= 1.0e-6 ? -(toward + t) / dist : 0.0;   // (w / |w|) . (-d), d unit
        // optical depth up to the far end of this cell, plus the half-density lead.
        sum += lit * exp(-sigT * (halfLead + float(i + 1u) * h)) * RtShaftHenyeyGreenstein(mu, L.boxX);
    }
    const float3 rgb = max(s.color * (sigS * h * sum), 0.0);
    return all(isfinite(rgb)) ? rgb : 0.0;
}

#endif // TOASTRT_SHAFTS_HLSLI
