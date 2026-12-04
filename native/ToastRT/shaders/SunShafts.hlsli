// SunShafts.hlsli - sun shafts: single scattering of the sun in the air, with a ray-traced
// visibility term, added into the game's half- (or quarter-) resolution volumetric buffer next to the lamp shafts (u23).
// 1.4: with RT_EXT_CLOUD_SHAFTS each lit march sample is scaled by lerp(1, cookie, gCloud.x) (Clouds.hlsli; sunshafts.hlsl).
// Included by sunshafts.hlsl after Bindings.hlsli, Rays.hlsli, Lights.hlsli and Shafts.hlsli.
//
// The sun row (RT_LIGHTF_SUNSHAFT, present when gLights.w bit 29 is set) follows the lamp-shaft rows:
//   pos = (sigma_in, sigma_out, ZeroLevel) (scattering per metre; extinction is RT_SUN_EXT_RATIO of it), range = march range m, color = C_sun (raw gamma, fades included), dir = toward the
//   sun, cosOuter = Henyey-Greenstein g, cosInner = the game's GlobalDensity, sizeA = HeightFalloff, sizeB = the camera's
//   indoor weight, boxX = map half extent m, boxY = D_top m, hardness = soft cap.
// gReserved0.z bits 8..15 = the word: bits 8..9 map size code (0 = 1024, 1 = 2048, 2 = 512), 10..11 refresh code (every
// 1 << code frames), 12..15 steps code (steps = 8 + 4 code).
//
// Visibility map (u25): an orthographic grid perpendicular to the sun direction s, quantised to 0.25 deg (an "epoch": the
// basis only changes when the quantised direction does). World cell (i, j) = floor((dot(P, R), dot(P, U)) / tau) is stored at
// (i mod N, j mod N); the window is the N x N cells around the camera. A cell's ray starts D_top towards the sun above the
// anchored sun-axis plane c0 (the camera's at the last full re-trace) and runs down -s for 2 D_top, culling FRONT-facing triangles: it keeps exactly the faces the
// surface sun ray (upward, CULL_BACK_FACING) keeps, so "P lit <=> dot(P, s) + bias >= h" agrees with the surface shadow.
// Leaves and glass follow the sun ray's rules (RtCandidateOpacity(.., RT_RAY_SUN)), committed with a seed per world cell, so
// the pattern is fixed in the world while the window scrolls. Re-traced cells per frame: the cells that entered the window,
// every storage row with row % R == frame % R (doors, characters), and all of them on a full re-trace (resources new, the
// previous frame had no sun, a new epoch, a new map size).
//
// State (u26, 64 B, written by CSSunState once per frame before the map pass):
//   0 int2 window origin cell (this frame), 8 int2 window origin cell of the previous frame, 16 uint flags (bit 0 full
//   re-trace, bit 1 the camera is covered: an opaque surface within RT_SUN_COVER_M straight above it),
//   20 uint magic, 24 uint epoch (azimuth, elevation steps as two 16-bit fields), 28 float c0, 32 float3 s, 44 float3 R,
//   56 float tau, 60 uint N.
// c0 anchors the cells' ray start plane (dot(origin, s) = c0 + D_top): it is set on a full re-trace and kept until the camera
// moves more than RT_SUN_REANCHOR x D_top along s (then everything is re-traced), so a cell's stored value depends only on the
// cell and the scene, never on where the camera was when it was traced (bit-identical after any round trip).
#ifndef TOASTRT_SUNSHAFTS_HLSLI
#define TOASTRT_SUNSHAFTS_HLSLI

#define RT_SUN_NONE        (-1.0e30)
#define RT_SUN_STATE_MAGIC 0x53554E53u            // "SUNS"
#define RT_SUN_QUANT_RAD   0.0043633231           // 0.25 deg
#define RT_SUN_COVER_M     40.0                   // "covered" camera: opaque geometry within this distance straight up
#define RT_SUN_MAX_ADD     1.0                    // hard upper bound of the written in-scatter (gamma units)
#define RT_SUN_REANCHOR    0.25                   // re-anchor (full re-trace) after this fraction of D_top along the sun axis

