// AreaLights.hlsli - shadows for the game's AreaLight panels (the Labs ceiling lights). Included by area.hlsl after
// Bindings.hlsli, Rays.hlsli and Lights.hlsli.
//
// The game draws each AreaLight panel itself, after our composite (CameraEvent.AfterImageEffectsOpaque, Hidden/AreaLight,
// additive, gamma space). We keep that light and take out the part that is in shadow at a second apply point
// (RT_EVENT_AREA_APPLY, C# at BeforeForwardAlpha):  colour = max(colour - f x sum_i w_i B_i, 0).
//   B_i  exactly what the game's pass added for panel i (RtAreaGameTerm, read from the game's DXBC: e0613
//        diffuse pass, e0645 SPECULAR pass, e0617 / e0615 ShadowCube / inverted ShadowCube planes): LTC form factors
//        ("Real-Time Polygonal-Light Shading with Linearly Transformed Cosines") with the game's three lookup tables
//        (t21), horizon clipping, the Cg acos approximation the game's compiled shader uses, x clip box x ShadowCube x
//        (1 - inverted cube) x _LightColor.
//   f    the shadowed share of sum(w B) at the pixel: shadow rays to points spread uniformly over each panel's solid angle
//        ("An Area-Preserving Parametrization for Spherical Rectangles"), combined as a ratio estimator ("Combining Analytic
//        Direct Illumination and Stochastic Shadows"): per frame
//        s = sum_k l_k c_k (1 - V_k) / L and u = sum_k l_k c_k / L (l_k = lum(w_k B_k), L = sum of all l, c_k = the
//        sample's cosine weight / its expected value, so E[u] = 1); S and U are accumulated over frames and f = S / U is
//        filtered (area.hlsl). Texture detail stays exact: only f is filtered, B is this frame's.
// Records: 2 rows each (Lights.hlsli RtAreaFirst / RtAreaCount), the main row and its extension row (ToastRT.h "area-light shadows").
#ifndef TOASTRT_AREALIGHTS_HLSLI
#define TOASTRT_AREALIGHTS_HLSLI

#define RT_LIGHTF_AREA_DIRECT 0x8000u
#define RT_LIGHTF_AREA_EXT    0x02000000u
#define RT_AREA_EXT_CUBE      0x00010000u
#define RT_AREA_EXT_INVCUBE   0x00020000u
#define RT_AREA_EXT_SPECULAR  0x00040000u
#define RT_DEBUG_AREA_DEFICIT 24u   // the deficit x 4 (what CSAreaApply takes out)
#define RT_DEBUG_AREA_B       28u   // sum(w B): the game's own panel light at the pixel, unshadowed
#define RT_DEBUG_AREA_F       29u   // the filtered shadowed fraction f (grey; red = no value)
#define RT_AREA_LIGHT_Z       0.005 // the game's _LightVerts lie 5 mm in front of the transform (TransformPoint(.., 0.01) x 0.5)
#define RT_AREA_END_BIAS      0.06  // default shadow-ray end bias in front of the panel (m), main row cosInner = 0
#define RT_AREA_PI            3.14159274

uint  RtAreaExact()        { return min((gReserved0.z >> 24) & 7u, 4u); }   // panels traced exactly per pixel
bool  RtAreaCheckerboard() { return (gReserved0.z & 0x08000000u) != 0u; }
float RtAreaHistCap()      { const uint c = gReserved0.z >> 28; return c == 0u ? 20.0 : float(max(c * 4u, 2u)); }

// ---- panel geometry ------------------------------------------------------------------------------------------------
struct RtAreaPanel { float3 c; float3 T; float3 Bv; float3 N; float ha; float hb; };   // centre, right, up, forward, half sizes
RtAreaPanel RtAreaPanelOf(RtLightGpu L)
{
    RtAreaPanel p;
    p.T = RtLampTangent(L); p.N = L.dir; p.Bv = cross(L.dir, p.T);
    p.c = L.pos + L.dir * RT_AREA_LIGHT_Z;
    p.ha = L.sizeA; p.hb = L.sizeB;
    return p;
}

