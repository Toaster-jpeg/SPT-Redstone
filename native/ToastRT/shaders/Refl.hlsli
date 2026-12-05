// Refl.hlsli - reflection helpers shared by trace_refl.hlsl and CSComposite: the game's own reflection term (so the composite
// can subtract it), sampling of the game's sky cubemap, and GGX reflection-direction sampling.
//
// The game's reflection term (EFT's Hidden/WriteScreenAmbient pass, set up by AmbientLight): added into RT3 at AfterLighting
// by "Custom Ambient", in the frame's (gamma) space:
//   spec = cube(R, mip) x saturate(R.y + _ReflectionBottomShade) x occ x occ2 x (1 - 0.28 x max(pr^2, 0.002) x pr)
//          x FresnelLerp(F0, saturate(smoothness + max(F0)), |N.V|) x _ReflectionIntensity x (1 - indoor) [x 0.25 on GPU grass]
//   cube = _MyGlobalReflectionProbe (AmbientLight.CubeRT: sky only, 128^2 ARGBHalf + mips), R = reflect(view ray, N),
//   mip = pr (1.7 - 0.7 pr) x 6, pr = 1 - smoothness, occ = GBuffer0.a, occ2 = 2 x occ where intensity == 1 and occ < 0.5.
// Unity's deferred reflection probes add nothing (realtime probes are off at every quality level);
// PPv2 SSR (when the player has it on) runs later on RT3 and is handled on the C# side (RtReflections: "Replace the game's SSR").
// Ours: the same weighting (without the (1 - indoor) factor: our rays see the room) x the denoised ray-traced radiance; the
// composite adds ours and subtracts the game's term exactly (same cube copy, same LOD formula, bilinear / nearest mip).
// Specular occlusion: where ours does not replace the game's term (rough surfaces, or our reflections off), the
// composite scales the game's term by RtSpecOcc, so the sky cube no longer glints where the sky cannot be seen.
#ifndef TOASTRT_REFL_HLSLI
#define TOASTRT_REFL_HLSLI
#include "DnScale.hlsli"   // RtDnRead4 (ReflDenoised at reduced denoiser resolution)

bool RtReflOn() { return RtHas(RT_CF_REFL) && gReflK.z > 0u; }   // native clears RT_CF_REFL without data; z = cube mips
// Specular occlusion on: a strength, the game's cube copy (native zeroes the whole block without a record) and the GI it reads.
bool RtSpecOccOn() { return gSpecOcc.x > 0.0 && gReflK.z > 0u && RtHas(RT_CF_GI); }

// The game's per-pixel weighting of a reflected radiance (frame space), without intensity and indoor factor.
float3 RtReflGameWeight(float3 f0, float smooth, float occ, float NdV)
{
    const float pr = 1.0 - smooth;
    const float f5 = pow(1.0 - abs(NdV), 5.0);
    const float grazing = saturate(smooth + max(f0.r, max(f0.g, f0.b)));
    const float3 F = f0 + f5 * (grazing.xxx - f0);
    const float surfRed = 1.0 - 0.28 * max(pr * pr, 0.002) * pr;
    return F * (occ * surfRed);
}
float RtReflOcc2(float intensity, float occ) { return (intensity == 1.0 && occ < 0.5) ? 2.0 * occ : 1.0; }

