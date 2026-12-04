// Lights.hlsli - lamp bounce at GI hits, light sampling, and the indoor sky factor. Included after Bindings.hlsli and
// Rays.hlsli.
//
// Lamp bounce at GI hits (bounce only: the game keeps drawing every lamp's direct light). Per light i:
//   B_i = C_i * I_i * shape_i(P, N)        gamma, exactly what the game's light pass adds to a white diffuse pixel (Fd = 1)
//   E_i = RtGammaToLinear(B_i)             linear irradiance in the sun term's units (Unity convention, no 1/pi)
//   shape: POINT/SPOT (and AdvancedLight, sent as POINT): A(x) = saturate((1 - x) / 0.36) / (1 + 25x), x = d^2/r^2, x N.L
//          (SPOT x smoothstep(cosOuter, cosInner, cos) as the stand-in for the game's cookie);
//          TUBE: At(x) = (1/(1+4x)^2 - 0.04) / 0.96 with the two-endpoint N.L (Karis), x = sqrt(0.5(|L0||L1| + L0.L1)) / R;
//          RECT (AreaLight): one-sided Lambert polygon form factor (no distance curve) x the clip-box fade (boxX/boxY/range,
//          hardness), as the game's Hidden/AreaLight pass with the LTC matrix = identity and the LUT amplitude RT_AREA_AMP.
// Sampling: up to 8 lights, one pass over this frame's K lights computes a cheap proposal weight w_i (RtLampWeight, no pow /
// acos) and a streaming weighted reservoir picks gLights.y (1..2) lights with p_i = w_i / sum(w); more lights, the world-space
// light grid below picks them (RtLampsAtHitN). Then the exact unshadowed E_i only for the picks, one shadow ray each
// (RtTraceBlocked, RT_RAY_LAMP, mask gMasks.w: never the FIXTURE housings) to a random point on the emitter;
// estimate = E_pick * vis / p_pick, clamped to gLamp.z in luminance, x gLamp.x. Unbiased for the K set (up to the clamp);
// visibility multiplies after the linearisation.
// Several lamps at one point: the game sums in gamma (G^-1(sum B)), we sum sum(G^-1(B_i)): darker where lamps overlap
// (accepted approximation).
//
// Indoor factor: sky terms x (1 - gLamp.w x InIndoor[px].a) with RT_CF_INDOOR (C# copies the FPS camera's AmbientLight
// indoor texture into RT_SHARED_INDOOR at the start of E3; list B reads the previous frame's copy).
//
// Debug view 13 (RtDebugIndoor): InIndoor.a; with gLights.w == 1 (C#: "Debug: lamps only" + debug view 13) instead the
// direct lamp value at the G-buffer pixel, sum_i B_i (gamma, unshadowed, white albedo): the game's own light-pass value for
// that pixel, to compare lamp by lamp with the game's lighting.
#ifndef TOASTRT_LIGHTS_HLSLI
#define TOASTRT_LIGHTS_HLSLI

#define RT_LAMP_PI 3.14159265
// Area-light scale: the game's Hidden/AreaLight pass multiplies the LTC form factor by the diffuse amplitude
// _AmpDiffAmpSpecFresnel.x, sampled at uv (0.33, acos(N.V)/1.57). Decoded from the game's diffuse amplitude table:
// 3.128 head-on (0.9956 pi), 3.124 at 45 deg, 3.033 at 75 deg; the inverse LTC matrix there is diag(1.004, 1.004, 1) (= identity
// within 0.5 %). Without this factor rect bounce is pi x too dark in gamma. Head-on value, as Fd = 1.
#define RT_AREA_AMP 3.128
// A linear emitter row (emissive surface as a rect): colour is linear radiance / RT_AREA_AMP, E = colour x shape
// (= form factor x linear radiance, energy-conserving), no gamma decode. Kernels: one select in RtLampE.
#define RT_LIGHTF_LINEAR 0x800u