// ---- masks ---------------------------------------------------------------------------------------------------------
// Clip box (the game's _ClipCube + its stencil box): RtRectBoxMask, and the point must lie in the box's depth range
// (the stencil pass marks only pixels inside the box; the shader's own fade covers the far side).
float RtAreaClipMask(RtLightGpu L, RtAreaPanel p, float3 P)
{
    const float z = dot(P - L.pos, L.dir);
    if (!(z >= 0.0) || z > L.range) return 0.0;
    return RtRectBoxMask(L, p.T, p.Bv, P);
}
// One light-limiting box (SHADOWCUBEPLANES): the product over its 6 planes of smoothstep(saturate((h - d + 1e-4 + F) / 2F)),
// d = signed distance along the axis, both signs. F = 0 divides by zero exactly as the game does (a hard edge).
float RtAreaBoxPlanes(float3 P, float3 c, float3 axF, float3 axU, float3 h, float F)
{
    const float3 axX = normalize(cross(axF, axU));                    // the game's plane 3 normal: cross(forward, up)
    const float3 U = cross(axX, axF);                                 // re-orthonormalised up
    const float3 r = P - c;
    const float3 d = float3(dot(r, axX), dot(r, U), dot(r, axF));
    const float inv = 1.0 / (2.0 * F);
    const float3 lo = saturate((h - d + 1.0e-4 + F) * inv);
    const float3 hi = saturate((h + d + 1.0e-4 + F) * inv);
    const float3 a = lo * lo * (3.0 - 2.0 * lo), b = hi * hi * (3.0 - 2.0 * hi);
    return a.x * a.y * a.z * b.x * b.y * b.z;
}
// A box's up axis from its forward axis F and the angle psi around it (ToastRT.h "area-light shadows": psi measured in F's RtBasis frame).
float3 RtAreaBoxUp(float3 F, float psi)
{
    float3 t, b;
    RtBasis(F, t, b);
    return cos(psi) * t + sin(psi) * b;
}
// Clip box x ShadowCube x (1 - inverted cube) at P (0 = the game adds nothing there).
float RtAreaMask(RtLightGpu L, RtLightGpu X, RtAreaPanel p, float3 P)
{
    float m = RtAreaClipMask(L, p, P);
    if (!(m > 0.0)) return 0.0;
    if ((X.typeFlags & RT_AREA_EXT_CUBE) != 0u)
    {
        const float3 F = RtUnpackTriNormal(X.tangentOct);
        m *= RtAreaBoxPlanes(P, X.pos, F, RtAreaBoxUp(F, X.boxY), X.dir, X.range);
    }
    if ((X.typeFlags & RT_AREA_EXT_INVCUBE) != 0u && m > 0.0)
    {
        const float3 F = RtUnpackTriNormal(X.cookie);
        m *= 1.0 - RtAreaBoxPlanes(P, X.color, F, RtAreaBoxUp(F, X.hardness), float3(X.sizeA, X.sizeB, X.boxX), X.cosOuter);
    }
    return m;
}