// TERRAIN (1.3 fix): which intensity our reflection and the left-over of the game's term use, per pixel. With the player's SSR on
// the game's pass runs at intensity 1, but "Replace game SSR" switches SSR off, so what the game draws (and what the compare key
// shows) is its no-SSR intensity: curve(Wetting) x AmbientLight.ReflectionIntensity, 0.2 dry on Customs (AmbientLight;
// logged "[rain] game reflection curve ... x 0.2"). Using 1 everywhere gave rough dry dielectrics (terrain, dirt, gravel) a sky
// sheen 5x the game's own ("snow" on Customs, 1.3). So the player's SSR intensity is kept only where a reflection is a
// picture (smooth: puddles, wet surfaces, polished) or the surface is a metal (the reflection is its whole colour); rough
// dielectrics take the game's own intensity. r = 0 keeps the SSR intensity (as 1.2), 1 = the game's own:
//   r = smoothstep(RT_REFL_SSR_PR0, RT_REFL_SSR_PR1, perceptual roughness) x (1 - smoothstep(RT_REFL_METAL0, RT_REFL_METAL1, max F0))
// (F0 as the game's pass reads it: a dielectric is ~0.22 in a gamma frame, 0.04 linear). Returns occ2 x intensity of the game's
// formula, blended, so r = 1 gives exactly the game's own term (no change of the left-over) and r = 0 exactly the 1.2 term.
#define RT_REFL_SSR_PR0 0.25
#define RT_REFL_SSR_PR1 0.45
#define RT_REFL_METAL0  0.40
#define RT_REFL_METAL1  0.65
// DENOISE (1.5.1, owner 2026-12-05, the "blue speckles"): in DRY weather smooth dielectrics follow the game's own strength too
// (dry road / concrete stains with perceptual roughness < 0.25 reflected the sky at the SSR strength, 5x the game's: blue-white
// blotches, strongest in shade). Rain = the fade band gRefl.z (C# FadeWidthNow = 0.1 + 0.1 x rain): wet from rain 0.02 on,
// full from 0.04, the same moment the game's wetting starts; puddles and wet surfaces then keep the player's SSR strength as
// before. Metals keep the SSR strength in any weather (their reflection is their colour).
float RtReflRoughShare(float pr, float3 f0)
{
    const float m = max(f0.r, max(f0.g, f0.b));
    const float wet = saturate((gRefl.z - 0.1) * 50.0 - 0.5);
    return lerp(1.0, smoothstep(RT_REFL_SSR_PR0, RT_REFL_SSR_PR1, pr), wet) * (1.0 - smoothstep(RT_REFL_METAL0, RT_REFL_METAL1, m));
}
float RtReflOurScale(float gameI, float ourI, float occ, float r)
{
    const float o = RtReflOcc2(ourI, occ) * ourI;
    return gameI == ourI ? o : lerp(o, RtReflOcc2(gameI, occ) * gameI, r);
}

// ---- 1.5: an energy-correct weight for OUR reflection (RT_EXT_REFL_DFG) --------------------------------------------------
// Where our traced radiance replaces the game's term, it is weighted with the split-sum DFG of GGX with height-correlated
// Smith (Karis, "Real Shading in Unreal Engine 4", SIGGRAPH 2013) in LINEAR F0, plus the multiple-scattering compensation
// of Fdez-Aguera ("A Multiple-Scattering Microfacet Model for Real-Time Image-based Lighting", JCGT 2019):
//   Ess = A + B, FssEss = F0 A + B, Ems = 1 - Ess, Favg = F0 + (1 - F0) / 21, W = FssEss + Ems FssEss Favg / (1 - Ems Favg)
// instead of the game's gamma-space FresnelLerp x (1 - 0.28 r pr). W = 1 exactly for F0 = 1 whatever the fit's error (white
// furnace), and W <= 1 for a dielectric. Ess and phi = B / Ess are our own least-squares fit to an importance-sampled
// reference (tests/r1refl/gen_dfg.py; pr 0..0.8, nv >= 0.02; float32 port checked by tests/r1refl/check_dfg.py):
// degree 4 in pr x {1, nv, nv^2, e^-6nv, e^-20nv} (Ess) and x {1, nv, f5, f5 nv, f5^2}, f5 = (1 - nv)^5 (phi; a mirror's
// phi is exactly f5). In a gamma frame the weight is sRGB-encoded like the game's stored F0, so a smooth surface seen head-on
// keeps the game's weight (W = F0 there); grazing angles gain the real Fresnel rise, rough metals keep their energy.
// Only the "ours" part changes: the game's own term is still subtracted exactly.
static const float kRtDfgE0[5] = {0.919035996, 0.187451859, -0.102930357, 0.154863453, -0.0466136854};
static const float kRtDfgE1[5] = {2.77218074, -6.62603767, 3.6761009, -4.26412198, -0.958899153};
static const float kRtDfgE2[5] = {-15.5153655, 39.1692454, -22.1134535, 16.6077898, 12.4870686};
static const float kRtDfgE3[5] = {24.4417515, -69.1585507, 40.6095473, -18.8724411, -29.6261925};
static const float kRtDfgE4[5] = {-12.1051555, 36.7465511, -22.6564254, 6.08468829, 19.5227385};
static const float kRtDfgP0[5] = {-0.00260605557, 0.00302439433, 0.800360972, 0.464577236, 0.24277939};
static const float kRtDfgP1[5] = {0.143238741, -0.165780243, 9.33030738, -23.2923233, -10.1848659};
static const float kRtDfgP2[5] = {-0.570401602, 0.6674034, -51.5887822, 130.404006, 43.1523134};
static const float kRtDfgP3[5] = {0.97188343, -1.12857172, 79.7553751, -221.389718, -61.1515208};
static const float kRtDfgP4[5] = {-0.566162542, 0.651722767, -39.175713, 117.847736, 28.3917167};
#define RT_DFG_DOT(c, g0, g1, g2, g3, g4) ((c)[0] * (g0) + (c)[1] * (g1) + (c)[2] * (g2) + (c)[3] * (g3) + (c)[4] * (g4))
// (Ess, phi) for perceptual roughness pr and N.V nv.
float2 RtReflDfg(float pr, float nv)
{
    const float p = clamp(pr, 0.0, 0.8), n = clamp(nv, 0.02, 1.0);
    const float n2 = n * n, e6 = exp2(-8.65617025 * n), e20 = exp2(-28.8539008 * n);     // e^-6n, e^-20n
    const float om = 1.0 - n, f5 = (om * om) * (om * om) * om;
    const float e = (((RT_DFG_DOT(kRtDfgE4, 1.0, n, n2, e6, e20) * p + RT_DFG_DOT(kRtDfgE3, 1.0, n, n2, e6, e20)) * p
                     + RT_DFG_DOT(kRtDfgE2, 1.0, n, n2, e6, e20)) * p + RT_DFG_DOT(kRtDfgE1, 1.0, n, n2, e6, e20)) * p
                    + RT_DFG_DOT(kRtDfgE0, 1.0, n, n2, e6, e20);
    const float f = (((RT_DFG_DOT(kRtDfgP4, 1.0, n, f5, f5 * n, f5 * f5) * p + RT_DFG_DOT(kRtDfgP3, 1.0, n, f5, f5 * n, f5 * f5)) * p
                     + RT_DFG_DOT(kRtDfgP2, 1.0, n, f5, f5 * n, f5 * f5)) * p + RT_DFG_DOT(kRtDfgP1, 1.0, n, f5, f5 * n, f5 * f5)) * p
                    + RT_DFG_DOT(kRtDfgP0, 1.0, n, f5, f5 * n, f5 * f5);
    return float2(clamp(e, 0.05, 1.0), saturate(f));
}
// W (linear) for linear F0 (single + multiple scattering, see above).
float3 RtReflDfgWeight(float3 f0, float pr, float nv)
{
    const float2 d = RtReflDfg(pr, nv);
    const float3 fssEss = d.x * lerp(f0, 1.0, d.y);                     // F0 A + B
    const float ems = 1.0 - d.x;
    const float3 favg = f0 + (1.0 - f0) * (1.0 / 21.0);
    return fssEss + fssEss * favg * ems / (1.0 - ems * favg);
}
// ---- end DFG weight