// Exact sRGB decode (Unity's GammaToLinearSpace family): the inverse of RtLinearToGamma within 1 % above 0.05, and 0 at 0
// (the pure power inverse would give 8e-4 for a lamp out of range, x 128 lamps = a visible floor).
float3 RtGammaToLinear(float3 g)
{
    g = max(g, 0.0);
    return select(g <= 0.04045, g * (1.0 / 12.92), pow((g + 0.055) * (1.0 / 1.055), 2.4));
}
float RtLampLum(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

// Unity's _LightTextureB0 (legacy built-in attenuation): 1/(1+25x) with the fade over the last 20 % of the range (x >= 0.64).
float RtUnityAtten(float x) { return x >= 1.0 ? 0.0 : saturate((1.0 - x) * (1.0 / 0.36)) / (1.0 + 25.0 * x); }
// The game's Hidden/TubeLight attenuation: (1/(1+4x)^2 - 1/25) / (1 - 1/25), 0 from x = 1.
float RtTubeAtten(float x) { if (x >= 1.0) return 0.0; const float q = 1.0 + 4.0 * x; return (1.0 / (q * q) - 0.04) * 1.0416667; }

float3 RtLampTangent(RtLightGpu L) { return RtUnpackTriNormal(L.tangentOct); }   // RtPackSnorm16x2(RtOctEncodeSigned(t))

// Hidden/AreaLight clip-box mask: box space x, y in [-1, 1] (half sizes boxX, boxY on tangent / bitangent),
// z -1 at the light .. +1 at the box depth (range); fades over the far half of the depth and toward the side edges.
float RtRectBoxMask(RtLightGpu L, float3 T, float3 Bv, float3 P)
{
    const float3 r = P - L.pos;
    const float2 c = float2(dot(r, T) / max(L.boxX, 1.0e-4), dot(r, Bv) / max(L.boxY, 1.0e-4));
    if (any(abs(c) >= 1.0)) return 0.0;
    const float cz = 2.0 * dot(r, L.dir) / max(L.range, 1.0e-4) - 1.0;
    float e = min(2.0 * (length(max(abs(c) - 0.6, 0.0)) + 0.1), 1.0);
    const float fxy = max(1.0 - e * e * (3.0 - 2.0 * e), 0.0) * (1.0 + 100.0 * L.hardness);
    const float s = saturate(1.0 - cz);
    const float fz = min(s * s * (3.0 - 2.0 * s), 1.0);
    return saturate(fxy * fz);
}

// shape_i (gamma factor that multiplies C*I): everything but the colour. 0 outside the light's reach.
float RtLampShape(RtLightGpu L, float3 P, float3 N)
{
    const uint type = L.typeFlags & 0xFFu;
    if (type == RT_LIGHT_POINT || type == RT_LIGHT_SPOT)
    {
        const float3 tl = L.pos - P;
        const float d2 = dot(tl, tl);
        const float r2 = max(L.range * L.range, 1.0e-6);
        if (d2 >= r2) return 0.0;
        const float3 l = tl * rsqrt(max(d2, 1.0e-8));
        float shape = RtUnityAtten(d2 / r2) * saturate(dot(N, l));
        if (type == RT_LIGHT_SPOT) shape *= smoothstep(L.cosOuter, max(L.cosInner, L.cosOuter + 1.0e-4), dot(-l, L.dir));
        return shape;
    }
    if (type == RT_LIGHT_TUBE)
    {
        const float3 t  = RtLampTangent(L);
        const float3 L0 = L.pos - t * L.sizeA - P, L1 = L.pos + t * L.sizeA - P;
        const float  a0 = max(length(L0), 1.0e-4), a1 = max(length(L1), 1.0e-4);
        const float  nl = saturate(dot(N, L0) / (2.0 * a0) + dot(N, L1) / (2.0 * a1));
        if (nl <= 0.0) return 0.0;
        const float  x  = sqrt(max(0.5 * (a0 * a1 + dot(L0, L1)), 0.0)) / max(L.range, 1.0e-4);
        return RtTubeAtten(x) * nl;
    }
    if (type == RT_LIGHT_RECT)
    {
        if (dot(P - L.pos, L.dir) <= 0.0) return 0.0;                 // one-sided: lit only in front (transform.forward)
        const float3 T = RtLampTangent(L), Bv = cross(L.dir, T);
        const float mask = RtRectBoxMask(L, T, Bv, P);
        if (mask <= 0.0) return 0.0;
        float3 v[4];
        v[0] = normalize(L.pos - T * L.sizeA - Bv * L.sizeB - P);
        v[1] = normalize(L.pos + T * L.sizeA - Bv * L.sizeB - P);
        v[2] = normalize(L.pos + T * L.sizeA + Bv * L.sizeB - P);
        v[3] = normalize(L.pos - T * L.sizeA + Bv * L.sizeB - P);
        float3 phi = 0.0;                                             // vector irradiance (Lambert's polygon formula)
        [unroll] for (uint i = 0u; i < 4u; ++i)
        {
            const float3 a = v[i], b = v[(i + 1u) & 3u];
            const float c = clamp(dot(a, b), -0.9999, 0.9999);
            const float th = acos(c);
            phi += cross(a, b) * (th / sin(th));
        }
        phi *= 1.0 / (2.0 * RT_LAMP_PI);
        if (dot(phi, L.pos - P) < 0.0) phi = -phi;                    // orientation-proof: phi points from P toward the emitter
        return max(dot(N, phi), 0.0) * (mask * RT_AREA_AMP);          // x the game's LTC diffuse amplitude
    }
    return 0.0;
}

// Unshadowed linear irradiance of one light (what the reservoir weighs and the shadow ray then masks).
float3 RtLampE(RtLightGpu L, float3 P, float3 N)
{
    const float s = RtLampShape(L, P, N);
    const float3 c = L.color * s;
    return s > 0.0 ? ((L.typeFlags & RT_LIGHTF_LINEAR) != 0u ? c : RtGammaToLinear(c)) : 0.0;   // linear emitter rows: no decode
}

// Cheap proposal weight for the reservoir (> 0 wherever RtLampE > 0): point/spot/tube = (lum(C) x shape)^2 (the gamma value
// squared ~ its decode, no pow); rect = (lum(C) x mask x a positive form-factor proxy)^2. The exact E is computed only for picks.
float RtLampWeight(RtLightGpu L, float3 P, float3 N)
{
    const uint type = L.typeFlags & 0xFFu;
    const float3 tl = L.pos - P;
    const float d2 = dot(tl, tl);
    float g;
    if (type == RT_LIGHT_POINT || type == RT_LIGHT_SPOT)
    {
        const float r2 = L.range * L.range;
        if (d2 >= r2) return 0.0;
        const float3 l = tl * rsqrt(max(d2, 1.0e-8));
        const float ndl = dot(N, l);
        if (ndl <= 0.0) return 0.0;
        g = RtUnityAtten(d2 / r2) * ndl;
        if (type == RT_LIGHT_SPOT) g *= smoothstep(L.cosOuter, max(L.cosInner, L.cosOuter + 1.0e-4), dot(-l, L.dir));
    }
    else if (type == RT_LIGHT_RECT)
    {
        const float reach2 = L.range * L.range + L.boxX * L.boxX + L.boxY * L.boxY;
        if (d2 >= reach2) return 0.0;
        const float ce = dot(-tl, L.dir);                              // > 0 in front
        if (ce <= 0.0) return 0.0;
        const float3 T = RtLampTangent(L), Bv = cross(L.dir, T);
        const float mask = RtRectBoxMask(L, T, Bv, P);
        if (mask <= 0.0) return 0.0;
        const float A = 4.0 * L.sizeA * L.sizeB;
        const float il = rsqrt(max(d2, 1.0e-8));
        g = mask * A * (0.55 + 0.5 * dot(N, tl) * il) * (0.1 + ce * il) * (RT_AREA_AMP / RT_LAMP_PI) / (d2 + A);   // x amplitude
    }
    else if (type == RT_LIGHT_TUBE)
    {
        const float reach = L.range + L.sizeA;
        if (d2 >= reach * reach) return 0.0;
        g = RtLampShape(L, P, N);
    }
    else return 0.0;
    g *= RtLampLum(L.color);
    return g * g;
}

// A point on the emitter for the shadow ray (point/spot: a small sphere of radius sizeA; rect: the rectangle; tube: the axis).
float3 RtLampPoint(RtLightGpu L, float2 u)
{
    const uint type = L.typeFlags & 0xFFu;
    if (type == RT_LIGHT_RECT)
    {
        const float3 T = RtLampTangent(L), Bv = cross(L.dir, T);
        return L.pos + T * (L.sizeA * (2.0 * u.x - 1.0)) + Bv * (L.sizeB * (2.0 * u.y - 1.0)) + L.dir * 0.01;
    }
    if (type == RT_LIGHT_TUBE)
        return L.pos + RtLampTangent(L) * (L.sizeA * (2.0 * u.x - 1.0));
    const float z = 2.0 * u.x - 1.0, ph = 2.0 * RT_LAMP_PI * u.y, rr = sqrt(saturate(1.0 - z * z));
    return L.pos + float3(rr * cos(ph), rr * sin(ph), z) * L.sizeA;
}

// 1 - gLamp.w * InIndoor[px].a when RT_CF_INDOOR, else 1.
float RtIndoorSkyScale(uint2 px)
{
    if (!RtHas(RT_CF_INDOOR)) return 1.0;
    return saturate(1.0 - saturate(gLamp.w) * saturate(InIndoor[px].a));
}
// 0 when RT_CF_LAMPS_ONLY, else 1.
float RtNonLampScale() { return RtHas(RT_CF_LAMPS_ONLY) ? 0.0 : 1.0; }

// ---- many lights: world-space light grid (a light cache) + resampled importance sampling ------------------------------
// With more than 8 lights the GI hits do not loop over the light list. A build pass (lightgrid.hlsl CSLightGrid, once per
// frame before the trace kernels) fills a camera-centred grid of cells in world space, and every hit samples from the
// table of the cell it lies in:
//   - grid: RT_LG_LEVELS nested levels of RT_LG_DIM^3 cells, cell size RT_LG_CELL0 x 2^level, each level centred on the
//     camera's cell (+-RT_LG_HALF cells). A point uses the finest level that holds it. Cell slots wrap (toroidal
//     addressing), so a world cell keeps its slot while the camera moves and its history survives.
//   - table: up to RT_LG_ENTRIES lights of the frame's list with the largest bound over the cell (RtLgBound: > 0 wherever
//     RtLampWeight can be > 0 at a point of the cell; distance, spot cone and the rect's front side are culled), and a
//     cumulative distribution over bound x visibility. Lights that reach the cell but miss the table (the "tail") keep a
//     probability through a uniform pick over all rows (share eps of the candidates, a pick inside the table is rejected).
//     A cell no light reaches has an empty table: its hits skip the lamp work, exactly (no light can add anything there).
//   - visibility (the temporal reuse): each traced lamp shadow ray adds its outcome to its cell entry (thinned to about
//     1000 per cell and frame). The next build turns the counts into a running estimate per cell and light (matched by
//     position, so a light keeps its estimate when the list is re-ordered) and samples by bound x max(v, RT_LG_VFLOOR).
//     Lights behind walls get few samples; nothing is ever excluded, so the estimate only moves noise, never brightness.
//   - at a hit: RIS over RT_LAMP_RIS_M candidates from that source, target = RtLampWeight x the cell's visibility, one or
//     two picks; estimate = E_pick x vis x ((1/M) sum(target / p)) / target_pick (unbiased: p > 0 wherever the light can
//     add light; the pdf of the quantised table is evaluated exactly). Cells with <= RT_LAMP_EXACT_MAX lights and no tail:
//     an exact reservoir over the table (target-proportional, lower noise). Outside the grid or without a build this
//     frame: RIS over uniform candidates.
// Why not screen-space ReSTIR reservoirs: the GI hit is a random secondary vertex (no reprojection target), the light list
// is re-selected every frame (no stable row index), and reused reservoirs correlate neighbouring pixels, which the
// denoiser (FSR Ray Regeneration expects independent samples) cannot average out. The cell tables are shared by every hit
// of a frame (the spatial reuse) and keep visibility over frames (the temporal reuse) while every sample stays independent.
//
// Interface for other passes (e.g. lamp shadows on primary surfaces), valid for the frame whose gSize.w is in word 0 of
// RtLightGrid (u13), only on frames with > 8 lights (native builds it before the many-lights kernels):
//   - RtLgFind(P, hdr) -> cell byte offset (RT_LG_INVALID: outside the grid / no build this frame / slot mismatch);
//   - culling: a cell with an empty header (hdr == table size 0 and eps 0) is reached by no light; otherwise
//     RtLgReaches(cell, row) = the light row can light some point of the cell (the full set, not only the table);
//   - sampling: the table (RT_LGW_ENTRY words, RtLgQ / RtLgVis) and eps, used as in RtLampsAtHitN;
//   - RtLgRecord(cell, entry, visible, shift, rng) after a shadow ray to a table light feeds the visibility estimate;
//   - RtLgKey(row) = the light's identity across frames (the row's stable id, else its position).
#define RT_LAMP_RR_K      1.0    // shadow-ray roulette: trace with q = min(1, lum(est) / (k x lum(rest) + floor))
#define RT_LAMP_RR_FLOOR  0.004  // the floor at the first GI hit
// Per-thread lamp sampling state: the roulette floor of RtLampShade (deeper vertices raise it by 1 / their albedo, so a lamp
// sample is judged by what it adds to the pixel).
static float s_lampRrFloor = RT_LAMP_RR_FLOOR;
#define RT_LAMP_RIS_M     2u     // RIS candidates per hit (the cell table is a good source: 4 cost more than they saved)
#define RT_LAMP_EXACT_MAX 4u     // cells with <= this many lights and no tail: exact reservoir over the table

// Grid geometry (lightgrid.hlsl builds it, the trace kernels read it; native/Lights.cpp sizes the buffer: RT_LG_BYTES)
#define RT_LG_DIM      16u
#define RT_LG_HALF     8
#define RT_LG_LEVELS   5u
#define RT_LG_CELL0    1.5        // m; levels cover +-12, 24, 48, 96, 192 m around the camera
#define RT_LG_PER_LEVEL (RT_LG_DIM * RT_LG_DIM * RT_LG_DIM)
#define RT_LG_CELLS    (RT_LG_LEVELS * RT_LG_PER_LEVEL)          // 20480
#define RT_LG_ENTRIES  16u
#define RT_LG_STRIDE   208u       // bytes per cell
#define RT_LG_HEADER   16u        // word 0: gSize.w of the newest build
// words of a cell
#define RT_LGW_TAG     0u         // 0x80000000 | world cell coordinates (10 bits each)
#define RT_LGW_HDR     1u         // bits 0..4 table size, 5..8 record shift (1 in 2^shift ray outcomes is counted), 16..31 eps
#define RT_LGW_ENTRY   2u         // 16 words: light row (8 bits) | visibility estimate x 255 (8) | cumulative q x 65535 (16)
#define RT_LGW_MASK    18u        // 8 words: 256-bit set of the table's light rows
#define RT_LGW_STAT    26u        // 16 words: ray outcomes since the build, visible << 16 | traced
#define RT_LGW_REACH   42u        // 8 words: 256-bit set of EVERY light row whose bound over the cell is > 0 (culling list)
#define RT_LGW_BASE    50u        // gLights.z the table was built from (the next build reads the previous rows by it)
#define RT_LG_VFLOOR   0.1
#define RT_LG_VPRIOR   0.5
#define RT_LG_INVALID  0xFFFFFFFFu
#define RT_LG_NOENTRY  0xFFu

// Callers of the old per-wave light CDF (trace_refl.hlsl) still call this; the grid needs no per-thread setup.
void RtLampsStage(uint gtid) { }

float RtLampReach2(RtLightGpu L)
{
    const uint type = L.typeFlags & 0xFFu;
    if (type == RT_LIGHT_RECT) return L.range * L.range + L.boxX * L.boxX + L.boxY * L.boxY;
    if (type == RT_LIGHT_TUBE) { const float r = L.range + L.sizeA; return r * r; }
    if (type == RT_LIGHT_POINT || type == RT_LIGHT_SPOT) return L.range * L.range;
    return -1.0;
}

// Bound of RtLampWeight over the box [lo, hi]: > 0 wherever the weight can be > 0 at a point of the box.
float RtLgBound(RtLightGpu L, float3 lo, float3 hi)
{
    const uint type = L.typeFlags & 0xFFu;
    const float3 d = max(lo - L.pos, 0.0) + max(L.pos - hi, 0.0);
    const float d2 = dot(d, d);
    if (!(d2 < RtLampReach2(L))) return 0.0;
    const float3 C = 0.5 * (lo + hi), hx = 0.5 * (hi - lo);
    float g = RtLampLum(L.color);
    if (type == RT_LIGHT_POINT || type == RT_LIGHT_SPOT)
    {
        g *= RtUnityAtten(min(d2 / max(L.range * L.range, 1.0e-6), 0.999));
        if (type == RT_LIGHT_SPOT)
        {   // the box's bounding sphere entirely outside the cone: the smoothstep is 0 at every point
            const float rho = length(hx);
            const float3 v = C - L.pos;
            const float dv = length(v);
            if (dv > rho)
            {
                const float cosT = dot(v, L.dir) / dv, sinA = rho / dv, cosA = sqrt(saturate(1.0 - sinA * sinA));
                const float sinT = sqrt(saturate(1.0 - cosT * cosT));
                if (cosT < cosA && cosT * cosA + sinT * sinA < L.cosOuter - 1.0e-4) return 0.0;
            }
        }
    }
    else if (type == RT_LIGHT_RECT)
    {
        if (dot(C - L.pos, L.dir) + dot(hx, abs(L.dir)) <= 0.0) return 0.0;   // the whole box behind the emitter
        const float A = 4.0 * L.sizeA * L.sizeB;
        g *= A * 1.155 * (RT_AREA_AMP / RT_LAMP_PI) / (d2 + A);
    }
    g = max(g, 1.0e-6);
    return g * g;
}

// Identity of a light row across frames: the row's stable id (RtLightDesc.cookie, written by C#), else its position bits
// (a moving light without an id gets a new key every frame and starts from the prior)
uint RtLgKey(RtLightGpu L)
{
    if (L.cookie != 0u) return RtPcg(L.cookie ^ 0x6C8E9CF5u);
    return RtPcg(asuint(L.pos.x) ^ RtPcg(asuint(L.pos.y) ^ RtPcg(asuint(L.pos.z) ^ (L.typeFlags & 0xFFu))));
}

uint3 RtLgWrap(int3 c) { return uint3(c) & (RT_LG_DIM - 1u); }   // RT_LG_DIM: a power of two
uint  RtLgSlot(uint level, int3 c) { const uint3 w = RtLgWrap(c); return ((level * RT_LG_DIM + w.z) * RT_LG_DIM + w.y) * RT_LG_DIM + w.x; }
float RtLgCellSize(uint level) { return RT_LG_CELL0 * float(1u << level); }
// 1 / cell size (RT_LG_CELL0 x 2^level): the same constants in the build and the lookup, so both put the camera in the
// same cell
static const float kRtLgInv[RT_LG_LEVELS] = { 1.0 / 1.5, 1.0 / 3.0, 1.0 / 6.0, 1.0 / 12.0, 1.0 / 24.0 };
int3 RtLgCell(float3 P, uint level) { return int3(floor(P * kRtLgInv[level])); }
uint RtLgTag(int3 c) { return 0x80000000u | (uint(c.x) & 0x3FFu) | ((uint(c.y) & 0x3FFu) << 10) | ((uint(c.z) & 0x3FFu) << 20); }

// The cell (byte offset into RtLightGrid) of point P, RT_LG_INVALID outside the grid, when no build ran this frame, or
// when the slot does not hold P's cell; hdr = the cell's header word.
uint RtLgFind(float3 P, out uint hdr)
{
    hdr = 0u;
    if (RtLightGrid.Load(0u) != gSize.w) return RT_LG_INVALID;
    [unroll] for (uint l = 0u; l < RT_LG_LEVELS; ++l)
    {
        const int3 c = RtLgCell(P, l), d = c - RtLgCell(gCameraPos.xyz, l);
        if (all(d >= -RT_LG_HALF) && all(d < RT_LG_HALF))
        {
            const uint cell = RT_LG_HEADER + RtLgSlot(l, c) * RT_LG_STRIDE;
            const uint2 th = RtLightGrid.Load2(cell + RT_LGW_TAG * 4u);   // tag, header
            hdr = th.y;
            return th.x == RtLgTag(c) ? cell : RT_LG_INVALID;
        }
    }
    return RT_LG_INVALID;
}
bool  RtLgReaches(uint cell, uint row) { return ((RtLightGrid.Load(cell + (RT_LGW_REACH + (row >> 5)) * 4u) >> (row & 31u)) & 1u) != 0u; }
float RtLgVis(uint entryWord) { return max(float((entryWord >> 8) & 0xFFu) * (1.0 / 255.0), RT_LG_VFLOOR); }
uint  RtLgQ(uint entryWord)   { return entryWord >> 16; }

// Count one shadow-ray outcome for table entry e of the cell (1 in 2^shift of them, chosen at random).
void RtLgRecord(uint cell, uint e, bool visible, uint shift, inout uint rng)
{
    if (cell == RT_LG_INVALID || e >= RT_LG_ENTRIES) return;
    if (shift > 0u && RtRand(rng) >= exp2(-float(shift))) return;
    RtLightGrid.InterlockedAdd(cell + (RT_LGW_STAT + e) * 4u, visible ? 0x10001u : 1u);
}

// one step of the streaming reservoir (one uniform per sample re-used through the stream)
void RtResStep(uint i, float w, inout float wSum, inout float u0, inout float u1, inout uint pick0, inout uint pick1,
               inout float w0, inout float w1)
{
    wSum += w;
    const float p = w / wSum;
    if (u0 < p) { pick0 = i; w0 = w; u0 = saturate(u0 / p); } else u0 = saturate((u0 - p) / (1.0 - p));
    if (u1 <= 1.0) { if (u1 < p) { pick1 = i; w1 = w; u1 = saturate(u1 / p); } else u1 = saturate((u1 - p) / (1.0 - p)); }
}

// Lamp irradiance at a GI hit, linear (the caller multiplies by the hit albedo, like the sun term). restLum: luminance of
// the hit's other irradiance (sky + sun), used only by the shadow-ray roulette.
// The picked light(s): exact E, firefly clamp, shadow-ray roulette, shadow ray (shared by every selection method). w0 / w1:
// the selection weights of the picks, wSum: their normaliser (estimate = E x wSum / w). cell / e0 / e1 / shift: where the
// shadow-ray outcome is counted (RT_LG_INVALID: nowhere).
float3 RtLampShade(float3 hitPos, float3 nHit, float restLum, uint seed, uint samples, uint pick0, uint pick1, float w0, float w1,
                   float wSum, uint cell, uint e0, uint e1, uint shift, inout uint rng, inout uint stLampRays, inout uint stLampBlock,
                   inout uint stNonOpaque)
{
    const uint base = gLights.z;
    if (!(wSum > 0.0)) return 0.0;

    float3 acc = 0.0;
    for (uint s = 0u; s < samples; ++s)
    {
        const uint   pk = s == 0u ? pick0 : pick1;
        const float  w  = s == 0u ? w0 : w1;
        if (pk == 0xFFFFFFFFu) continue;
        const RtLightGpu L = Lights[base + pk];
        const float3 E = RtLampE(L, hitPos, nHit);
        if (!(RtLampLum(E) > 0.0)) continue;                           // proposal > 0 where the light adds nothing
        float3 est = E * (wSum / w);
        const float l = RtLampLum(est);
        if (l > gLamp.z && gLamp.z > 0.0) est *= gLamp.z / l;          // firefly clamp in luminance (keeps the hue)
        // Russian roulette on the shadow ray (unbiased: E[est x vis / q x [u < q]] = est x vis); skipped samples cost no ray
        const float q = saturate(RtLampLum(est) / (RT_LAMP_RR_K * restLum * float(samples) + s_lampRrFloor));
        if (q < 1.0)
        {
            if (RtRand(rng) >= q) continue;
            est *= 1.0 / q;
        }
        float2 u;
        u.x = RtRand(rng);
        u.y = RtRand(rng);
        const float3 target = RtLampPoint(L, u);
        const float3 toL = target - hitPos;
        const float  dist = length(toL);
        float vis = 1.0;
        if ((L.typeFlags & RT_LIGHTF_SHADOW) != 0u && dist > gSun.z + max(gLamp.y, 0.05))
        {
            RayDesc ray;
            ray.Origin    = hitPos;
            ray.Direction = toL / dist;
            ray.TMin      = gSun.z;
            ray.TMax      = dist - max(gLamp.y, 0.05);
            const bool blocked = RtTraceBlocked(ray, RT_RAY_LAMP, seed, stNonOpaque);
            stLampRays += 1u;
            stLampBlock += blocked ? 1u : 0u;
            vis = blocked ? 0.0 : 1.0;
            RtLgRecord(cell, s == 0u ? e0 : e1, !blocked, shift, rng);
        }
        acc += est * vis;
    }
    return acc * (gLamp.x / float(samples));
}

// Many lights (> 8): the light grid above. samples: 1 or 2 picks (the second bounce passes 1).
// risM: RIS candidates drawn from the cell (a literal at every call site, so the loop unrolls).
float3 RtLampsAtHitN(float3 hitPos, float3 nHit, float restLum, uint seed, uint samples, uint risM, inout uint rng, inout uint stLampRays,
                     inout uint stLampBlock, inout uint stNonOpaque)
{
    const uint n = min(gLights.x, RT_MAX_LIGHTS);
    if (n == 0u || gLamp.x <= 0.0) return 0.0;
    const uint base = gLights.z;
    uint hdr;
    const uint cell = RtLgFind(hitPos, hdr);
    uint  pick0 = 0xFFFFFFFFu, pick1 = 0xFFFFFFFFu, e0 = RT_LG_NOENTRY, e1 = RT_LG_NOENTRY, shift = 0u;
    float w0 = 0.0, w1 = 0.0, wSum = 0.0;
    if (cell == RT_LG_INVALID)
    {   // outside the grid: RIS over uniform candidates (p = 1/n)
        float rs = 0.0;
        for (uint m = 0u; m < RT_LAMP_RIS_M; ++m)
        {
            const uint j = min((uint)(RtRand(rng) * float(n)), n - 1u);
            const float w = RtLampWeight(Lights[base + j], hitPos, nHit);
            if (!(w > 0.0)) continue;
            const float r = w * float(n);
            rs += r;
            if (RtRand(rng) * rs < r) { pick0 = j; w0 = w; }
            if (samples > 1u && RtRand(rng) * rs < r) { pick1 = j; w1 = w; }
        }
        wSum = rs * (1.0 / float(RT_LAMP_RIS_M));
    }
    else
    {
        const uint cnt = hdr & 0x1Fu;
        const float eps = float(hdr >> 16) * (1.0 / 65535.0);
        shift = (hdr >> 5) & 0xFu;
        if (cnt == 0u && !(eps > 0.0)) return 0.0;                      // no light reaches this cell
        if (!(eps > 0.0) && cnt <= RT_LAMP_EXACT_MAX)
        {   // exact reservoir over the table, target = weight x visibility
            const uint4 ew = RtLightGrid.Load4(cell + RT_LGW_ENTRY * 4u);
            float u0 = RtRand(rng), u1 = samples > 1u ? RtRand(rng) : 2.0;
            [unroll] for (uint e = 0u; e < RT_LAMP_EXACT_MAX; ++e)
            {
                if (e >= cnt) break;
                const uint j = ew[e] & 0xFFu;
                const float t = RtLampWeight(Lights[base + j], hitPos, nHit) * RtLgVis(ew[e]);
                if (!(t > 0.0)) continue;
                wSum += t;
                const float p = t / wSum;
                if (u0 < p) { pick0 = j; w0 = t; e0 = e; u0 = saturate(u0 / p); } else u0 = saturate((u0 - p) / (1.0 - p));
                if (u1 <= 1.0) { if (u1 < p) { pick1 = j; w1 = t; e1 = e; u1 = saturate(u1 / p); } else u1 = saturate((u1 - p) / (1.0 - p)); }
            }
        }
        else
        {   // RIS: candidates from (1 - eps) x table + eps x uniform over the rows outside the table
            const float pTail = eps / float(n);
            float rs = 0.0;
            for (uint m = 0u; m < risM; ++m)
            {
                const float u = RtRand(rng);
                uint j, e;
                float p, v;
                if (u < eps)
                {
                    j = min((uint)(RtRand(rng) * float(n)), n - 1u);
                    const uint mk = RtLightGrid.Load(cell + (RT_LGW_MASK + (j >> 5)) * 4u);
                    const uint rk = RtLightGrid.Load(cell + (RT_LGW_REACH + (j >> 5)) * 4u);
                    // a table light (only the table branch draws it) or one that cannot reach the cell: no candidate
                    if ((((mk >> (j & 31u)) & 1u) != 0u) || (((rk >> (j & 31u)) & 1u) == 0u)) continue;
                    e = RT_LG_NOENTRY; p = pTail; v = RT_LG_VPRIOR;
                }
                else
                {
                    const uint x = min((uint)((u - eps) / (1.0 - eps) * 65535.0), 65534u);
                    uint k = 0u;                                          // first entry with q > x (entries past the table: q = 65535)
                    [unroll] for (uint st = 8u; st > 0u; st >>= 1u)
                        if (RtLgQ(RtLightGrid.Load(cell + (RT_LGW_ENTRY + k + st - 1u) * 4u)) <= x) k += st;
                    const uint word = RtLightGrid.Load(cell + (RT_LGW_ENTRY + k) * 4u);
                    const uint qPrev = k > 0u ? RtLgQ(RtLightGrid.Load(cell + (RT_LGW_ENTRY + k - 1u) * 4u)) : 0u;
                    j = word & 0xFFu; e = k; v = RtLgVis(word);
                    p = (1.0 - eps) * float(RtLgQ(word) - qPrev) * (1.0 / 65535.0);
                }
                const float t = RtLampWeight(Lights[base + j], hitPos, nHit) * v;
                if (!(t > 0.0) || !(p > 0.0)) continue;
                const float r = t / p;
                rs += r;
                if (RtRand(rng) * rs < r) { pick0 = j; w0 = t; e0 = e; }
                if (samples > 1u && RtRand(rng) * rs < r) { pick1 = j; w1 = t; e1 = e; }
            }
            wSum = rs * (1.0 / float(risM));
        }
    }
    return RtLampShade(hitPos, nHit, restLum, seed, samples, pick0, pick1, w0, w1, wSum, cell, e0, e1, shift, rng, stLampRays,
                       stLampBlock, stNonOpaque);
}

float3 RtLampsAtHit(float3 hitPos, float3 nHit, float restLum, uint seed, inout uint rng, inout uint stLampRays,
                    inout uint stLampBlock, inout uint stNonOpaque)
{
    return RtLampsAtHitN(hitPos, nHit, restLum, seed, clamp(gLights.y, 1u, 2u), RT_LAMP_RIS_M, rng, stLampRays, stLampBlock, stNonOpaque);
}

// The few-lights path (CSTraceGiFewLamps, gLights.x <= 8): the exact streaming reservoir over all K lights (no wave CDF /
// RIS: fewer registers; with <= 8 lights the loop is short). Same estimator as the sparse path above, plus the roulette.
float3 RtLampsAtHitFew(float3 hitPos, float3 nHit, float restLum, uint seed, inout uint rng, inout uint stLampRays,
                       inout uint stLampBlock, inout uint stNonOpaque)
{
    const uint n = min(gLights.x, RT_MAX_LIGHTS);
    if (n == 0u || gLamp.x <= 0.0) return 0.0;
    const uint base = gLights.z;
    const uint samples = clamp(gLights.y, 1u, 2u);
    float  u0 = RtRand(rng), u1 = samples > 1u ? RtRand(rng) : 2.0;
    float  wSum = 0.0;
    uint   pick0 = 0xFFFFFFFFu, pick1 = 0xFFFFFFFFu;
    float  w0 = 0.0, w1 = 0.0;
    for (uint i = 0u; i < n; ++i)
    {
        const float w = RtLampWeight(Lights[base + i], hitPos, nHit);
        if (w > 0.0) RtResStep(i, w, wSum, u0, u1, pick0, pick1, w0, w1);
    }
    return RtLampShade(hitPos, nHit, restLum, seed, samples, pick0, pick1, w0, w1, wSum, RT_LG_INVALID, RT_LG_NOENTRY,
                       RT_LG_NOENTRY, 0u, rng, stLampRays, stLampBlock, stNonOpaque);
}

// Debug view 13: InIndoor.a, or (gLights.w == 1) the direct lamp value sum(B_i) at the G-buffer pixel (gamma, white albedo).
float3 RtDebugIndoor(uint2 px)
{
    if ((gLights.w & 0xFFu) != 1u) return InIndoor[px].aaa;
    const float dd = InDepth[px];
    if (RtIsSky(dd)) return 0.0;
    const float3 P = RtWorldPos(RtViewPos(px, dd));
    float3 nrm = InGBuffer2[px].xyz * 2.0 - 1.0;
    const float nl2 = dot(nrm, nrm);
    nrm = nl2 > 1.0e-6 ? nrm * rsqrt(nl2) : float3(0.0, 1.0, 0.0);
    const uint n = min(gLights.x, RT_MAX_LIGHTS);
    float3 B = 0.0;
    for (uint i = 0u; i < n; ++i)
    {
        const RtLightGpu L = Lights[gLights.z + i];
        B += L.color * RtLampShape(L, P, nrm);
    }
    return B;                                                         // the game's own value: no Lamp strength here
}

// ---- direct-light shadows ----------------------------------------------------------------------------------------------
// The game keeps drawing every light's direct term. For the few lights C# picks (gReserved0.w rows flagged RT_LIGHTF_DIRECT,
// right after the gLights.x light rows and the gReserved0.y hint rows) C# switches the game's own shadow for that light off
// (shadowStrength / shadows); CSTraceDirect (trace_direct.hlsl, list B) computes the shadowed part into the deficit texture
// (u14) and CSCompositeDirect takes it out again:
//   colour -= w x (1 - V_rt) x B,   B = exactly what Hidden/Internal-DeferredShadingEFT (HDR POINT / SPOT, no shadow) added
// to this pixel for that light (its stock BRDF: Disney diffuse + GGX, gamma-space sqrt specular, read from the game's DXBC).
// Lit pixels are never touched (V = 1), so the game's brightness and look stay exactly as they are; an error in B only
// changes how dark the shadow gets. V_rt = one shadow ray from the pixel to the light (hard shadow; sizeA > 0: a random
// point on a sphere of that radius, soft edge). No denoiser: a ray to a point is deterministic, FSR 4 anti-aliases the edge.
// DIRECT row fields (RtLightDesc): pos, range = Unity range; color = the game's _LightColor (light.color x light.intensity
// in a gamma project: no fade, no scale); typeFlags = POINT or SPOT | RT_LIGHTF_DIRECT; dir = transform.forward;
// cosOuter = cos(spotAngle / 2); tangentOct = spot: transform.right (RtPackSnorm16x2(RtOctEncodeSigned)); sizeA = emitter
// radius for the shadow ray (0 = hard); boxX = shadow-ray end bias m (0 = gLamp.y); boxY = blend weight w 0..1 (fade in/out);
// cookie = the stable light id (ignored here); the shadow always uses Unity's default spot cookie ("Soft", fitted analytically below).
#define RT_LIGHTF_DIRECT 0x1000u
#define RT_DIRECT_MAX    16u
#define RT_DEBUG_DIRECT  18u      // debug view: the deficit x 4 (what the direct-shadow pass takes out)
// ---- skinned characters: a DIRECT row flagged RT_LIGHTF_SKIP_LOCAL (the player's own light) is not shadowed by
// RT_MASK_LOCAL instances (the player's own view model and body), as the game hides the gun from its own flashlight.
#define RT_LIGHTF_SKIP_LOCAL 0x01000000u
uint RtDirectRowMask(uint typeFlags)
{
    const uint m = RtRayMask(RT_RAY_LAMP);
    return (typeFlags & RT_LIGHTF_SKIP_LOCAL) != 0u ? (m & ~RT_MASK_LOCAL) : m;
}
// ---- end skinned characters

// Stochastic tier ("shadows from all lamps"): RT_LIGHTF_DIRECT_MANY rows right after the exact rows, count in gLights.w
// bits 8..15. Same row fields as a DIRECT row; boxY = w = (1 - the game's own shadow strength) x fade (C# leaves the game's
// shadow alone, so B x ((1 - s) V + s S_game) blends the two linearly), cookie = stable id (non-zero). Per pixel (trace_direct.hlsl):
//   sum = sum_i w_i B_i, the strongest (rays - 1) lights traced exactly, one more ray picks among the rest by lum(w_i B_i):
//   f = [sum_exact lum_k (1 - V_k) + S_rest (1 - V_pick)] / sum lum   (unbiased luminance-weighted shadow fraction)
// f is accumulated over frames (history dropped when the dominant light, sum or depth changes) and filtered (direct_filter.hlsl);
// the deficit is saturate(f) x sum of THIS frame, so it never exceeds the light present now and a light that turns off takes
// its share out the same frame. Other features may add rows of their own flags only after these rows.
#define RT_LIGHTF_DIRECT_MANY 0x2000u
#define RT_DIRECT_MANY_MAX    64u
uint RtDirectExactCount()  { return min(gReserved0.w, RT_DIRECT_MAX); }
uint RtDirectExactFirst()  { return gLights.z + gLights.x + gReserved0.y; }
uint RtDirectManyFirst()   { return RtDirectExactFirst() + RtDirectExactCount(); }
// Count clamped to the slot's rows (rows past the submitted count are zero and fail the flag test anyway).
uint RtDirectManyCount()
{
    const uint used = gLights.x + gReserved0.y + RtDirectExactCount();
    return used >= RT_MAX_LIGHTS ? 0u : min(min((gLights.w >> 8) & 0xFFu, RT_DIRECT_MANY_MAX), RT_MAX_LIGHTS - used);
}
// First row after the light-shadow rows (exact + stochastic): where rows of later features start.
uint RtDirectRowsEnd()     { return RtDirectManyFirst() + RtDirectManyCount(); }
// ---- area-shadow records (AreaLights.hlsli): a block of 2 rows per record right after the light-shadow rows above,
// count in gReserved0.z bits 16..23 (clamped to the slot's rows). Rows of later features start at RtAreaRowsEnd().
#define RT_AREA_MAX 48u
uint RtAreaFirst() { return RtDirectRowsEnd(); }
uint RtAreaCount()
{
    const uint used = gLights.x + gReserved0.y + RtDirectExactCount() + RtDirectManyCount();
    return used >= RT_MAX_LIGHTS ? 0u : min(min((gReserved0.z >> 16) & 0xFFu, RT_AREA_MAX), (RT_MAX_LIGHTS - used) / 2u);
}
uint RtAreaRowsEnd() { return RtAreaFirst() + 2u * RtAreaCount(); }
// ---- end area-light shadows
uint RtDirectManyRays()    { return clamp((gLights.w >> 16) & 0xFu, 1u, 3u); }
// gLights.w bit 28: checkerboard - each frame only half the 8x8 pixel groups trace (alternating); the others keep their history.
bool RtDirectManyCheckerboard() { return (gLights.w & 0x10000000u) != 0u; }
float RtDirectManyHistCap(){ const uint c = (gLights.w >> 20) & 0xFFu; return c == 0u ? 16.0 : float(clamp(c, 2u, 64u)); }
// 16-bit hash of a stable light id (0 = none).
uint RtDirectIdHash(uint id) { const uint h = (id ^ (id >> 16)) & 0xFFFFu; return id == 0u ? 0u : (h == 0u ? 1u : h); }

// Unity's default spot cookie (unity default resources "Soft", 128x128 Alpha8) as a function of the radius in cookie uv
// (rho = 1 at the edge of the cone): measured 1.0 up to rho 0.625, 0.80-0.85 at 0.75, 0.24-0.30 at 0.875, 0 at 1.
float RtSoftCookie(float2 uv) { const float rho = length(uv * 2.0 - 1.0); return smoothstep(0.98, 0.66, rho); }

// What the game's light pass added for light L at P (gamma frame values: albedo / spec as the game stores them).
float3 RtGameLightTerm(RtLightGpu L, float3 P, float3 N, float3 V, float3 albedo, float3 spec, float smoothness)
{
    const float3 tl = L.pos - P;
    const float  d2 = dot(tl, tl);
    const float  x  = d2 / max(L.range * L.range, 1.0e-6);              // _LightPos.w = 1 / range^2
    float atten = RtUnityAtten(x);                                      // _LightTextureB0
    if (!(atten > 0.0)) return 0.0;
    if ((L.typeFlags & 0xFFu) == RT_LIGHT_SPOT)
    {
        // unity_WorldToLight (spot): uv = 0.5 + 0.5 cot(angle / 2) (x_l, y_l) / z_l, and the stock "w < 0" test = in front
        const float3 R  = RtUnpackTriNormal(L.tangentOct);
        const float3 U  = cross(L.dir, R);
        const float  zl = dot(-tl, L.dir);
        if (!(zl > 0.0)) return 0.0;
        const float  co = clamp(L.cosOuter, -0.9999, 0.9999);
        const float  cot = co * rsqrt(max(1.0 - co * co, 1.0e-8));
        const float2 uv = 0.5 + 0.5 * cot * float2(dot(-tl, R), dot(-tl, U)) / zl;
        atten *= RtSoftCookie(uv);                                      // Unity's default cookie (a cookie atlas would need its own row field)
        if (!(atten > 0.0)) return 0.0;
    }
    const float3 col = L.color * atten;
    const float3 l   = tl * rsqrt(max(d2, 1.0e-12));
    const float3 h   = (l + V) * rsqrt(max(dot(l + V, l + V), 1.0e-3));
    const float  nl  = saturate(dot(N, l));
    if (!(nl > 0.0)) return 0.0;
    const float  nh  = saturate(dot(N, h));
    const float  lh  = saturate(dot(l, h));
    const float  nv  = abs(dot(N, V));
    const float  pr  = 1.0 - smoothness;                                // perceptual roughness
    const float  a   = max(pr * pr, 0.002);
    const float  a2  = a * a;
    float dd = (nh * a2 - nh) * nh + 1.0;
    const float  D   = a2 * 0.31830988 / (dd * dd + 1.0e-7);
    const float  vis = 0.5 / (nl * (nv * (1.0 - a) + a) + nv * (nl * (1.0 - a) + a) + 1.0e-5);
    float spTerm = sqrt(max(D * vis * 3.14159274, 1.0e-4)) * nl;        // gamma space: sqrt
    spTerm *= any(spec != 0.0) ? 1.0 : 0.0;
    const float  fl  = pow(1.0 - lh, 5.0);
    const float3 F   = spec + (1.0 - spec) * fl;
    const float  fd90m1 = 2.0 * lh * lh * pr - 0.5;                    // Fd90 - 1
    const float  diff = (1.0 + fd90m1 * pow(1.0 - nl, 5.0)) * (1.0 + fd90m1 * pow(1.0 - nv, 5.0)) * nl;
    return max(albedo, 0.0) * col * diff + F * col * spTerm;
}

// The deficit at one G-buffer pixel: sum over the DIRECT rows of w x (1 - V) x B (the frame's space). P, N world; viewDist m.
float3 RtDirectDeficit(uint2 px, float3 P, float3 N, float viewDist, bool gamma, inout uint stRays, inout uint stBlocked)
{
    const uint n = min(gReserved0.w, RT_DIRECT_MAX);
    if (n == 0u) return 0.0;
    const uint first = gLights.z + gLights.x + gReserved0.y;
    const float4 g0 = InGBuffer0[px], g1 = InGBuffer1[px];
    const float3 albedo = gamma ? RtLinearToSrgb(g0.rgb) : g0.rgb;     // the values the game's light pass multiplies
    const float3 spec   = gamma ? RtLinearToSrgb(g1.rgb) : g1.rgb;
    const float3 V = normalize(gCameraPos.xyz - P);
    const float3 origin = RtRayOrigin(P, N, viewDist);
    uint rng = RtRngInit(px, 11u);
    const uint seed = RtRngInit(px, 12u);
    uint stNo = 0u;
    float3 deficit = 0.0;
    for (uint i = 0u; i < n; ++i)
    {
        const RtLightGpu L = Lights[first + i];
        if ((L.typeFlags & RT_LIGHTF_DIRECT) == 0u) continue;
        const float w = saturate(L.boxY);
        if (!(w > 0.0)) continue;
        const float3 B = RtGameLightTerm(L, P, N, V, albedo, spec, g1.a);
        if (!(RtLampLum(B) > 1.0e-5)) continue;
        float2 u; u.x = RtRand(rng); u.y = RtRand(rng);
        const float3 target = L.sizeA > 0.0 ? RtLampPoint(L, u) : L.pos;
        const float3 toL = target - origin;
        const float  dist = length(toL);
        const float  endBias = L.boxX > 0.0 ? L.boxX : max(gLamp.y, 0.02);
        if (!(dist > gSun.z + endBias)) continue;
        RayDesc ray;
        ray.Origin    = origin;
        ray.Direction = toL / dist;
        ray.TMin      = gSun.z;
        ray.TMax      = dist - endBias;
        const bool blocked = RtTraceBlockedMask(ray, RT_RAY_LAMP, RtDirectRowMask(L.typeFlags), seed, stNo);   // skinned characters: SKIP_LOCAL
        stRays += 1u;
        if (blocked) { stBlocked += 1u; deficit += w * B; }
    }
    return deficit;
}

// ---- glowing surfaces as lights (feature "emissive-surfaces") ----------------------------------------------------------
// RT_LIGHTF_EMIT_ADD rows sit in the exact block after the light-shadow rows (they carry no RT_LIGHTF_DIRECT, so
// RtDirectDeficit skips them) and ADD the light of a glowing surface the game draws no light for. Row: pos = centre of the
// glowing face, dir = front normal, tangentOct = axis T of sizeA (B = dir x T), sizeA / sizeB = half extents, color =
// linear radiance x strength, range = cut-off R, boxX = shadow-ray end bias (0 = 0.05 m), boxY = fade weight w.
// Irradiance at P (normal N), in the GI's linear units (no 1/pi): E = F x color x w x window, F = the one-sided rect's
// point-to-polygon form factor (Lambert), window = 1 inside 0.8 R falling to 0 at R. Nothing behind the face or beyond R.
// Visibility: one shadow ray to the face centre, or with RT_LIGHTF_EMIT_4 four to the fixed points +-0.5 of the half extents;
// deterministic (no random numbers, no history).
#ifndef RT_LIGHTF_EMIT_ADD
#define RT_LIGHTF_EMIT_ADD 0x04000000u
#define RT_LIGHTF_EMIT_4   0x08000000u
#endif

// Form factor of the rect (centre c, axes T / Bv with half extents a / b) seen from P with normal N (0..1).
float RtRectFormFactor(float3 c, float3 T, float3 Bv, float a, float b, float3 P, float3 N)
{
    float3 v[4];
    v[0] = normalize(c - T * a - Bv * b - P);
    v[1] = normalize(c + T * a - Bv * b - P);
    v[2] = normalize(c + T * a + Bv * b - P);
    v[3] = normalize(c - T * a + Bv * b - P);
    float3 phi = 0.0;
    [unroll] for (uint i = 0u; i < 4u; ++i)
    {
        const float3 p0 = v[i], p1 = v[(i + 1u) & 3u];
        const float  co = clamp(dot(p0, p1), -0.9999, 0.9999);
        const float  th = acos(co);
        phi += cross(p0, p1) * (th / sin(th));
    }
    phi *= 1.0 / (2.0 * RT_LAMP_PI);
    if (dot(phi, c - P) < 0.0) phi = -phi;                            // orientation-proof: toward the emitter
    return saturate(dot(N, phi));
}

// Unshadowed glow irradiance of row L at P (0 behind the face or beyond R).
float3 RtGlowE(RtLightGpu L, float3 P, float3 N)
{
    const float3 r = P - L.pos;
    const float  d = length(r);
    const float  R = L.range;
    if (!(d < R) || !(dot(r, L.dir) > 0.0)) return 0.0;
    const float3 T = RtLampTangent(L), Bv = cross(L.dir, T);
    const float  F = RtRectFormFactor(L.pos, T, Bv, L.sizeA, L.sizeB, P, N);
    const float  window = saturate((R - d) / max(0.2 * R, 1.0e-4));
    return F * window * saturate(L.boxY) * max(L.color, 0.0);
}

// Visibility of row L from origin: the unblocked share of its 1 or 4 fixed shadow points.
float RtGlowVis(RtLightGpu L, float3 origin, uint seed, inout uint stNo, inout uint stRays)
{
    const float3 T = RtLampTangent(L), Bv = cross(L.dir, T);
    const bool   four = (L.typeFlags & RT_LIGHTF_EMIT_4) != 0u;
    const uint   n = four ? 4u : 1u;
    const float  endBias = L.boxX > 0.0 ? L.boxX : 0.05;
    float open = 0.0;
    [loop] for (uint k = 0u; k < n; ++k)
    {
        float3 target = L.pos;
        if (four) target += T * (L.sizeA * ((k & 1u) != 0u ? 0.5 : -0.5)) + Bv * (L.sizeB * ((k & 2u) != 0u ? 0.5 : -0.5));
        const float3 toL = target - origin;
        const float  dist = length(toL);
        if (!(dist > gSun.z + endBias)) { open += 1.0; continue; }
        RayDesc ray;
        ray.Origin    = origin;
        ray.Direction = toL / dist;
        ray.TMin      = gSun.z;
        ray.TMax      = dist - endBias;
        stRays += 1u;
        if (!RtTraceBlockedMask(ray, RT_RAY_LAMP, RtRayMask(RT_RAY_LAMP), seed, stNo)) open += 1.0;
    }
    return open / float(n);
}

// Sum of the glow rows' irradiance at a G-buffer pixel (rgb) and the per-pixel cap (a = the largest contributing row colour
// in the frame's space). P, N world; viewDist m.
float4 RtGlowAt(float3 P, float3 N, float viewDist, bool gamma, uint2 px, inout uint stRays)
{
    const uint n = min(gReserved0.w, RT_DIRECT_MAX);
    const uint first = RtDirectExactFirst();
    const float3 origin = RtRayOrigin(P, N, viewDist);
    const uint seed = RtRngInit(px, 15u);
    uint stNo = 0u;
    float3 E = 0.0;
    float cap = 0.0;
    for (uint i = 0u; i < n; ++i)
    {
        const RtLightGpu L = Lights[first + i];
        if ((L.typeFlags & RT_LIGHTF_EMIT_ADD) == 0u) continue;
        const float3 e = RtGlowE(L, P, N);
        if (!(RtLampLum(e) > 0.0)) continue;
        const float vis = RtGlowVis(L, origin, seed, stNo, stRays);
        if (!(vis > 0.0)) continue;
        E += e * vis;
        const float3 c = max(L.color, 0.0);
        const float3 cf = gamma ? RtFrameGamma(c) : c;
        cap = max(cap, max(cf.r, max(cf.g, cf.b)));
    }
    return float4(E, cap);
}

#endif // TOASTRT_LIGHTS_HLSLI
