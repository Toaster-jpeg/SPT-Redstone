// SunRelight.hlsli - the linear sun re-shade and the material
// sheen. Included by composite.hlsl (CSCompositeSun / CSCompositeDirectSun and the *Debug twins) and trace_sun.hlsl
// (CSSunFoliage). Optional code: the picture kernels without "Sun" never call it (optional code lives in its own kernel bodies).
//
// Words (cb 1008 gSunPbr, native ExtTake; all zero = off; read only with RT_EXT_SUNPBR in gExtFlags.x):
//   x: bits 0..7   sun re-shade strength s (UNORM8): 0 = the game's gamma sun term, 1 = the full linear re-shade
//      bits 8..15  F0 floor strength (UNORM8): dielectric F0 floor RT_SUNPBR_F0_FLOOR (linear), blended by the strength
//      bits 16..23 foliage k (UNORM8): foliage sun transmission coefficient (C# already multiplies the strength in)
//      bits 24..31 rough specular strength (UNORM8): rough reflection colour from our GI
//   y, z, w: asuint(the game's _LightColor r, g, b) = sun.color x sun.intensity as the light pass multiplies it (gamma project)
// Native zeroes s and k without this frame's mask copy (RT_FF_SUN_MASK + RT_SHARED_SUN_MASK) and zeroes F0 and k without this
// frame's character stencil (RT_FF_STENCIL + RT_SHARED_STENCIL), so t26 / t28 are only read when they hold this frame's data.
// RT_EXT_SUNPBR_FD (0x1000): B_pbr divides the game's baked view rim ("fd": albedo x (1 + 0.7 f), f =
// 0.5 (1 - N.V)^2, the median p0 material) out of the albedo of p0 pixels (GB0.a = 1). Default off ("fd" kept).
//
// Sun re-shade. The game adds its sun in the frame's gamma space (Hidden/Internal-DeferredShadingEFT pass 0,
// DIRECTIONAL SHADOWS_SCREEN, blob e0098, ported instruction by instruction in RtSunGameTerm):
//   B_game = atten x _LightColor x [ albedo_g x N.L x Disney(fd90 = 0.5 + 2 L.H^2 pr) + Schlick(F0_g, L.H) x
//            sqrt(max(1e-4, Vis_SmithJointApprox x D_GGX x pi)) x N.L x (F0_g != 0) ]
// with atten = the sun's final screen-space mask (the game's PCF mask x our ray-traced visibility: C# copies it at the end of
// E2 into RT_SHARED_SUN_MASK, t28) x the cloud cookie (Unity DIRECTIONAL_COOKIE: the game's sun carries the cloud cookie,
// Clouds.hlsli; raw cookie, no strength). The re-shade replaces it by a linear term and blends in the frame's space:
//   c_lin = G( Gi(max(c - B_game, 0)) + B_pbr ),   out = c + s (c_lin - c)     (G = RtLinearToGamma, Gi its inverse)
//   B_pbr = atten x sunLin x [ albedo_lin x kd x N.L + pi D_GGX Vis_SmithHeightCorrelated F_Schlick(F0', L.H) N.L x
//           (1 + F0' (1 / Ess - 1)) ]      (Lambert; GGX of Heitz 2014; multiscatter of Turquin 2019 with Refl.hlsli's Ess fit)
//   kd = 1 - W(F0', pr, N.V) (W = RtReflDfgWeight, the lobe's directional albedo: spec + diffuse <= 1), kd = 1 without specular.
// So N.L = 0.5 shows 0.73 of the full value instead of 0.5 (s = 1), a fully lit facing surface keeps the game's value, and every
// pixel the mask leaves dark (shadow, back face) is not touched at all (readability: shadows unchanged by construction).
// sunLin = gSunColor.rgb (C#: (color x intensity).linear). Roughness alpha = max(pr^2, 0.002) as the game.
//
// F0 floor (composite-only): F0' = lerp(F0, max(F0, 0.02), strength) for pixels that have specular (GB1.rgb != 0:
// grass, p0 cut-outs keep none) and are not characters / hands (t26 >= 0.25). Used by B_pbr's specular and by our reflection
// weight (Refl.hlsli RtReflDeltaPbr); the game's own terms are still subtracted with the stored F0.
//
// Foliage transmission: foliage (RtMatClassOf: grass, SpeedTree) seen from its shadow side (N.L < 0, N
// turned to face the camera) transmits the sun:
//   T = k x albedo_lin x sunLin x V x |N.L| x (1 + pow(saturate(-V.L), 4)),   added in linear: out = G(Gi(out) + T)
// V = the game's mask at the pixel (CSSunFoliage leaves it the game's: leaf canopies shadow each other in the game's shadow map)
// x our ray from the leaf's sun side (CSSunFoliage writes it into SunNoisy for those pixels after RR used it: RT_FP16_MAX lit)
// x the cloud cookie. Never on character / hands pixels.
#ifndef TOASTRT_SUNRELIGHT_HLSLI
#define TOASTRT_SUNRELIGHT_HLSLI
#include "MatView.hlsli"   // RtMatClassOf: the same class rule as debug view 42