// The game's cube (atlas copy) in direction d at LOD lod: nearest mip (the game's cube RT is bilinear, no mip blend), bilinear
// within the face, clamped at the face edge (the hardware cube is seamless: differs by at most half a texel at face edges).
float3 RtReflCubeSample(float3 d, float lod)
{
    const uint N = max(gReflK.w, 1u);
    const uint m = (uint)clamp(floor(lod + 0.5), 0.0, float(max(gReflK.z, 1u) - 1u));
    const float3 a = abs(d);
    uint f; float sc, tc, ma;
    if (a.x >= a.y && a.x >= a.z) { ma = a.x; if (d.x > 0.0) { f = 0u; sc = -d.z; tc = -d.y; } else { f = 1u; sc = d.z; tc = -d.y; } }
    else if (a.y >= a.z)          { ma = a.y; if (d.y > 0.0) { f = 2u; sc = d.x; tc = d.z; } else { f = 3u; sc = d.x; tc = -d.z; } }
    else                          { ma = a.z; if (d.z > 0.0) { f = 4u; sc = d.x; tc = -d.y; } else { f = 5u; sc = -d.x; tc = -d.y; } }
    const uint n = max(N >> m, 1u);
    const int2 o = int2(f * N, 2u * N - 2u * n);
    const float2 uv = (0.5 * (float2(sc, tc) / max(ma, 1.0e-8) + 1.0)) * float(n) - 0.5;
    const float2 p0 = floor(uv), fr = uv - p0;
    const int2 lo = int2(0, 0), hi = int2(n - 1u, n - 1u);
    const int2 i0 = clamp(int2(p0), lo, hi), i1 = clamp(int2(p0) + 1, lo, hi);
    const float3 c00 = ReflAtlas.Load(int3(o + int2(i0.x, i0.y), 0)).rgb, c10 = ReflAtlas.Load(int3(o + int2(i1.x, i0.y), 0)).rgb;
    const float3 c01 = ReflAtlas.Load(int3(o + int2(i0.x, i1.y), 0)).rgb, c11 = ReflAtlas.Load(int3(o + int2(i1.x, i1.y), 0)).rgb;
    return lerp(lerp(c00, c10, fr.x), lerp(c01, c11, fr.x), fr.y);
}