// ---- polygon form factor (LTC) -------------------------------------------------------------------------------------
// acos as the game's compiled shader evaluates it: acos(t) ~ sqrt(1 - t) (c0 + c1 t + c2 t^2 + c3 t^3) on t = |x|, mirrored
// for x < 0 (pi - value); absolute error below 7e-5.
float RtAreaAcos(float x)
{
    const float t = abs(x);
    float poly = -0.0187293;
    poly = poly * t + 0.0742610;
    poly = poly * t - 0.2121144;
    poly = poly * t + 1.5707288;
    const float r = poly * sqrt(1.0 - t);
    return x < 0.0 ? RT_AREA_PI - r : r;
}
// Projected-solid-angle contribution of the great-circle arc from unit vector a to unit vector b: the arc angle th times
// the z component of the arc plane's unit normal, written as (th / sin th) x cross(a, b).z since |cross(a, b)| = sin th.
// The cosine is kept >= -0.9999 (an almost antipodal arc would divide by a vanishing sine) and th / sin th -> 1 as th -> 0.
float RtAreaEdge(float3 a, float3 b)
{
    const float th = RtAreaAcos(clamp(dot(a, b), -0.9999, 1.0));
    const float k = th > 0.0 ? th / sin(th) : 1.0;
    return k * cross(a, b).z;
}
// Adds vertex v (any length, z >= 0) to the running boundary sum: projects it onto the unit sphere and integrates the arc
// from the previous vertex; the first vertex is kept to close the loop.
void RtAreaPolyVertex(float3 v, inout float3 first, inout float3 prev, inout uint count, inout float sum)
{
    const float3 u = normalize(v);
    if (count == 0u) first = u;
    else sum += RtAreaEdge(prev, u);
    prev = u;
    ++count;
}
// Cosine-weighted form factor of the quad q0..q3 (already in the LTC's cosine space): the quad is clipped to the upper
// hemisphere z >= 0 one edge at a time (the clipped polygon has 0, 3, 4 or 5 corners and is never stored), its corners are
// projected onto the unit sphere and the arc contributions around its boundary are summed, x 1 / 2 pi (as 0.15915, the
// rounded constant of the game's shader), one-sided: a polygon wound the other way (back face) gives 0.
// Method: "Real-Time Polygonal-Light Shading with Linearly Transformed Cosines" (2016).
float RtAreaPolyIntegral(float3 q0, float3 q1, float3 q2, float3 q3)
{
    const float3 q[4] = { q0, q1, q2, q3 };
    float3 first = 0.0, prev = 0.0;
    uint count = 0u;
    float sum = 0.0;
    [unroll] for (uint i = 0u; i < 4u; ++i)
    {
        const float3 a = q[i], b = q[(i + 1u) & 3u];
        const bool inA = a.z >= 0.0, inB = b.z >= 0.0;
        if (inA) RtAreaPolyVertex(a, first, prev, count, sum);
        if (inA != inB) RtAreaPolyVertex(a + (b - a) * (a.z / (a.z - b.z)), first, prev, count, sum);   // the edge crosses z = 0
    }
    if (count >= 3u) sum += RtAreaEdge(prev, first);
    else sum = 0.0;
    return max(sum * 0.15915, 0.0);
}
// Corners relative to P in the (T1, N, T2) frame of the pixel, transformed by the inverse LTC matrix t of the table:
// X = t.x a + t.w n, Y = t.z b, Z = t.y a + n  (a, b, n = components along T1, T2, N; the game's register layout).
float RtAreaLtc(float4 t, float3 c[4])
{
    float3 q[4];
    [unroll] for (uint i = 0u; i < 4u; ++i) q[i] = float3(t.x * c[i].x + t.w * c[i].z, t.z * c[i].y, t.y * c[i].x + c[i].z);
    return RtAreaPolyIntegral(q[0], q[1], q[2], q[3]);
}

// What the game's area-light pass adds at P for panel L (gamma frame values: albedo / F0 as the game stores them),
// before the weight w; out ffDiff = the diffuse form factor (the sample weights of the visibility rays use it).
// The mask must be > 0 (caller).
float3 RtAreaGameTerm(RtLightGpu L, RtLightGpu X, RtAreaPanel p, float mask, float3 P, float3 N, float3 V, float3 albedo, float F0,
                      float smoothness, out float ffDiff)
{
    const float nv = dot(V, N);
    float3 T1 = V - N * nv;
    const float t1l = dot(T1, T1);
    T1 = t1l > 1.0e-12 ? T1 * rsqrt(t1l) : RtLampTangent(L);         // view along the normal: any tangent (the game: NaN)
    const float3 T2 = cross(N, T1);
    // the corners in the game's order: (1, 1), (1, -1), (-1, -1), (-1, 1) x half sizes, 5 mm in front of the transform
    const float3 ex = p.T * p.ha, ey = p.Bv * p.hb, o = p.c - P;
    const float3 w0 = o + ex + ey, w1 = o + ex - ey, w2 = o - ex - ey, w3 = o - ex + ey;
    float3 c[4];
    c[0] = float3(dot(w0, T1), dot(w0, T2), dot(w0, N));
    c[1] = float3(dot(w1, T1), dot(w1, T2), dot(w1, N));
    c[2] = float3(dot(w2, T1), dot(w2, T2), dot(w2, N));
    c[3] = float3(dot(w3, T1), dot(w3, T2), dot(w3, N));
    const float th = RtAreaAcos(nv) * 0.636942625;                    // the game's acos(N.V) / 1.57
    const bool spec = (X.typeFlags & RT_AREA_EXT_SPECULAR) != 0u;
    const float rough = 1.0 - clamp(smoothness, 0.01, 0.93);
    const float2 uv = float2(spec ? rough : 0.33, th);                // the diffuse-only pass looks the tables up at u = 0.33
    const float4 amp = AreaLut.SampleLevel(LinearClamp, float3(uv, 2.0), 0.0);
    ffDiff = RtAreaLtc(AreaLut.SampleLevel(LinearClamp, float3(uv, 0.0), 0.0), c);
    float3 b = albedo * (amp.x * ffDiff);
    if (spec)
    {
        const float ffSpec = RtAreaLtc(AreaLut.SampleLevel(LinearClamp, float3(uv, 1.0), 0.0), c);
        const float F = F0 + (1.0 - F0) * amp.z;
        b += ffSpec * amp.y * F * X.cosInner * RT_AREA_PI;            // grey, x _SpecularScale x pi (the game's pass)
    }
    return b * mask * L.color;
}