// The sun row's index, or RT_MAX_LIGHTS * RT_RING when there is none this frame.
uint RtSunRow() { return RtShaftFirst() + RtShaftCount(); }
bool RtSunOn()
{
    if ((gLights.w & RT_LIGHTS_W_SUNSHAFT) == 0u || RtShaftResCode() == 2u) return false;
    const uint i = RtSunRow();
    if (i - gLights.z >= RT_MAX_LIGHTS) return false;
    const RtLightGpu L = Lights[i];
    return (L.typeFlags & RT_LIGHTF_SUNSHAFT) != 0u && L.range > 0.0 && L.boxX > 0.0;
}

struct RtSun
{
    float3 color; float sigIn, sigOut, zero, range, g, gameDensity, heightFalloff, camIndoor, half, top, cap;
    uint   N, R, steps;
};
RtSun RtSunLoad()
{
    const RtLightGpu L = Lights[RtSunRow()];
    RtSun p;
    p.color = L.color;
    p.sigIn = max(L.pos.x, 0.0); p.sigOut = max(L.pos.y, 0.0); p.zero = L.pos.z; p.range = L.range;
    p.g = clamp(L.cosOuter, -0.95, 0.95); p.gameDensity = max(L.cosInner, 0.0); p.heightFalloff = max(L.sizeA, 0.0);
    p.camIndoor = saturate(L.sizeB);
    p.half = L.boxX; p.top = max(L.boxY, 1.0); p.cap = L.hardness;
    const uint w = (gReserved0.z & RT_SUNSHAFT_WORD_MASK) >> 8;
    const uint nc = w & 3u;
    p.N = nc == 1u ? 2048u : nc == 2u ? 512u : 1024u;
    p.R = 1u << ((w >> 2) & 3u);
    p.steps = 8u + 4u * ((w >> 4) & 0xFu);
    return p;
}

// The quantised sun direction and its epoch (azimuth / elevation in 0.25 deg steps).
float3 RtSunQuantise(float3 d, out int2 epoch)
{
    d = normalize(d);
    const float el = asin(clamp(d.y, -1.0, 1.0)), az = atan2(d.x, d.z);
    epoch = int2(round(az / RT_SUN_QUANT_RAD), round(el / RT_SUN_QUANT_RAD));
    const float a = float(epoch.x) * RT_SUN_QUANT_RAD, e = float(epoch.y) * RT_SUN_QUANT_RAD;
    return float3(cos(e) * sin(a), sin(e), cos(e) * cos(a));
}
float3 RtSunRight(float3 s) { const float3 up = abs(s.y) < 0.99 ? float3(0, 1, 0) : float3(1, 0, 0); return normalize(cross(up, s)); }

// This frame's state (after CSSunState).
struct RtSunState { int2 org, prevOrg; bool full, covered, valid; float3 s, R, U; float tau, c0; uint N; };
RtSunState RtSunStateLoad()
{
    RtSunState st;
    st.org = asint(SunState.Load2(0)); st.prevOrg = asint(SunState.Load2(8));
    const uint flags = SunState.Load(16);
    st.full = (flags & 1u) != 0u; st.covered = (flags & 2u) != 0u;
    st.s = asfloat(SunState.Load3(32)); st.R = asfloat(SunState.Load3(44));
    st.U = cross(st.s, st.R);
    st.tau = asfloat(SunState.Load(56)); st.N = SunState.Load(60); st.c0 = asfloat(SunState.Load(28));
    // written by CSSunState this frame: a state that is not (null view, no state kernel) must never reach the march's maths
    st.valid = SunState.Load(20) == RT_SUN_STATE_MAGIC && st.tau > 0.0 && st.tau < 1.0e3 && st.N >= 512u && st.N <= 2048u &&
               all(abs(st.s) <= 1.0) && abs(dot(st.s, st.s) - 1.0) < 1.0e-3 && abs(st.c0) < 1.0e7;
    return st;
}