// The game's prefiltered environment term for reflection direction R (frame space): cube(R, mip) x bottom shade.
float3 RtReflGameEnv(float3 R, float pr)
{
    const float mip = min(pr * (1.7 - 0.7 * pr) * 6.0, float(gReflK.z) - 1.0);
    return RtReflCubeSample(R, mip) * saturate(R.y + gRefl2.z);
}
// What a reflection ray that leaves the scene sees (frame space): the game's sky cube at the miss mip, with its bottom shade.
float3 RtReflMissRadiance(float3 dir)
{
    return RtReflCubeSample(dir, float(gReflK.y)) * saturate(dir.y + gRefl2.z);
}

// 1 below the cut-off band, 0 above it (perceptual roughness), smooth in between: the share of the reflection that is ours.
float RtReflShare(float pr)
{
    const float cut = gRefl.y, w = max(gRefl.z, 1.0e-3);
    return 1.0 - smoothstep(cut - w, cut, pr);
}

// GGX distribution of visible normals (Heitz 2018), tangent space (z = normal). alpha = GGX roughness.
float3 RtGgxVndf(float3 Ve, float alpha, float2 u)
{
    const float3 Vh = normalize(float3(alpha * Ve.x, alpha * Ve.y, Ve.z));
    const float lensq = Vh.x * Vh.x + Vh.y * Vh.y;
    const float3 T1 = lensq > 0.0 ? float3(-Vh.y, Vh.x, 0.0) * rsqrt(lensq) : float3(1.0, 0.0, 0.0);
    const float3 T2 = cross(Vh, T1);
    const float r = sqrt(u.x), phi = 6.28318530718 * u.y;
    const float t1 = r * cos(phi);
    const float s = 0.5 * (1.0 + Vh.z);
    const float t2 = (1.0 - s) * sqrt(max(0.0, 1.0 - t1 * t1)) + s * r * sin(phi);
    const float3 Nh = t1 * T1 + t2 * T2 + sqrt(max(0.0, 1.0 - t1 * t1 - t2 * t2)) * Vh;
    return normalize(float3(alpha * Nh.x, alpha * Nh.y, max(1.0e-6, Nh.z)));
}
// A reflection direction around N for view V (unit, surface -> eye), perceptual roughness pr: VNDF half vector, reflected.
// Below the surface (rare at grazing angles): the mirror direction.
float3 RtReflSampleDir(float3 N, float3 V, float pr, float2 u)
{
    float3 t, b; RtBasis(N, t, b);
    const float3 Ve = float3(dot(V, t), dot(V, b), max(dot(V, N), 1.0e-4));
    const float alpha = max(pr * pr, 0.001);
    const float3 Hl = RtGgxVndf(Ve, alpha, u);
    const float3 H = normalize(t * Hl.x + b * Hl.y + N * Hl.z);
    float3 L = reflect(-V, H);
    if (dot(L, N) <= 1.0e-4) L = reflect(-V, N);
    return L;
}