#define RT_DEBUG_SUNPBR      43u     // debug view: r darker / g brighter (luminance change x 4), b transmission x 4

float  RtSunPbrByte(uint b) { return float((gSunPbr.x >> b) & 0xFFu) * (1.0 / 255.0); }
bool   RtSunPbrOn()   { return RtExt(RT_EXT_SUNPBR); }
float  RtSunPbrS()    { return RtSunPbrOn() ? RtSunPbrByte(0u)  : 0.0; }   // sun re-shade strength
float  RtSunPbrF0()   { return RtSunPbrOn() ? RtSunPbrByte(8u)  : 0.0; }   // F0 floor strength
float  RtSunPbrFol()  { return RtSunPbrOn() ? RtSunPbrByte(16u) : 0.0; }   // foliage transmission k
float  RtSunPbrSpec() { return RtSunPbrOn() ? RtSunPbrByte(24u) : 0.0; }   // rough specular strength
float3 RtSunPbrLightG() { return max(float3(asfloat(gSunPbr.y), asfloat(gSunPbr.z), asfloat(gSunPbr.w)), 0.0); }

// ---- composite part (needs Refl.hlsli: RtReflDfg / RtReflDfgWeight / RtSunPbrF0Floor, and Clouds.hlsli) -------------------
#if defined(TOASTRT_REFL_HLSLI) && defined(TOASTRT_CLOUDS_HLSLI)
// Gi = the inverse of RtLinearToGamma (Unity's LinearToGammaSpace: 1.055 x^(1/2.4) - 0.055, max 0); 0 for y <= 0.
float3 RtLinGammaInv(float3 y) { return select(y > 0.0, exp2(2.4 * log2(max((y + 0.055) * (1.0 / 1.055), 1.0e-10))), 0.0); }

// The cloud cookie as the game's sun multiplies it (raw: Unity's DIRECTIONAL_COOKIE has no strength): 1 without RtClouds' rows
// (C# RtSunPbr keeps the sun re-shade off when the sun has a cookie that RtClouds is not copying).
float RtSunPbrCookie(float3 wpos)
{
    const bool have = RtExt(RT_EXT_CLOUD_SUN_AT_HIT | RT_EXT_CLOUD_SHAFTS) && gCloud.y != 0.0;
    return have ? saturate(RtCloudCookie(wpos)) : 1.0;
}

// The game's sun term (frame space), e0098: albedoG / f0G = the stored (gamma) values, la = atten x _LightColor.
float3 RtSunGameTerm(float3 albedoG, float3 f0G, float smooth, float3 n, float3 V, float3 L, float3 la)
{
    float3 H = V + L; H *= rsqrt(max(dot(H, H), 1.0e-3));
    const float nh = saturate(dot(n, H)), lh = saturate(dot(L, H));
    const float pr = 1.0 - smooth, rough = max(pr * pr, 0.002), a2 = rough * rough;
    const float d = (nh * a2 - nh) * nh + 1.0;
    const float D = a2 * 0.318309873 / (d * d + 1.0e-7);
    const float nv = abs(dot(n, V)), nl = saturate(dot(n, L));
    const float vis = 0.5 / (nl * (nv * (1.0 - rough) + rough) + nv * (nl * (1.0 - rough) + rough) + 1.0e-5);
    float spec = sqrt(max(vis * D * 3.14159274, 1.0e-4)) * nl;
    spec = dot(f0G, f0G) != 0.0 ? spec : 0.0;
    const float f5 = pow(1.0 - lh, 5.0);
    const float3 F = (1.0 - f0G) * f5 + f0G;
    const float fd90m1 = 2.0 * lh * lh * pr - 0.5;
    const float diff = nl * (fd90m1 * pow(1.0 - nv, 5.0) + 1.0) * (fd90m1 * pow(1.0 - nl, 5.0) + 1.0);
    return min(max(albedoG, 0.0), 1.0) * (diff * la) + F * (spec * la);
}

// Our linear sun term (linear units, the game's convention: a facing white Lambert surface = E). E = atten x sunLin.
float3 RtSunPbrTerm(float3 albedoL, float3 f0L, float smooth, float3 n, float3 V, float3 L, float3 E)
{
    const float nl = saturate(dot(n, L));
    if (nl <= 0.0) return 0.0;
    const bool specOn = max(f0L.r, max(f0L.g, f0L.b)) > 0.0;
    float3 kd = 1.0, spec = 0.0;
    if (specOn)
    {
        float3 H = V + L; H *= rsqrt(max(dot(H, H), 1.0e-6));
        const float nv = clamp(abs(dot(n, V)), 1.0e-4, 1.0), nh = saturate(dot(n, H)), lh = saturate(dot(L, H));
        const float pr = 1.0 - smooth, a = max(pr * pr, 0.002), a2 = a * a;
        const float d = (nh * a2 - nh) * nh + 1.0;
        const float D = a2 / (3.14159265 * d * d + 1.0e-7);
        const float vis = 0.5 / max(nl * sqrt(nv * nv * (1.0 - a2) + a2) + nv * sqrt(nl * nl * (1.0 - a2) + a2), 1.0e-6);
        const float3 F = f0L + (1.0 - f0L) * pow(1.0 - lh, 5.0);
        const float ess = RtReflDfg(pr, nv).x;
        spec = F * (3.14159265 * D * vis * nl) * (1.0 + f0L * (1.0 / ess - 1.0));
        const float3 W = RtReflDfgWeight(f0L, pr, nv);
        kd = 1.0 - max(W.r, max(W.g, W.b));
    }
    return (albedoL * kd * nl + spec) * E;
}