// Map texel of a world cell, and whether the cell is inside this frame's window.
uint2 RtSunTexel(int2 c, uint N) { return uint2(uint(c.x) & (N - 1u), uint(c.y) & (N - 1u)); }
bool  RtSunInWindow(int2 c, RtSunState st) { return all(c >= st.org) && all(c < st.org + int(st.N)); }

// 1 = lit: 2 x 2 bilinear PCF of the map; cells outside the window count as lit (the density fades out before the edge).
float RtSunVis(RtSunState st, float3 P)
{
    const float2 uv = float2(dot(P, st.R), dot(P, st.U)) / st.tau - 0.5;
    const float2 f = floor(uv);
    const int2 c0 = int2(f);
    const float2 w = uv - f;
    const float hP = dot(P, st.s) + 1.5 * st.tau;
    float v[4];
    [unroll] for (uint k = 0u; k < 4u; ++k)
    {
        const int2 c = c0 + int2(k & 1u, k >> 1);
        v[k] = (!RtSunInWindow(c, st) || hP >= SunMap[RtSunTexel(c, st.N)]) ? 1.0 : 0.0;
    }
    return lerp(lerp(v[0], v[1], w.x), lerp(v[2], v[3], w.x), w.y);
}

// Our own extinction per metre = RT_SUN_EXT_RATIO x the scattering coefficient: the game's VolumetricLight defaults
// (ScatteringCoef 0.5, ExtinctionCoef 0.01 per metre) keep a beam's in-scatter visible across a room instead of absorbing it
// in the air in front of it; the same convention as the lamp shafts (Shafts.hlsli).
#define RT_SUN_EXT_RATIO   0.02
// Indoor dust (sigma_in) is held by rooms: the indoor factor is known only at the ray's two ends (the camera's environment
// I_cam, the surface's AmbientLight factor I_px), so the dust fills the air within a room scale of an indoor end: full up to
// RT_SUN_ROOM_M, gone at 2 x RT_SUN_ROOM_M; both ends indoors = dust along the whole ray. Through a window the outdoor air
// beyond the room keeps the thin outdoor haze (no veil over the view out), and from outside only the room's own air is dusty.
#define RT_SUN_ROOM_M      3.0
float RtSunNear(float x) { return saturate(2.0 - x / RT_SUN_ROOM_M); }
float RtSunIndoor(float iCam, float iPx, float t, float len)
{
    return max(min(iCam, iPx), max(iCam * RtSunNear(t), iPx * RtSunNear(len - t)));
}

// The game's TOD_Scattering transmittance for a point at distance d and height y (e0004: the endpoint's height, min(.., 10)).
float RtSunGameT(RtSun p, float d, float y)
{
    return exp(-min(p.gameDensity * d / (1.0 + max(0.0, p.heightFalloff * (y - p.zero))), 10.0));
}
float RtSunPhase(float g, float ct)
{
    const float g2 = g * g;
    return (1.0 - g2) / (12.566371 * pow(max(1.0 + g2 - 2.0 * g * ct, 1.0e-4), 1.5));
}
// The written value: finite, >= 0 and bounded whatever the inputs (max / min return the non-NaN operand: NaN -> 0).
float3 RtSunSafe(float3 L) { return min(max(L, 0.0), RT_SUN_MAX_ADD); }
// Soft cap per pixel (gamma units): L / (1 + max(L) / cap).
float3 RtSunCap(float3 L, float cap)
{
    const float m = max(max(L.x, L.y), L.z);
    return m > 0.0 && cap > 0.0 ? L / (1.0 + m / cap) : L;
}

#endif