// Specular occlusion of the game's reflection term, 0..1. The game's cube is the open sky; how much of it this
// surface really sees is estimated from the denoised ray-traced GI against the game's own SH for the same normal: our GI is in
// SH units, so an open surface gets exactly RtShadeSH9(n) and every blocked ray lowers it (the irradiance ratio that is also
// used to normalise reflection probes). q = lum(GI) / lum(sky scale x SH9(n) x indoor factor); the indoor factor is in both,
// so q only measures occlusion the game's own indoor mask does not already remove. Bounce light keeps q high where the
// surroundings are lit, so lit spots keep their sheen. Visibility v = saturate(q x AO / open ratio): q x AO at or above the
// open ratio = an open spot, no change (the knee also absorbs the denoiser's few-percent low bias of AO and GI on open
// ground, measured 0.97 / 0.95); Lagarde's view / roughness form ("Moving Frostbite to PBR", 2014) turns v into specular
// occlusion. Only for broad lobes (weight smoothstep(0.2, 0.5, pr)): the hemisphere does not tell where a near-mirror's
// reflection goes, and our traced reflections handle those. Faded out with the GI beyond its max distance (fade).
// 1.5 (RT_EXT_REFL_SO): the roughness weight above, smoothstep(0.2, 0.5, pr), leaves the mid-gloss band
// mostly unoccluded (0.26 at pr 0.3, 0 at 0.2), so a glossy shelf, table top or sealed floor that our rays do not cover (above
// the cut-off, the fade band, Low quality, or reflections off) still glints the open sky. With the bit the same occlusion
// applies in full from pr 0.2 down to 0.1 (weight smoothstep(0.1, 0.2, pr)): it only ever removes more glint (lerp toward a
// value <= 1 with a larger weight), and an open spot (v at or above the open ratio) keeps exactly 1.
// A cone-cone term (GTSO, Jimenez et al. 2016) was tried first and dropped: without a bent normal it assumes the visible sky
// is a cap around the normal, so under an overhang open at the sides (a 3 m roof) the low reflected
// directions that really see the sky lost 98 % of it.
float RtSpecOcc(uint2 px, float3 n, float NdV, float pr, float3 gi, float ao, float fade)
{
    const float w = saturate(gSpecOcc.x) * (RtExt(RT_EXT_REFL_SO) ? smoothstep(0.1, 0.2, pr) : smoothstep(0.2, 0.5, pr)) * fade;
    if (w <= 0.0) return 1.0;
    const float3 lumW = float3(0.2126, 0.7152, 0.0722);
    const float lr = dot(gGi.w * RtShadeSH9(n) * RtIndoorSkyScale(px), lumW);
    if (lr <= 1.0e-6) return 1.0;                                     // no sky term left to occlude (the game's is ~0 too)
    const float v = saturate(dot(gi, lumW) * saturate(ao) / (lr * max(gSpecOcc.y, 0.05)));
    const float a = max(pr * pr, 1.0e-3);                             // GGX alpha
    const float so = saturate(pow(saturate(NdV) + v, exp2(-16.0 * a - 1.0)) - 1.0 + v);
    return lerp(1.0, so, w);
}

// ---- RAIN: ripple detail after the denoiser ----------------------------------------------------------------
// In rain the game's wet materials write a ripple normal into the G-buffer. Our reflection rays follow it per pixel, but the
// denoiser smooths that detail away (measured on the GPU with a synthetic rain scene: ~15 % of the ripple contrast is left, the same for
// still and moving ripples, so the loss is spatial). A screen-space re-sampling of the denoised image along the ripple's
// reflection offset was tried and dropped: with real ripple slopes the offset is hundreds of pixels and the result did not
// correlate with the true reflection. RtReflRipple instead puts back the high-frequency part of our own per-pixel signal:
//   ours = denoised + k x g x (noisy(px) - mean of the noisy signal over 9 taps at offsets -2 / 0 / +2 px),
// taps of another surface (view depth off by more than 5 % + 5 cm) left out of the mean, the added detail kept within
// -mean .. +mean per channel (a stochastic hit-shading sample, e.g. a lamp, cannot add more than the local level).
//   - Below perceptual roughness RT_RAIN_MIRROR_PR the reflection rays take the exact mirror direction while the rain word
//     is on (trace_refl.hlsl; the GGX lobe there is narrower than 0.01 rad), so the per-pixel signal has no sampling noise
//     and its high-pass is the ripple detail itself: g = 1.
//   - Above it the rays are GGX samples and their high-pass is mostly sampling noise; g = 1 only where the G-buffer normal
//     differs from the mean of 4 taps at +-2 px (saturate(|n - mean n| / 0.03): ripples and bumps); flat parts return at once.
//   - k = strength gSpecOcc.z (the rain word; C# scales it with the rain intensity, RtReflections.RainWord)
//     x (1 - smoothstep(0.08, 0.25, perceptual roughness)): broad lobes hide the ripples. Off without the denoiser.
// Measured (rain group, 2293x960): contrast kept 0.15 -> 0.99 on a 0.05 puddle, 0.24 -> 0.35 on a 0.2 wet floor; frame-to-
// frame change of the reflection stays near the true ripple animation's (0.78 % / 0.32 % vs 0.44 % / 0.30 %).
#define RT_RAIN_MIRROR_PR 0.07
float RtRippleOn() { return gSpecOcc.z; }
float3 RtReflRipple(uint2 px, float pr, float3 rad)
{
    const float k = saturate(gSpecOcc.z) * (1.0 - smoothstep(0.08, 0.25, pr));
    if (k <= 0.0 || RtHas(RT_CF_NO_DENOISER)) return rad;
    const bool mirror = pr < RT_RAIN_MIRROR_PR;
    const int2 ip = int2(px), hi = int2(RtSize()) - 1;
    float g = 1.0;
    if (!mirror)   // normal detail gate from 4 taps at +-2 px (cheap early out on flat glossy surfaces)
    {
        float3 nm = 0.0;
        [unroll] for (uint t = 0u; t < 4u; ++t)
        {
            const int2 o = t == 0u ? int2(-2, 0) : t == 1u ? int2(2, 0) : t == 2u ? int2(0, -2) : int2(0, 2);
            nm += InGBuffer2[uint2(clamp(ip + o, int2(0, 0), hi))].xyz;
        }
        g = saturate(length(InGBuffer2[px].xyz - 0.25 * nm) * (2.0 / 0.03));   // G-buffer units are (n + 1) / 2
        if (g <= 0.0) return rad;
    }
    const float z = abs(LinearDepth[px]), tol = 0.05 * z + 0.05;
    float3 sum = 0.0; float wsum = 0.0;
    [unroll] for (int j = -2; j <= 2; j += 2) [unroll] for (int i = -2; i <= 2; i += 2)
    {
        const uint2 q = uint2(clamp(ip + int2(i, j), int2(0, 0), hi));
        const float w = abs(abs(LinearDepth[q]) - z) <= tol ? 1.0 : 0.0;
        sum += w * max(ReflNoisy[q].rgb, 0.0); wsum += w;
    }
    const float3 mean = sum / max(wsum, 1.0);
    const float3 hp = clamp(max(ReflNoisy[px].rgb, 0.0) - mean, -mean, mean);
    return max(rad + (k * g) * hp, 0.0);
}
// ---- end RAIN ripple detail