// ---- sampling the panel for the shadow rays ------------------------------------------------------------------------
// A point q on the rectangle (corner s0, orthogonal edges ex, ey) distributed uniformly in the solid angle it subtends at P;
// out S = that solid angle in steradians (the pdf is 1 / S; S = 0 means "no contribution"). Method: C. Urena, M. Fajardo,
// A. King, "An Area-Preserving Parametrization for Spherical Rectangles" (EGSR 2013). Local frame at P: x along ex, y along
// ey, the panel in the plane z = -zn (zn >= 0 its distance), corners x0 / x1, y0 / y1.
//   S = the four interior angles of the spherical rectangle minus 2 pi. Interior angle g_i = pi/2 - a_i with
//   a_i = atan2(p_i, zn r_i) (r_i = |corner|, p_i = the signed corner product below), which is atan2(|n x n'|, -n.n') of the two
//   edge-plane normals with both arguments scaled by |n||n'|; so S = -(a0 + a1 + a2 + a3) needs no 2 pi subtraction.
//   The cut x = xu that leaves the share u.x of S on its left: the paper's closed form with au = u.x S + 2 pi - g2 - g3
//   = pi + phi (phi = u.x S + a2 + a3), b0 / b1 = z of the normals of the planes through the edges y = y0 / y = y1.
//   Along x = xu, uniform solid angle = uniform h = y / sqrt(xu^2 + zn^2 + y^2): h interpolated with u.y and inverted.
// Guards: G1 a panel edge under 1 mm: S = 0. G2 P within 0.1 mm of the panel's plane, or G4 S < 2e-4 sr: uniform
// area sampling with its exact solid-angle density (S = area x cos / dist^2). G5 / G6 the quotient by sin(au) and cu multiplied
// out into one expression for xu, expanded so that grazing views keep their precision, no division by a vanishing root.
// G7 (1 - h)(1 + h) from non-cancelling forms, clamps. G8 q from the clamped fractions of the edges (stays on the rectangle).
float3 RtAreaSampleRect(float3 P, float3 s0, float3 ex, float3 ey, float2 u, out float S)
{
    S = 0.0;
    const float3 flat = s0 + ex * u.x + ey * u.y;                    // uniform in area (G1 / G4)
    const float lx = length(ex), ly = length(ey);
    if (!(lx >= 1.0e-3) || !(ly >= 1.0e-3)) return flat;              // G1
    const float3 X = ex / lx, Y = ey / ly;
    const float3 Z = normalize(cross(X, Y));
    const float3 d = s0 - P;
    const float zn = abs(dot(d, Z));
    const float x0 = dot(d, X), x1 = x0 + lx;
    const float y0 = dot(d, Y), y1 = y0 + ly;
    if (zn >= 1.0e-4)                                                 // G2
    {
        const float z2 = zn * zn;
        const float a0 = atan2(x1 * y0, zn * sqrt(x1 * x1 + y0 * y0 + z2));    // G3: corner (x1, y0)
        const float a1 = atan2(-x1 * y1, zn * sqrt(x1 * x1 + y1 * y1 + z2));   // corner (x1, y1)
        const float a2 = atan2(x0 * y1, zn * sqrt(x0 * x0 + y1 * y1 + z2));    // corner (x0, y1)
        const float a3 = atan2(-x0 * y0, zn * sqrt(x0 * x0 + y0 * y0 + z2));   // corner (x0, y0)
        const float sa = -(a0 + a1 + a2 + a3);
        if (sa >= 2.0e-4)                                             // G4
        {
            // b0 = -c0, b1 = c1: z of the normals of the planes through P and the edges y = y0, y = y1 (c = y / |(y, zn)|).
            // c1 + c0 and c1 - c0 without cancellation: (c1 + c0)(c1 - c0) = zn^2 (y1 - y0)(y1 + y0) / (k0^2 k1^2), c1 > c0.
            const float k0 = sqrt(y0 * y0 + z2), k1 = sqrt(y1 * y1 + z2);
            const float c0 = y0 / k0, c1 = y1 / k1;
            const float prod = z2 * ly * (y1 + y0) / (k0 * k0 * k1 * k1);
            const bool same = c0 * c1 > 0.0;
            const float cSum = same ? c1 + c0 : prod / (c1 - c0);
            const float cDif = same ? prod / (c1 + c0) : c1 - c0;
            // phi = au - pi. The paper's quotient (cos(au) b0 - b1) / sin(au) = np / sp with np = c1 - c0 cos(phi), expanded
            // around cos(phi) = -1 or +1 so that grazing views (b0, b1 -> 1) keep their digits (G5).
            float sh, ch;
            sincos(0.5 * (u.x * sa + a2 + a3), sh, ch);
            const float sp = 2.0 * sh * ch;
            const float np = abs(ch) <= abs(sh) ? cSum - c0 * (2.0 * ch * ch) : cDif + c0 * (2.0 * sh * sh);
            // xu = cu zn / sqrt(1 - cu^2) with cu multiplied out: = sg |sp| zn / sqrt(np^2 - sp^2 zn^2 / k0^2) (G5 / G6). At or
            // beyond the far edge (the root vanishes, or |xu| >= max(|x0|, |x1|), tested without dividing) xu is that edge.
            const float sg = np * sp > 0.0 ? 1.0 : -1.0;
            const float t = abs(sp) * zn / k0;
            const float qq = (abs(np) - t) * (abs(np) + t);
            const float num = abs(sp) * zn;
            const float m = max(abs(x0), abs(x1));
            const float xu = (!(qq > 0.0) || num >= m * sqrt(qq)) ? (sg > 0.0 ? x1 : x0) : clamp(sg * num * rsqrt(qq), x0, x1);
            // Along x = xu: h = y / sqrt(dd + y^2) linear in u.y; 1 - h and 1 + h each from the form that does not cancel (G7).
            const float dd = xu * xu + z2;
            const float j0 = sqrt(dd + y0 * y0), j1 = sqrt(dd + y1 * y1);
            const float h0 = y0 / j0, h1 = y1 / j1;
            const float m0 = y0 > 0.0 ? dd / (j0 * (j0 + y0)) : 1.0 - h0, m1 = y1 > 0.0 ? dd / (j1 * (j1 + y1)) : 1.0 - h1;
            const float p0 = y0 < 0.0 ? dd / (j0 * (j0 - y0)) : 1.0 + h0, p1 = y1 < 0.0 ? dd / (j1 * (j1 - y1)) : 1.0 + h1;
            const float hv = h0 + u.y * (h1 - h0);
            const float w = ((1.0 - u.y) * m0 + u.y * m1) * ((1.0 - u.y) * p0 + u.y * p1);
            const float yv = clamp(w > 0.0 ? hv * sqrt(dd) * rsqrt(w) : (hv > 0.0 ? y1 : y0), y0, y1);
            S = sa;                                                   // G8
            return s0 + ex * saturate((xu - x0) / lx) + ey * saturate((yv - y0) / ly);
        }
    }
    // G2 / G4: area sampling. The density of a uniform area sample in solid angle is area x cos / dist^2, cos = zn / dist; the
    // distance is floored at 0.1 mm (only P within 0.1 mm of the panel gets there), so S stays finite.
    const float3 v = flat - P;
    const float q2 = max(dot(v, v), 1.0e-8);
    S = lx * ly * zn * rsqrt(q2) / q2;
    return flat;
}

// Low-discrepancy pair per pixel, panel and frame: the R2 sequence over frames, offset per pixel and panel (Cranley-Patterson
// rotation by a hash): stratified in time at each pixel, uncorrelated between pixels.
float2 RtAreaR2(uint2 px, uint id, uint frame)
{
    const uint h = RtPcg(px.x + RtPcg(px.y + RtPcg(id * 0x9E3779B9u + 0x2545F491u)));
    const float2 o = float2(float(h & 0xFFFFu), float(h >> 16)) * (1.0 / 65536.0);
    return frac(o + float(frame & 0xFFFFu) * float2(0.754877666, 0.569840291));
}

// 16-bit hash of a stable id (0 = none), as Lights.hlsli RtDirectIdHash.
uint RtAreaIdHash(uint id) { const uint h = (id ^ (id >> 16)) & 0xFFFFu; return id == 0u ? 0u : (h == 0u ? 1u : h); }

#endif // TOASTRT_AREALIGHTS_HLSLI