// Result of the re-shade for one pixel (the composite's cIn after its light-shadow deficit).
struct RtSunPbrOut { float3 c; float3 trans; };

// c: frame colour; gb0 / gb1 as the composite reads them (sRGB views: linear rgb); stencil = t26 or 0.
RtSunPbrOut RtSunRelight(uint2 px, float3 c, float4 gb0, float4 gb1, float stencil)
{
    RtSunPbrOut o; o.c = c; o.trans = 0.0;
    const float s = RtSunPbrS(), kFol = RtSunPbrFol();
    if (s <= 0.0 && kFol <= 0.0) return o;
    if (!(RtHas(RT_CF_SUN) && gSunColor.w > 0.5) || !RtHas(RT_CF_GAMMA_FRAME)) return o;   // the game's sun is a gamma-space term (EFT)
    const float mask = saturate(SunMask[px]);
    const float3 gb2 = InGBuffer2[px].xyz;
    float3 n = gb2 * 2.0 - 1.0;
    const float nl2 = dot(n, n);
    if (nl2 <= 1.0e-6) return o;                                      // no normal written: not a lit G-buffer surface
    n *= rsqrt(nl2);
    const float3 L = gSunDir.xyz;
    const float3 wpos = RtWorldPos(RtViewPos(px, InDepth[px]));
    const float3 V = normalize(gCameraPos.xyz - wpos);
    const float nl = dot(n, L);
    const bool character = stencil >= 0.25;
    // ---- sun re-shade: only lit, sun-facing pixels move (mask 0 or N.L <= 0: B_game = B_pbr = 0, the colour stays bit-identical)
    if (s > 0.0 && mask > 0.0 && nl > 0.0)
    {
        const float atten = mask * RtSunPbrCookie(wpos);
        if (atten > 0.0)
        {
            const float3 albG = RtLinearToSrgb(gb0.rgb), f0G = RtLinearToSrgb(saturate(gb1.rgb));
            const float3 bg = RtSunGameTerm(albG, f0G, saturate(gb1.a), n, V, L, atten * RtSunPbrLightG());
            float3 albL = gb0.rgb;
            if (RtExt(RT_EXT_SUNPBR_FD) && gb0.a >= kMatOne)                 // p0: divide the median baked view rim out
            {
                const float om = 1.0 - saturate(dot(n, V));
                albL = RtLinGammaInv(albG / (1.0 + 0.35 * om * om));      // fd = 1 + 0.7 x 0.5 (1 - N.V)^2
            }
            const float3 f0L = RtSunPbrF0Floor(saturate(gb1.rgb), RtSunPbrF0(), character);
            const float3 bp = RtSunPbrTerm(albL, f0L, saturate(gb1.a), n, V, L, atten * max(gSunColor.rgb, 0.0));
            const float3 cl = RtLinearToGamma(RtLinGammaInv(max(c - bg, 0.0)) + bp);
            o.c = c + s * (cl - c);
        }
    }
    // ---- foliage transmission: foliage seen from its shadow side
    if (kFol > 0.0 && !character)
    {
        const float3 nf = dot(n, V) < 0.0 ? -n : n;                    // the side the camera sees
        const float nlf = dot(nf, L);
        if (nlf < 0.0)
        {
            const uint cls = RtMatClassOf(gb0, gb1, gb2, stencil);
            if (cls == RT_MATC_TREE || cls == RT_MATC_GRASS)
            {
                const float vRay = SunNoisy[px] >= RT_FP16_MAX ? 1.0 : 0.0;   // CSSunFoliage: our ray from the leaf's sun side
                const float v = mask * vRay * RtSunPbrCookie(wpos);
                if (v > 0.0)
                {
                    const float fwd = saturate(dot(-V, L));
                    const float fw2 = fwd * fwd;
                    o.trans = kFol * gb0.rgb * max(gSunColor.rgb, 0.0) * (v * -nlf * (1.0 + fw2 * fw2));
                    o.c = RtLinearToGamma(RtLinGammaInv(o.c) + o.trans);
                }
            }
        }
    }
    return o;
}
#endif // composite part
#endif // TOASTRT_SUNRELIGHT_HLSLI