// CSComposite: the change of this pixel's colour, frame space. With our reflections (rays): share x (ours - the game's
// reflection term); ours = the game's weighting x our intensity x strength x denoised radiance (noisy with RT_CF_NO_DENOISER);
// game = the game's weighting x its intensity x (1 - indoor) x its prefiltered cube term. With specular occlusion (soOn): the
// rest of the game's term, (1 - share) x game, is scaled by RtSpecOcc (so = that factor, 1 = unchanged; for debug view 19).
// RAIN: with our rays the rest of the game's term is also brought to OUR intensity: (1 - share) x so x gameOurs.
// The game's own term uses its intensity, which is the wetness curve once "Replace game SSR" has switched the player's SSR
// off (AmbientLight: 1 with SSR on, else curve(Wetting) x ReflectionIntensity), while the player chose SSR (= intensity 1).
// So delta = share x ours + (1 - share) x so x gameOurs - game; without rays (or gameI = ourI) gameOurs = game, as before.
// TERRAIN (1.3): "our intensity" in ours and gameOurs is per pixel (RtReflOurScale): the player's SSR intensity on smooth
// surfaces and metals, the game's own on rough dielectrics (RtReflRoughShare), so rough dry ground matches the game's picture.
// gi / ao / fade: the composite's denoised GI, AO (strength applied) and GI distance fade of this pixel.
float3 RtReflDelta(uint2 px, float deviceDepth, bool rays, bool soOn, float3 gi, float ao, float fade, out float so)
{
    so = 1.0;
    const float4 gb1 = InGBuffer1[px];
    const float smooth = saturate(gb1.a), pr = 1.0 - smooth;
    const float3 viewPos = RtViewPos(px, deviceDepth);
    const float absZ = abs(viewPos.z);
    float share = rays ? RtReflShare(pr) : 0.0;
    share *= saturate((gRefl2.w - absZ) / max(gGi2.w, 1.0e-3));          // the GI's fade width before the max distance
    const bool soHere = soOn && share < 1.0 && pr > (RtExt(RT_EXT_REFL_SO) ? 0.1 : 0.2);   // RtSpecOcc's weight is 0 below (0.1 with RT_EXT_REFL_SO)
    const bool g1 = rays && gRefl2.x != gRefl2.y;                      // RAIN: the left-over at our intensity
    if (share <= 0.0 && !soHere && !g1) return 0.0;
    const float3 worldPos = RtWorldPos(viewPos);
    const float3 d = normalize(worldPos - gCameraPos.xyz);                // view ray (camera -> pixel), as the game's pass
    float3 n = InGBuffer2[px].xyz * 2.0 - 1.0;
    const float nl2 = dot(n, n);
    n = nl2 > 1.0e-6 ? n * rsqrt(nl2) : -d;
    const float occ = saturate(InGBuffer0[px].a);
    // F0 as the game's pass reads it: the stored value (gamma frame: our sRGB view decoded it, so encode it back, as the albedo)
    const float3 f0 = RtHas(RT_CF_GAMMA_FRAME) ? RtLinearToSrgb(saturate(gb1.rgb)) : saturate(gb1.rgb);
    const float NdV = dot(n, -d);
    const float3 w = RtReflGameWeight(f0, smooth, occ, NdV);
    const float indoor = RtHas(RT_CF_INDOOR) ? saturate(InIndoor[px].a) : 0.0;
    const float gameI = gRefl2.x, ourI = gRefl2.y;
    const float3 env = RtReflGameEnv(reflect(d, n), pr);
    const float3 game = w * (RtReflOcc2(gameI, occ) * gameI * (1.0 - indoor)) * env;
    const float ourK = RtReflOurScale(gameI, ourI, occ, RtReflRoughShare(pr, f0));                  // TERRAIN: rough dielectrics at the game's
    const float3 gameOurs = g1 ? w * (ourK * (1.0 - indoor)) * env : game;                          // RAIN
    if (soHere) so = RtSpecOcc(px, n, NdV, pr, gi, ao, fade);
    float3 delta = (1.0 - share) * so * gameOurs - game;
    if (share > 0.0)
    {
        // DFG weight: linear F0 = the stored value as our sRGB view decodes it; in a gamma frame the weight is encoded back
        float3 wOurs = w;
        if (RtExt(RT_EXT_REFL_DFG))
        {
            const float3 wl = RtReflDfgWeight(saturate(gb1.rgb), pr, abs(NdV));
            wOurs = (RtHas(RT_CF_GAMMA_FRAME) ? RtLinearToSrgb(wl) : wl) * occ;
        }
        float3 rad = max(RtHas(RT_CF_NO_DENOISER) ? ReflNoisy[px].rgb : RtDnRead4(ReflDenoised, px).rgb, 0.0);   // max also drops NaN; upsampled when RR ran at reduced resolution
        if (RtRippleOn() > 0.0) rad = RtReflRipple(px, pr, rad);                                                // RAIN: ripple detail
        const float3 ours = wOurs * (ourK * gRefl.x) * rad;
        delta += share * ours;
    }
    return delta;
}

// ---- the dielectric F0 floor (linear), shared by RtReflDeltaPbr and SunRelight.hlsli ------------------------------------------
#define RT_SUNPBR_F0_FLOOR 0.02   // water / low-end dielectrics; terrain and trees already store 0.04
// F0 after the floor: lerp(F0, max(F0, 0.02), k). Pixels without specular (F0 = 0: grass, p0 cut-outs) and character / hands
// pixels (character = true) keep theirs.
float3 RtSunPbrF0Floor(float3 f0, float k, bool character)
{
    if (k <= 0.0 || character || max(f0.r, max(f0.g, f0.b)) <= 0.0) return f0;
    return lerp(f0, max(f0, RT_SUNPBR_F0_FLOOR), k);
}

// ---- 1.5: F0 floor + rough specular, used only by CSCompositeSun / CSCompositeDirectSun (SunRelight.hlsli
// words; the picture kernels keep RtReflDelta above, unchanged) --------------------------------------------------------------
// F0 floor (composite-only): where OUR reflection replaces the game's term (share) and in the rough specular part below,
// the weight uses F0' = lerp(F0, max(F0, 0.02), f0k) (linear; RtSunPbrF0Floor): every dielectric reflects at least 2 %. Pixels
// without specular (F0 = 0) keep none; the caller passes f0k = 0 on character / hands pixels. The game's own term is still
// subtracted with the stored F0 (exactly what it drew). The intensity rules (RtReflOurScale) stay: rough dielectrics keep
// the game's own reflection intensity, so the floor cannot bring back the 1.3 "snow" sheen.
// Rough specular: above the reflection cut a wide GGX lobe sees about the hemisphere's mean radiance, which our GI
// has (GI is irradiance / pi in the game's SH units). The left-over of the game's sky term, (1 - share) x so x gameOurs, is
// blended by w = rsK x smoothstep(cut, cut + 0.3, pr) x fade toward
//   rspec = wP x ourK x env x q   (ourK = RtReflOurScale: the intensity rule incl. occ2),   q = G(gi x ao) / G(sky scale x SH9(n)) per channel (frame space; clamped 0..4),
// i.e. the game's own cube term rescaled by how much light our rays see around the surface compared with the open sky: an open
// surface keeps exactly the game's reflection (q = 1), a covered one darkens (like specular occlusion, which this share replaces),
// a surface next to a sunlit or lamp-lit wall takes that colour. Our GI sees the room, so this part has no (1 - indoor) factor.
// wP = the weight with F0' (DFG form with RT_EXT_REFL_DFG, else the game's form).
float3 RtReflDeltaPbr(uint2 px, float deviceDepth, bool rays, bool soOn, float3 gi, float ao, float fade, float f0k, float rsK, out float so)
{
    so = 1.0;
    const float4 gb1 = InGBuffer1[px];
    const float smooth = saturate(gb1.a), pr = 1.0 - smooth;
    const float3 viewPos = RtViewPos(px, deviceDepth);
    const float absZ = abs(viewPos.z);
    float share = rays ? RtReflShare(pr) : 0.0;
    share *= saturate((gRefl2.w - absZ) / max(gGi2.w, 1.0e-3));
    const float rsW = rsK * fade * smoothstep(gRefl.y, gRefl.y + 0.3, pr);   // rough specular share of the left-over
    const bool soHere = soOn && share < 1.0 && pr > (RtExt(RT_EXT_REFL_SO) ? 0.1 : 0.2);
    const bool g1 = rays && gRefl2.x != gRefl2.y;
    if (share <= 0.0 && !soHere && !g1 && !(rsW > 0.0 && share < 1.0)) return 0.0;
    const float3 worldPos = RtWorldPos(viewPos);
    const float3 d = normalize(worldPos - gCameraPos.xyz);
    float3 n = InGBuffer2[px].xyz * 2.0 - 1.0;
    const float nl2 = dot(n, n);
    n = nl2 > 1.0e-6 ? n * rsqrt(nl2) : -d;
    const float occ = saturate(InGBuffer0[px].a);
    const bool gammaF = RtHas(RT_CF_GAMMA_FRAME);
    const float3 f0 = gammaF ? RtLinearToSrgb(saturate(gb1.rgb)) : saturate(gb1.rgb);
    const float NdV = dot(n, -d);
    const float3 w = RtReflGameWeight(f0, smooth, occ, NdV);
    const float indoor = RtHas(RT_CF_INDOOR) ? saturate(InIndoor[px].a) : 0.0;
    const float gameI = gRefl2.x, ourI = gRefl2.y;
    const float3 env = RtReflGameEnv(reflect(d, n), pr);
    const float3 game = w * (RtReflOcc2(gameI, occ) * gameI * (1.0 - indoor)) * env;
    const float ourK = RtReflOurScale(gameI, ourI, occ, RtReflRoughShare(pr, f0));
    const float3 gameOurs = g1 ? w * (ourK * (1.0 - indoor)) * env : game;
    if (soHere) so = RtSpecOcc(px, n, NdV, pr, gi, ao, fade);
    // the weight with F0' (F0 floor) for ours and the rough part
    const float3 f0L = RtSunPbrF0Floor(saturate(gb1.rgb), f0k, false);
    float3 wP;
    if (RtExt(RT_EXT_REFL_DFG)) { const float3 wl = RtReflDfgWeight(f0L, pr, abs(NdV)); wP = (gammaF ? RtLinearToSrgb(wl) : wl) * occ; }
    else wP = all(f0L == saturate(gb1.rgb)) ? w : RtReflGameWeight(gammaF ? RtLinearToSrgb(f0L) : f0L, smooth, occ, NdV);
    float3 rest = so * gameOurs;
    if (rsW > 0.0)
    {
        const float3 gOpen = gGi.w * RtShadeSH9(n);
        const float3 a = gammaF ? RtFrameGamma(max(gi, 0.0) * saturate(ao)) : max(gi, 0.0) * saturate(ao);
        const float3 b = gammaF ? RtFrameGamma(max(gOpen, 0.0)) : max(gOpen, 0.0);
        const float3 q = min(a / max(b, 0.05 * dot(b, float3(0.2126, 0.7152, 0.0722)) + 1.0e-4), 4.0);
        rest = lerp(rest, wP * ourK * env * q, saturate(rsW));
    }
    float3 delta = (1.0 - share) * rest - game;
    if (share > 0.0)
    {
        float3 rad = max(RtHas(RT_CF_NO_DENOISER) ? ReflNoisy[px].rgb : RtDnRead4(ReflDenoised, px).rgb, 0.0);
        if (RtRippleOn() > 0.0) rad = RtReflRipple(px, pr, rad);
        delta += share * (wP * (ourK * gRefl.x) * rad);
    }
    return delta;
}
// ---- end F0 floor + rough specular

#endif // TOASTRT_REFL_HLSLI
