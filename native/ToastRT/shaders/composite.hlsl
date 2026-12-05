// composite.hlsl - applies the denoised results to the frame. All kernels run at W x H:
//   CSSunApply  (list A, after the sun denoise): sun visibility -> RT_SHARED_SUN_APPLY in the RT_SUNAPPLY_* layout (C# blits
//               it into the sun's screen-space mask and EFT's distant-shadow mask at E2).
//   CSComposite (list C, at E3): colour += GI strength x albedo x G(E), in place on the shared colour copy;
//               E = lerp(SH9(N), GI x AO, fade) (linear; beyond the GI distance the game's own unoccluded SH9(N), which
//               RtAmbient zeroed for the whole camera); RT_CF_GAMMA_FRAME (EFT): G = LinearToGammaSpace and albedo = GB0
//               as stored, exactly the game's WriteScreenAmbient diffuse; linear project: G = identity, albedo linear.
//               Also replaces the game's reflection term with ours and applies specular occlusion to the rest of it
//               (Refl.hlsli). RT_DEBUG_* views replace the colour instead.
//   CSCompositeDirect: CSComposite plus the ray-traced light shadows (frames with direct-shadow rows only): subtracts the
//               deficit CSTraceDirect* / CSDirectFilterB wrote into u14 in list B.
//   CSCompositeDebug / CSCompositeDirectDebug: the same two kernels with the RT_DEBUG_* views (gMode.y != 0); native picks
//               them only on frames with a debug view, so the picture kernels carry no debug-view code (in 1.4
//               view 36's camera ray made every CSComposite allocate a RayQuery: +9 VGPRs and 4 KB LDS on gfx1201).
//   CSCompositeCap: frame-capture replay variant of CSComposite, see below.
// Contract: shaders/Bindings.hlsli. Nothing global is added here.
// @entry CSSunApply
// @entry CSSunApplySelect   (penumbra select, RT_SUNAPPLY_SELECT; optional kernel)
// @entry CSComposite
// @entry CSCompositeDirect
// @entry CSCompositeDebug
// @entry CSCompositeDirectDebug
// @entry CSCompositeCap
// @entry CSCompositeSun          (CSComposite + SunRelight.hlsli; frames with RT_EXT_SUNPBR; optional kernel)
// @entry CSCompositeDirectSun    (CSCompositeDirect + SunRelight.hlsli; optional kernel)
// RtComposite withSun = the linear sun re-shade, the foliage transmission (SunRelight.hlsli RtSunRelight, on the
// colour after the light-shadow deficit, before our GI is added) and the F0 floor / rough specular in our reflection weight (Refl.hlsli
// RtReflDeltaPbr). The picture kernels without "Sun" compile it away (optional code lives in its own kernel bodies); the
// *Debug kernels carry it too (debug view 43 RT_DEBUG_SUNPBR).
// CSCompositeCap (frame-capture replay only; a separate copy so CSComposite's code is not affected): the same maths plus
// the intermediates in RtCapOut (u11, W x H x 4): 0 game match (r, r banded, Lt/Lf, k), 1 (aFar before the bound, L_game),
// 2 (added, L_direct), 3 (E, fade); replay switches in gPass.z (bit 0 AO after gamma, bit 1 power gamma).
#include "Bindings.hlsli"
#include "Rays.hlsli"      // the only TraceRayInline
#include "Lights.hlsli"    // lamps + indoor factor
#include "Dynamic.hlsli"   // first-person motion fix
#include "DnScale.hlsli"   // denoised outputs read through RtDnRead* (upsampled when RR ran at a reduced resolution)
#include "Refl.hlsli"      // reflection replacement (CSComposite only)
#include "Clouds.hlsli"    // 1.4: debug view 35 (the cloud cookie at the primary surface; *Debug kernels only)
#include "Spec.hlsli"      // 1.4: debug view 36 (RtDebugHitSpec; *Debug kernels only)
#include "SkinMotion.hlsli" // 1.4: debug view 38 (RtDebugSkinMotion; *Debug kernels only)
#include "MatView.hlsli"   // debug views 39-42 (material ranges + class; *Debug kernels only)
#include "SunRelight.hlsli" // sun re-shade / foliage transmission (CSCompositeSun, CSCompositeDirectSun, *Debug)

// ---- CSSunApply ------------------------------------------------------------------------------------------------------
// Sun visibility in [0,1]: denoised (R8), or with RT_CF_NO_DENOISER the noisy hit distance (blocked at any distance
// < FP16_MAX -> 0, unblocked -> 1).
float RtSunVisibility(uint2 px)
{
    if (RtHas(RT_CF_NO_DENOISER)) return SunNoisy[px] < RT_FP16_MAX ? 0.0 : 1.0;
    return saturate(SunDenoised[px]);
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSSunApply(uint3 id : SV_DispatchThreadID)
{
    const uint2 px = id.xy;
    if (any(px >= RtSize())) return;

    const uint mode = gKnobs.z;
    const bool active = mode != RT_SUNAPPLY_OFF && RtHas(RT_CF_SUN) && gSunColor.w > 0.5 && !RtIsSky(InDepth[px]);
    float4 o;
    if (!active)
    {
        o = mode == RT_SUNAPPLY_REPLACE ? float4(1.0, 1.0, 1.0, 1.0) : float4(0.0, 0.0, 0.0, 0.0);   // neutral
    }
    else
    {
        const float v = lerp(1.0, RtSunVisibility(px), saturate(gSun.y));
        o = mode == RT_SUNAPPLY_REPLACE ? float4(v, v, v, 1.0)       // copy blit: mask = v
                                        : float4(0.0, 0.0, 0.0, 1.0 - v);  // SrcAlpha/OneMinusSrcAlpha: mask *= v
    }
    SunApplyOut[px] = o;
}

// ---- CSSunApplySelect (penumbra select), RT_SUNAPPLY_SELECT ----------------------------------------------------------
// Our ray-traced penumbra leads over the game's PCF blur. The game's screen-space mask G is a blurred copy of the static
// shadow (cascade texel x PCF width), so outside our sharp contact edge it keeps a soft halo; MULTIPLY (mask = G v) shows that
// halo. Here the blit (same UI/Default material, premultiplied) gives   mask = v * lerp(G, 1, s):
//   s = 1 next to our shadow (the game's static halo is replaced by ours), s = 0 elsewhere (= MULTIPLY: characters, leaves,
//   grass and every other caster that is not in our sun rays keep the game's shadow). s = 0 is MULTIPLY bit for bit.
// Seeds: sun-facing pixels our rays see blocked (raw visibility < 0.5 at any "Sun shadow strength"; back faces, noisy hit distance 0, are
// not seeds: their G does not matter and character back sides must not pull the select over their own shadows; character and
// hands pixels (t26 >= 0.25) are no seeds either: the denoiser bleeds a character's dark side into its lit side, and those pixels
// would pull the select over the character's own ground shadow. Characters are not in our sun rays anyway).
// d = distance (px) to the nearest seed inside the band B (gKnobs.z bits 4..7, <= 12; LDS, one 40-bit row mask per texel row).
// Rh = the game's blur in px here: K x f_c / z / max(N.L, 0.25) (K, f0: the C# cascade model, RtSunLook; f_c = f0 in cascade 0,
// beyond it the bound 3 z: EFT's cascade ratios are <= 3). With the linear halo G = 0.5 + 0.5 d / Rh the choice
// s = (B - d) / (Rh - d) keeps the mask monotonic across the band also when Rh > B (near the camera: partial select, no
// bright ring); Rh <= B: s = 1 to Rh, then 0 within 2 px. Character / hands pixels (t26 >= 0.25): s = 0. Beyond 90 % of the
// shadow distance s fades out (the game's DistantShadow mask gets the same blit there: MULTIPLY).
#define RT_SUNSEL_MAXB 12u                       // band limit (px)
#define RT_SUNSEL_SPAN 40u                       // 16 + 2 x 12 texel rows / columns around a 16 x 16 tile
groupshared uint gSunSelLo[RT_SUNSEL_SPAN];      // columns 0..31 of each row
groupshared uint gSunSelHi[RT_SUNSEL_SPAN];      // columns 32..39
groupshared uint gSunSelAny;
groupshared uint gSunSelH[RT_SUNSEL_SPAN * 16u];   // horizontal distance (px, 255 none) of row r to the nearest seed, tile column c

uint RtSunSelHDist(uint lo, uint hi, uint x)    // |dx| to the nearest set bit of the 40-bit row (lo, hi) from column x (x <= 27); 255 = none
{
    const uint left  = lo & ((2u << x) - 1u);
    const uint dl = left != 0u ? x - firstbithigh(left) : 255u;
    const uint r  = lo >> x;
    const uint dr = r != 0u ? firstbitlow(r) : (hi != 0u ? (32u - x) + firstbitlow(hi) : 255u);
    return min(dl, dr);
}

uint RtSunSelSeedBit(float noisy, float den, float stencil, bool noDn, float thr)
{
    if (!(noisy > 0.0) || stencil >= 0.25) return 0u;                     // back face (0), character / hands (t26): never a seed
    return (noDn ? noisy < RT_FP16_MAX : den < thr) ? 1u : 0u;
}

void RtSunSelOr(uint row, uint col, uint bits2)  // two adjacent bits at (row, col), col even
{
    if (bits2 == 0u) return;
    if (col < 32u) InterlockedOr(gSunSelLo[row], bits2 << col);
    else           InterlockedOr(gSunSelHi[row], bits2 << (col - 32u));
}

// Dispatch (W + 1) / 2 x (H + 1) / 2 threads (native, K_SUN_APPLY_SEL): a group of 8 x 8 threads covers a 16 x 16 pixel tile, each
// thread 2 x 2 pixels, so the 12-px apron is read 6.25 x per pixel instead of 16 x (an 8 x 8 tile).
[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSSunApplySelect(uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID, uint gi : SV_GroupIndex)
{
    const uint  word  = gKnobs.z;
    const uint  band  = min((word >> 4) & 0xFu, RT_SUNSEL_MAXB);
    const float k     = float((word >> 8) & 0xFFu) * 0.125;
    const float f0    = float((word >> 16) & 0x3FFu) * 0.1;
    const float sdist = float((word >> 26) & 0x3Fu) * 4.0;
    const float str   = saturate(gSun.y);
    const bool  noDn  = RtHas(RT_CF_NO_DENOISER);
    const bool  stc   = RtExt(RT_EXT_STENCIL_FP_MOTION);                      // the 1.4 stencil copy was written this frame
    const bool  frameOn = RtHas(RT_CF_SUN) && gSunColor.w > 0.5;               // uniform
    // DENOISE (1.5.1): seeds are raw visibility < 0.5 at every strength, and the select's weight scales with the strength
    // (below). Before, seeds were "v < 0.5 after the strength", so the select switched on in one step at strength 0.5: at 0.50
    // the game's whole shadow next to our blockers was replaced by our half-strength one (shadows suddenly ~50 % lighter).
    const bool  sel   = frameOn && band > 0u && k > 0.0 && str > 0.0;         // uniform
    const float thr   = 0.5;                                                  // raw visibility < 0.5 (= the old seed at strength 1)

    if (gi < RT_SUNSEL_SPAN) { gSunSelLo[gi] = 0u; gSunSelHi[gi] = 0u; }
    if (gi == 0u) gSunSelAny = 0u;
    GroupMemoryBarrierWithGroupSync();
    if (sel)
    {
        const int2  org = int2(gid.xy * 16u) - int(RT_SUNSEL_MAXB);
        const float2 inv = 1.0 / float2(RtSize());
        const uint  half_ = RT_SUNSEL_SPAN / 2u;                              // 20 x 20 quads, 7 per thread (unrolled: all gathers in flight)
        uint any_ = 0u;
        [unroll] for (uint k2 = 0u; k2 < 7u; ++k2)
        {
            const uint q = gi + k2 * 64u;
            if (q >= half_ * half_) break;
            const uint qx = q % half_, qy = q / half_;
            const float2 uv = (float2(org + int2(qx * 2u, qy * 2u)) + 1.0) * inv;   // the shared corner of a 2x2 quad (clamped)
            const float4 n4 = SunNoisy.GatherRed(PointClamp, uv);                    // x (0,1) y (1,1) z (1,0) w (0,0)
            const float4 d4 = noDn ? n4 : SunDenoised.GatherRed(PointClamp, uv);
            const float4 m4 = stc ? StencilMask.GatherRed(PointClamp, uv) : float4(0.0, 0.0, 0.0, 0.0);
            const uint b0 = RtSunSelSeedBit(n4.w, d4.w, m4.w, noDn, thr) | (RtSunSelSeedBit(n4.z, d4.z, m4.z, noDn, thr) << 1u);
            const uint b1 = RtSunSelSeedBit(n4.x, d4.x, m4.x, noDn, thr) | (RtSunSelSeedBit(n4.y, d4.y, m4.y, noDn, thr) << 1u);
            RtSunSelOr(qy * 2u, qx * 2u, b0);
            RtSunSelOr(qy * 2u + 1u, qx * 2u, b1);
            any_ |= b0 | b1;
        }
        if (any_ != 0u) InterlockedOr(gSunSelAny, 1u);
    }
    GroupMemoryBarrierWithGroupSync();
    const bool seeds = sel && gSunSelAny != 0u;                                 // uniform
    if (seeds)
    {
        // stage A: the horizontal distance of the 40 rows x 16 tile columns (10 per thread, independent)
        [unroll] for (uint k3 = 0u; k3 < 10u; ++k3)
        {
            const uint e = gi + k3 * 64u, r = e >> 4, cc = e & 15u;
            gSunSelH[e] = RtSunSelHDist(gSunSelLo[r], gSunSelHi[r], cc + RT_SUNSEL_MAXB);
        }
    }
    GroupMemoryBarrierWithGroupSync();

    [unroll] for (uint j = 0u; j < 4u; ++j)
    {
        const uint2 lt = gtid.xy * 2u + uint2(j & 1u, j >> 1);                 // pixel inside the 16 x 16 tile
        const uint2 px = gid.xy * 16u + lt;
        if (any(px >= RtSize())) continue;
        const bool active = frameOn && !RtIsSky(InDepth[px]);                   // as CSSunApply (mode 3 is a MULTIPLY family)
        float4 o = float4(0.0, 0.0, 0.0, 0.0);                                  // neutral
        if (active)
        {
            const float vis = RtSunVisibility(px);
            const float v = lerp(1.0, vis, str);
            float s = 0.0;
            if (seeds)
            {
                // stage B: d^2 = min over the 25 rows of dy^2 + h^2 (independent LDS reads, no loop-carried wait)
                uint best = 0xFFFFu;
                [unroll] for (uint r2 = 0u; r2 <= 2u * RT_SUNSEL_MAXB; ++r2)
                {
                    const uint h = gSunSelH[(lt.y + r2) * 16u + lt.x];
                    const int  dy = int(r2) - int(RT_SUNSEL_MAXB);
                    if (h < 255u) best = min(best, uint(dy * dy) + h * h);
                }
                const float d = sqrt(float(best));
                if (d <= float(band) && !(stc && StencilMask[px] >= 0.25))
                {
                    const float z  = max(-LinearDepth[px], 0.05);
                    const float3 n = InGBuffer2[px].xyz * 2.0 - 1.0;
                    const float nl = dot(n, n) > 1.0e-6 ? max(dot(normalize(n), gSunDir.xyz), 0.25) : 1.0;
                    const float rh = k * (z < f0 ? f0 : 3.0 * z) / z / nl;
                    s = d < rh ? saturate((float(band) - d) / max(rh - d, 1.0e-3)) : saturate(1.0 - (d - rh) * 0.5);
                    if (sdist > 0.0) s *= saturate((sdist - z) / (0.1 * sdist));
                    // DENOISE (1.5.1, owner: glass-block walls): our sun rays pass every glass instance (RT_MASK_GLASS is not in
                    // the sun mask), while the game's shadow map draws glass blocks as an alpha-tested caster (round light spots).
                    // Next to a window's frame shadow the select would erase that pattern in straight bands. A pixel whose path to
                    // the sun crosses glass keeps the game's mask (s = 0 = MULTIPLY). One glass-only ray, only inside the band and
                    // only on pixels our rays see lit (vis < 0.5: v ~ 0 there, the mask is ~0 whatever s is).
                    if (s > 0.0 && vis >= 0.5)
                    {
                        const float3 P = RtWorldPos(RtViewPos(px, InDepth[px]));
                        const float3 ng = dot(n, n) > 1.0e-6 ? normalize(n) : gSunDir.xyz;
                        RayDesc gr;
                        gr.Origin    = RtRayOrigin(P, ng, length(P - gCameraPos.xyz));
                        gr.Direction = gSunDir.xyz;
                        gr.TMin      = gSun.z;
                        gr.TMax      = gTrace.y;
                        if (RtTraceGlassOnly(gr)) s = 0.0;
                    }
                }
            }
            // DENOISE (1.5.1): strength t blends the final masks, mask = lerp(G, vis lerp(G, 1, s), t) = v lerp(G, 1, s'),
            // s' = t s vis / v (v = lerp(1, vis, t) >= 1 - t > 0 for t < 1): t = 1 is the select unchanged (bit for bit), t -> 0
            // the game's mask, and where both shadows agree (G = vis = 0) the result stays 0 at every t.
            if (str < 1.0) s *= str * vis / max(v, 1.0e-6);
            const float a = 1.0 - (1.0 - s) * v;                               // s = 0: (0, 0, 0, 1 - v) = MULTIPLY
            const float c = a > 1.0e-4 ? s * v / a : 0.0;
            o = float4(c, c, c, a);
        }
        SunApplyOut[px] = o;
    }
}

// ---- "game match" bound ----------------------------------------------------------------------------------------------
// gReserved1 = (strength 0..1, darkest, brightest, tint 0..1); strength 0 (or all zero) = no bound.
// Per pixel, luminance: T_rt = D + A_far (D = the colour before our add: direct sun, lamps, the game's fill lights, specular;
// A_far = our added diffuse without ray-traced AO), T_game = D + A_game (A_game = the game's own ambient diffuse that we replace:
// albedo x G(SH9(n)) x (1 - indoor), the WriteScreenAmbient term without its SHtop blend). r = T_rt / T_game is pulled into
// [darkest, brightest] with a soft knee (identity inside the band); A_far is scaled down (too bright) or topped up with the game's
// ambient colour (too dark); then the AO factor is applied per channel, so contact shadows survive. Tint: our added colour is moved
// toward the game's ambient chroma by `tint` at equal luminance. Direct light / sun shadows (D) are never changed.
float RtW4bLum(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }
float RtW4bBand(float r, float lo, float hi)
{
    const float w = max(min(0.1, 0.25 * (hi - lo)), 1.0e-3);   // knee width (ratio units), inside the band
    if (r > hi - w) return hi - w + w * (1.0 - exp(-(r - (hi - w)) / w));
    if (r < lo + w) return lo + w - w * (1.0 - exp(-((lo + w) - r) / w));
    return r;
}
// ---- end game match
#include "GameMatch.hlsli" // "Lighting look" bound (RT_CF_LOOK), after RtW4bLum / RtW4bBand

// ---- hideout: frame-relative game-match bound (RT_CF_MATCH_FRAME) ------------------------------------------------
// For places where the game has no ambient light of its own to compare against (the hideout, Hideout Siege raids; C#
// RtCalibMaps rows "hideout" / "suburbs"). Our light is only added to the game's own picture: per channel, the added light
// is at most (brightest - 1) x the game's lit colour of the pixel (cIn, after any ray-traced light shadows) and never
// negative, so the result stays within [1, brightest] x the game's colour. A soft knee on the luminance ratio keeps the cap
// smooth; the per-channel clamp after it makes the bound exact. gReserved1 = (strength, unused, brightest, unused);
// strength 0 = no bound, a partial strength blends toward the unbounded light. With this bit the ambient-based bound
// above, the tint and specular occlusion are off (nothing may take light away from the game's picture).
float3 RtMatchFrame(float3 added, float3 cIn)
{
    const float k = saturate(gReserved1.x);
    if (k <= 0.0) return added;
    const float  c  = max(gReserved1.z - 1.0, 0.0);               // the largest allowed share of the game's colour
    const float3 g  = max(cIn, 0.0);
    const float  Lg = RtW4bLum(g), La = RtW4bLum(max(added, 0.0));
    float3 a = max(added, 0.0);
    if (Lg > 1.0e-6 && La > 1.0e-6)
    {
        const float x  = La / Lg;
        const float w  = max(min(0.1, 0.25 * c), 1.0e-3);           // knee width (ratio units), inside the cap
        const float xk = x > c - w ? c - w + w * (1.0 - exp(-(x - (c - w)) / w)) : x;   // identity below c - w
        a *= max(xk, 0.0) / x;
    }
    return lerp(added, min(a, c * g), k);                          // per channel: 0 <= added <= c x game colour
}
// ---- end hideout

// ---- glowing surfaces (CSCompositeDirect, gPass.z RT_DPASS_EMIT) -----------------------------------------------------
// The glow rows' irradiance (u27 rgb, linear) is added in the GI's convention on top of the composite's own GI irradiance:
// delta = gGi.x x albedo x (G(E_gi + E_glow) - G(E_gi)), G = the frame's gamma curve (identity in a linear frame), capped at
// albedo x the brightest contributing glow row (u27 a). It is added after the game-match bound (the game has no light here).
float3 RtGlowDelta(float4 glow, float3 Egi, float3 albedo, bool gamma)
{
    if (!any(glow.rgb > 0.0)) return 0.0;
    const float3 e = max(Egi, 0.0);
    const float3 a = gamma ? RtFrameGamma(e + glow.rgb) - RtFrameGamma(e) : glow.rgb;
    return min(gGi.x * albedo * max(a, 0.0), albedo * max(glow.a, 0.0));
}

// ---- CSComposite / CSCompositeDirect (+ *Debug) ----------------------------------------------------------------------
// One body, four kernels: CSCompositeDirect (frames on which list B wrote the light-shadow deficit, u14) also takes the
// ray-traced light shadows out; CSComposite compiles that code away, so frames without such rows pay nothing for it.
// withDebug: the *Debug kernels read the view from gMode.y; the picture kernels compile as view RT_DEBUG_OFF, so no
// debug-view code (and none of its registers, samplers or the view-36 RayQuery) is in them. Native (Frame.cpp
// CompositeKernel) runs a *Debug kernel exactly when gMode.y != 0, so both give the same result on every frame.
void RtComposite(uint2 px, const bool withDirect, const bool withDebug, const bool withSun = false)
{
    if (any(px >= RtSize())) return;

    const uint  view  = withDebug ? gMode.y : RT_DEBUG_OFF;
    const bool  sky   = RtIsSky(InDepth[px]);
    const float absZ  = abs(LinearDepth[px]);                         // either sign convention; sky = 1e7
    const bool  noDen = RtHas(RT_CF_NO_DENOISER);
    const uint2 pk    = RtPackedOf(px);                               // checkerboard: the traced pixel of this pair
    const bool  giOn  = RtHas(RT_CF_GI) && !sky;
    const bool  gamma = RtHas(RT_CF_GAMMA_FRAME);

    const bool  matchFrame = RtHas(RT_CF_MATCH_FRAME);                // frame-relative bound (only adds light)
    const bool  reflOn = RtReflOn() && !sky && !matchFrame;
    const bool  soOn   = RtSpecOccOn() && giOn && !matchFrame;        // specular occlusion of the game's reflection term
    const bool  directOn = withDirect && !sky;                        // ray-traced light shadows (u14, trace_direct.hlsl)
    const bool  manyOn   = withDirect && RtDirectManyCount() != 0u;   // the stochastic tier wrote u15 / u18 this frame
    const bool  glowOn   = withDirect && (gPass.z & RT_DPASS_EMIT) != 0u && !sky;   // glowing surfaces: list B wrote u27
    const float4 glowIn  = glowOn ? EmitAdd[px] : 0.0;
    const bool  pbrOn    = withSun && RtSunPbrOn() && !sky;            // this frame's words (native: main view only)
    if (view == RT_DEBUG_OFF && !giOn && !reflOn && !directOn && !pbrOn) return;   // nothing to add: leave the colour untouched
    float4 cIn = ColorRW[px];                                         // the game's colour, read once

    // ---- light shadows: the shadowed part of the chosen lights' direct term, taken out before anything reads the colour
    float3 deficit = 0.0;
    if (directOn)
    {
        deficit = max(DirectDeficit[px].rgb, 0.0);                    // exact rows + the filtered stochastic part
        if (view == RT_DEBUG_OFF) cIn.rgb = max(cIn.rgb - deficit, 0.0);
        if (view == RT_DEBUG_OFF && !giOn && !reflOn && !pbrOn)
        {
            if (glowOn)
            {
                const float3 g0 = InGBuffer0[px].rgb;
                cIn.rgb += RtGlowDelta(glowIn, 0.0, gamma ? RtLinearToSrgb(g0) : g0, gamma);
            }
            if (any(deficit > 0.0) || glowOn) ColorRW[px] = cIn;
            return;
        }
    }

    // ---- the linear sun re-shade and the foliage transmission on the game's lit colour (after the deficit,
    //      before our GI): SunRelight.hlsli. The stencil (t26) is read only when the F0 floor or foliage is on (native: then valid).
    RtSunPbrOut sp; sp.c = cIn.rgb; sp.trans = 0.0;
    float pbrStc = 0.0;
    if (pbrOn)
    {
        pbrStc = (RtSunPbrF0() > 0.0 || RtSunPbrFol() > 0.0) ? StencilMask[px] : 0.0;
        sp = RtSunRelight(px, cIn.rgb, InGBuffer0[px], InGBuffer1[px], pbrStc);
        if (view == RT_DEBUG_OFF) cIn.rgb = sp.c;
    }
    // ---- end sun re-shade

    const float4 gb0 = InGBuffer0[px];                                // sRGB view: linear albedo
    const float3 gi  = max(noDen ? GiNoisy[pk].rgb : RtDnRead4(GiDenoised, px).rgb, 0.0);   // max() also drops NaN
    const float  aoS = saturate(noDen ? AoNoisy[pk] : RtDnRead1(AoDenoised, px));
    // material occlusion (the game's diffuse does not use it; gSun.w, default 0). 1.4: GB0.a is shader-family dependent
    // (p0 props 1, grass / trees exactly 0, terrain real occlusion): a = 0 means "unknown", not "fully occluded" (only behind gSun.w)
    const float  mo  = lerp(1.0, gb0.a > 0.0 ? saturate(gb0.a) : 1.0, saturate(gSun.w));
    const float  ao  = lerp(1.0, aoS, gGi.z);
    const float  fade = saturate((gGi2.y - absZ) / max(gGi2.w, 1.0e-3));  // 1 up to (maxDist - width), 0 at maxDist
    const bool aoPost = RtHas(RT_CF_AO_POST);
    float3 E = aoPost ? gi : gi * ao;
    if (giOn && fade < 1.0)                                           // fade band and beyond: the game's own sky term
    {
        float3 n = InGBuffer2[px].xyz * 2.0 - 1.0;
        const float nl2 = dot(n, n);
        n = nl2 > 1.0e-6 ? n * rsqrt(nl2) : float3(0.0, 1.0, 0.0);
        E = lerp(gGi.w * RtShadeSH9(n) * RtIndoorSkyScale(px), E, fade);   // x indoor factor
    }
    E *= mo;
    const float3 albedo = gamma ? RtLinearToSrgb(gb0.rgb) : gb0.rgb;  // gamma frame: the albedo value the game multiplies
    float3 added  = giOn ? gGi.x * albedo * (gamma ? RtFrameGamma(E) : E) : 0.0;
    if (aoPost) added *= lerp(1.0, gamma ? RtAoPost(ao) : ao, fade);
    // ---- game match (see RtW4bBand); only for the picture and debug view 1 (not with RT_CF_MATCH_FRAME)
    if (giOn && RtHas(RT_CF_LOOK) && !matchFrame && (view == RT_DEBUG_OFF || view == RT_DEBUG_GI_ADDED))
        added = RtLookBound(px, cIn.rgb, gb0.rgb, gi, fade, mo, gamma, added).added;
    else
    if (giOn && gReserved1.x > 0.0 && !matchFrame && (view == RT_DEBUG_OFF || view == RT_DEBUG_GI_ADDED))
    {
        float3 n = InGBuffer2[px].xyz * 2.0 - 1.0;
        const float nl2 = dot(n, n);
        n = nl2 > 1.0e-6 ? n * rsqrt(nl2) : float3(0.0, 1.0, 0.0);
        const float3 sh = RtShadeSH9(n);
        float3 Ef = gi;                                                // far field: the same E without the ray-traced AO
        if (fade < 1.0) Ef = lerp(gGi.w * sh * RtIndoorSkyScale(px), Ef, fade);
        Ef *= mo;
        float3 aFar = gGi.x * albedo * (gamma ? RtFrameGamma(Ef) : Ef);
        const float3 aoK = float3(aFar.r > 1.0e-6 ? added.r / aFar.r : 1.0, aFar.g > 1.0e-6 ? added.g / aFar.g : 1.0,
                                  aFar.b > 1.0e-6 ? added.b / aFar.b : 1.0);
        const float  sIn = RtHas(RT_CF_INDOOR) ? saturate(InIndoor[px].a) : 0.0;
        // The game's WriteScreenAmbient pass blends its diffuse toward the SH seen from straight up where the indoor mask is
        // set: lerp(G(SH9(n)), G(SH9(up)), 1 - (1 - s)^(1 / AmbientBlur)) x albedo x (1 - s).
        // gReserved0.x = asuint(1 / AmbientBlur) from C#; 0 = no blend.
        float3 gGameSh = gamma ? RtFrameGamma(sh) : sh;
        const float blurExp = asfloat(gReserved0.x);
        if (blurExp > 0.0 && sIn > 0.0)
        {
            const float3 shUp = RtShadeSH9(float3(0.0, 1.0, 0.0));
            const float  wTop = 1.0 - exp2(blurExp * log2(max(1.0 - sIn, 1.0e-6)));
            gGameSh = lerp(gGameSh, gamma ? RtFrameGamma(shUp) : shUp, saturate(wTop));
        }
        const float3 aGame = albedo * gGameSh * (1.0 - sIn);
        const float  Ld = RtW4bLum(max(cIn.rgb, 0.0));
        const float  Lf = RtW4bLum(aFar), Lg = RtW4bLum(aGame);
        const float  Tg = Ld + Lg;
        if (Tg > 1.0e-4)
        {
            const float k  = saturate(gReserved1.x);
            const float r  = (Ld + Lf) / Tg;
            const float r2 = lerp(r, RtW4bBand(r, gReserved1.y, max(gReserved1.z, gReserved1.y)), k);
            const float Lt = max(r2 * Tg - Ld, 0.0);
            if (Lt >= Lf) aFar += (Lt - Lf) * (Lg > 1.0e-6 ? aGame / Lg : float3(1.0, 1.0, 1.0));   // top up in the game's colour
            else          aFar *= Lt / max(Lf, 1.0e-6);
            const float La = RtW4bLum(aFar);
            // The tint rescales the game's ambient colour to our luminance La. A strong local light (D) lets La reach up to
            // 0.2 x D (the ratio counts D), i.e. hundreds of times the game's near-black ambient Lg, whose gamma-space chroma
            // is degenerate there (Unity's -0.055 offset clamps the weakest channel: pure blue / cyan / purple / yellow by
            // normal) -> rainbow fringes on white surfaces under a flashlight. So the tinted share is at most
            // max(2, brightest) x the game's own ambient; no effect whenever La <= max(2, brightest) x Lg.
            if (Lg > 1.0e-6 && La > 1.0e-6)
                aFar = lerp(aFar, aGame * (La / Lg), saturate(gReserved1.w) * k * saturate(max(2.0, gReserved1.z) * Lg / La));   // bounded tint
            added = max(aFar * aoK, 0.0);
        }
    }
    // ---- end game match
    // ---- frame-relative bound (RtMatchFrame), for the picture and debug view 1
    if (giOn && matchFrame && (view == RT_DEBUG_OFF || view == RT_DEBUG_GI_ADDED)) added = RtMatchFrame(added, cIn.rgb);
    // ---- end hideout

    const float3 glowD = glowOn ? RtGlowDelta(glowIn, giOn ? E : 0.0, albedo, gamma) : 0.0;   // glowing surfaces (outside the game-match bound)

    float so = 1.0;                                                   // specular occlusion factor (debug view 19)
    // the F0 floor (not on character / hands pixels) and the rough specular in our reflection weight (Refl.hlsli RtReflDeltaPbr)
    const float pbrF0 = pbrOn && pbrStc < 0.25 ? RtSunPbrF0() : 0.0;
    const float pbrRs = pbrOn ? RtSunPbrSpec() : 0.0;
    const bool  rsOn  = pbrRs > 0.0 && gReflK.z > 0u && giOn && !matchFrame;   // the game's cube copy and our GI
    const float3 reflDelta = (reflOn || soOn || rsOn)
        ? (withSun ? RtReflDeltaPbr(px, InDepth[px], reflOn, soOn, gi, ao, fade, pbrF0, rsOn ? pbrRs : 0.0, so)
                   : RtReflDelta(px, InDepth[px], reflOn, soOn, gi, ao, fade, so)) : 0.0;   // change of the game's reflection term
    if (view == RT_DEBUG_OFF)
    {
        float4 c = cIn;
        c.rgb += added + glowD;
        if (reflOn || soOn || rsOn) c.rgb = max(c.rgb + reflDelta, 0.0);   // the subtraction can only go below 0 by fp error
        ColorRW[px] = c;
        return;
    }

    float3 d;
    switch (view)
    {
    case RT_DEBUG_GI_ADDED:     d = added; break;
    case RT_DEBUG_GI_DENOISED:  d = max(RtDnRead4(GiDenoised, px).rgb, 0.0); break;
    case RT_DEBUG_GI_NOISY:     d = max(GiNoisy[pk].rgb, 0.0); break;
    case RT_DEBUG_AO_DENOISED:  d = saturate(RtDnRead1(AoDenoised, px)).xxx; break;
    case RT_DEBUG_AO_NOISY:     d = saturate(AoNoisy[pk]).xxx; break;
    case RT_DEBUG_SUN_DENOISED: d = saturate(SunDenoised[px]).xxx; break;
    case RT_DEBUG_SUN_NOISY:    d = saturate(SunNoisy[px] / max(gTrace.y, 1.0e-3)).xxx; break;  // 0 m black .. >= sun max ray white
    case RT_DEBUG_NORMALS:      d = sky ? 0.0 : RtOctDecode(Normals[px].rg) * 0.5 + 0.5; break;  // decoded guide
    case RT_DEBUG_DEPTH:        d = saturate(absZ / max(gGi2.y, 1.0e-3)).xxx; break;            // sky white
    case RT_DEBUG_MOTION:
    {
        const float4 m = Motion[px];
        d = float3(saturate(abs(m.xy) * 50.0), saturate(abs(m.z) * 10.0));   // b: 0.1 m of depth change per frame = 1
        break;
    }
    case RT_DEBUG_RR_VIEW:      d = RrDebug[px].rgb; break;
    case RT_DEBUG_ALBEDO:       { const float3 a = DiffuseAlbedo[px].rgb; d = a * a; break; }   // guide, decoded (linear)
    case RT_DEBUG_INDOOR:       d = RtDebugIndoor(px); break;
    case RT_DEBUG_GI_LAMPS:     d = max(GiNoisy[pk].rgb, 0.0); break;                             // = view 3
    case RT_DEBUG_REFL_ADDED:   d = float3(RtW4bLum(max(-reflDelta, 0.0)), RtW4bLum(max(reflDelta, 0.0)), 0.0) * 4.0; break;   // r removed, g added
    case RT_DEBUG_REFL_DENOISED: d = max(RtDnRead4(ReflDenoised, px).rgb, 0.0); break;
    case RT_DEBUG_REFL_NOISY:   d = max(ReflNoisy[px].rgb, 0.0); break;
    case RT_DEBUG_DIRECT:       d = deficit * 4.0; break;                                        // what the light-shadow pass takes out
    case RT_DEBUG_SPEC_OCC:     d = so.xxx; break;                                               // white = the game's term unchanged
    case RT_DEBUG_DIRECT_MANY:  d = manyOn && !sky ? saturate(DirectFilt[uint2(px.x, px.y + gSize.y)]) * DirectSumB[px].rgb * 4.0 : 0.0; break;
    case RT_DEBUG_DIRECT_FRAW:  d = manyOn && !sky ? DirectSumB[px].aaa : 0.0; break;
    case RT_DEBUG_DIRECT_F:     d = manyOn && !sky ? saturate(DirectFilt[uint2(px.x, px.y + gSize.y)]).xxx : 0.0; break;
    case RT_DEBUG_GLOW_ADDED:   d = glowD * 4.0; break;                                         // glow light added x 4
    case RT_DEBUG_EMISSION:     d = gamma ? RtFrameGamma(max(glowIn.rgb, 0.0)) : max(glowIn.rgb, 0.0); break;   // emission rays see here
    case RT_DEBUG_SHAFTS:                                                                        // the light-shaft texture x 4
    {
        const uint f = ((gKnobs.w >> 20) & 3u) == 1u ? 4u : 2u;                                  // Shafts.hlsli RtShaftDown
        d = ((gKnobs.w >> 12) & 0xFFu) != 0u ? ShaftsOut[min(px / f, gSize.xy / f - 1u)].rgb * 4.0 : 0.0;
        break;
    }
    case RT_DEBUG_SUNSHAFTS:                                                                     // the sun's part of u23 x 8
    case RT_DEBUG_SUNSHAFT_VIS:                                                                  // lit fraction along the ray (grey)
    {
        // in these views the sun march overwrites u23 with its own term only (no lamp shafts added)
        const uint f = ((gKnobs.w >> 20) & 3u) == 1u ? 4u : 2u;
        const float k = gMode.y == RT_DEBUG_SUNSHAFTS ? 8.0 : 1.0;
        d = (gLights.w & RT_LIGHTS_W_SUNSHAFT) != 0u ? ShaftsOut[min(px / f, gSize.xy / f - 1u)].rgb * k : 0.0;
        break;
    }
    // ---- 1.4: 35 / 37 here; 36 Spec.hlsli's function, 38 SkinMotion.hlsli's function (composited here)
    case RT_DEBUG_CLOUD:                                                                         // the cloud cookie at the surface (grey;
    {                                                                                            //  white = lit; sky / no cookie: dark blue)
        const bool have = gCloud.y != 0.0 || any(gCloudU.xyz != 0.0) || any(gCloudV.xyz != 0.0);
        d = !sky && have ? saturate(RtCloudCookie(RtWorldPos(RtViewPos(px, InDepth[px])))).xxx : float3(0.0, 0.0, 0.25);
        break;
    }
    case RT_DEBUG_HIT_SPEC:     { const float4 h = RtDebugHitSpec(px); d = h.a > 0.0 ? h.rgb : 0.0; break; }   // Spec.hlsli
    case RT_DEBUG_STENCIL:      d = RtExt(RT_EXT_STENCIL_FP_MOTION) || any(StencilMask[px] != 0.0) ? StencilMask[px].xxx : float3(0.0, 0.0, 0.25); break;   // 0.5 character, 1 hands
    case RT_DEBUG_SKIN_MOTION:  { const float4 m = RtDebugSkinMotion(px); d = m.a > 0.0 ? m.rgb : 0.0; break; }  // SkinMotion.hlsli (x 10 inside)
    case RT_DEBUG_MAT_ALBEDO:                                                                    // 39-42 MatView.hlsli
    case RT_DEBUG_MAT_F0:
    case RT_DEBUG_MAT_SMOOTH:
    case RT_DEBUG_MAT_CLASS:    d = RtDebugMatView(px, view, sky); break;
    case RT_DEBUG_SUNPBR:                                                                        // re-shade change x 4
    {                                                                                            //  (r darker, g brighter), b transmission x 4
        const float dl = RtW4bLum(sp.c) - RtW4bLum(cIn.rgb);
        d = float3(max(-dl, 0.0), max(dl, 0.0), RtW4bLum(sp.trans)) * 4.0;
        break;
    }
    default:                    d = float3(1.0, 0.0, 1.0); break;                               // unknown view: magenta
    }
    ColorRW[px] = float4(d, 1.0);
}

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSComposite(uint3 id : SV_DispatchThreadID) { RtComposite(id.xy, false, false); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSCompositeDirect(uint3 id : SV_DispatchThreadID) { RtComposite(id.xy, true, false); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSCompositeDebug(uint3 id : SV_DispatchThreadID) { RtComposite(id.xy, false, true, true); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSCompositeDirectDebug(uint3 id : SV_DispatchThreadID) { RtComposite(id.xy, true, true, true); }

// ---- the picture kernels with the sun re-shade (native picks them on frames with RT_EXT_SUNPBR) -------------------------------
[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSCompositeSun(uint3 id : SV_DispatchThreadID) { RtComposite(id.xy, false, false, true); }

[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSCompositeDirectSun(uint3 id : SV_DispatchThreadID) { RtComposite(id.xy, true, false, true); }

// Replay-only gamma of CSCompositeCap: Unity's LinearToGammaSpace, or a plain power curve without the toe (gPass.z bit 1).
float3 RtCapGamma(float3 c, bool powG) { return powG ? exp2(log2(max(c, 1.0e-10)) * (1.0 / 2.2)) : RtFrameGamma(c); }

// ---- CSCompositeCap (frame-capture replay only) ------------------------------------------------------------------------------------------------
[RootSignature(RT_ROOTSIG)]
[numthreads(8, 8, 1)]
void CSCompositeCap(uint3 id : SV_DispatchThreadID)
{
    const uint2 px = id.xy;
    if (any(px >= RtSize())) return;
    // replay switches (gPass.z): bit 0 = AO applied after the gamma curve, bit 1 = plain power gamma x^(1/2.2) (no toe)
    const bool aoAfter = (gPass.z & 1u) != 0u, powG = (gPass.z & 2u) != 0u;
    RtCapOut[uint3(px, 0u)] = float4(0.0, 0.0, 1.0, 0.0);
    RtCapOut[uint3(px, 1u)] = 0.0;
    RtCapOut[uint3(px, 2u)] = 0.0;
    RtCapOut[uint3(px, 3u)] = 0.0;

    const uint  view  = gMode.y;
    const bool  sky   = RtIsSky(InDepth[px]);
    const float absZ  = abs(LinearDepth[px]);                         // either sign convention; sky = 1e7
    const bool  noDen = RtHas(RT_CF_NO_DENOISER);
    const uint2 pk    = RtPackedOf(px);                               // checkerboard: the traced pixel of this pair
    const bool  giOn  = RtHas(RT_CF_GI) && !sky;
    const bool  gamma = RtHas(RT_CF_GAMMA_FRAME);

    if (view == RT_DEBUG_OFF && !giOn) return;                        // nothing to add: leave the colour untouched
    const bool matchFrame = RtHas(RT_CF_MATCH_FRAME);                 // frame-relative bound, as in CSComposite

    const float4 gb0 = InGBuffer0[px];                                // sRGB view: linear albedo
    const float3 gi  = max(noDen ? GiNoisy[pk].rgb : RtDnRead4(GiDenoised, px).rgb, 0.0);   // max() also drops NaN
    const float  aoS = saturate(noDen ? AoNoisy[pk] : RtDnRead1(AoDenoised, px));
    // material occlusion (the game's diffuse does not use it; gSun.w, default 0). 1.4: GB0.a is shader-family dependent
    // (p0 props 1, grass / trees exactly 0, terrain real occlusion): a = 0 means "unknown", not "fully occluded" (only behind gSun.w)
    const float  mo  = lerp(1.0, gb0.a > 0.0 ? saturate(gb0.a) : 1.0, saturate(gSun.w));
    const float  ao  = lerp(1.0, aoS, gGi.z);
    const float  fade = saturate((gGi2.y - absZ) / max(gGi2.w, 1.0e-3));  // 1 up to (maxDist - width), 0 at maxDist
    const bool aoPost = RtHas(RT_CF_AO_POST) && !aoAfter;           // the live RT_CF_AO_POST bit
    float3 E = (aoAfter || aoPost) ? gi : gi * ao;
    if (giOn && fade < 1.0)                                           // fade band and beyond: the game's own sky term
    {
        float3 n = InGBuffer2[px].xyz * 2.0 - 1.0;
        const float nl2 = dot(n, n);
        n = nl2 > 1.0e-6 ? n * rsqrt(nl2) : float3(0.0, 1.0, 0.0);
        E = lerp(gGi.w * RtShadeSH9(n) * RtIndoorSkyScale(px), E, fade);   // x indoor factor
    }
    E *= mo;
    RtCapOut[uint3(px, 3u)] = float4(E, fade);
    const float3 albedo = gamma ? RtLinearToSrgb(gb0.rgb) : gb0.rgb;  // gamma frame: the albedo value the game multiplies
    float3 added  = giOn ? gGi.x * albedo * (gamma ? RtCapGamma(E, powG) : E) : 0.0;
    if (aoAfter) added *= lerp(1.0, ao, fade);
    if (aoPost) added *= lerp(1.0, gamma ? RtAoPost(ao) : ao, fade);
    // ---- game match (see RtW4bBand); only for the picture and debug view 1 (not with RT_CF_MATCH_FRAME)
    if (giOn && RtHas(RT_CF_LOOK) && !matchFrame && (view == RT_DEBUG_OFF || view == RT_DEBUG_GI_ADDED))
    {
        const RtLookOut lk = RtLookBound(px, ColorRW[px].rgb, gb0.rgb, gi, fade, mo, gamma, added);
        RtCapOut[uint3(px, 0u)] = float4(lk.r, lk.r2, lk.s, saturate(RtLookH(gReserved1.x).x));
        RtCapOut[uint3(px, 1u)] = float4(lk.farD, lk.Lg);
        added = lk.added;
    }
    else
    if (giOn && gReserved1.x > 0.0 && !matchFrame && (view == RT_DEBUG_OFF || view == RT_DEBUG_GI_ADDED))
    {
        float3 n = InGBuffer2[px].xyz * 2.0 - 1.0;
        const float nl2 = dot(n, n);
        n = nl2 > 1.0e-6 ? n * rsqrt(nl2) : float3(0.0, 1.0, 0.0);
        const float3 sh = RtShadeSH9(n);
        float3 Ef = gi;                                                // far field: the same E without the ray-traced AO
        if (fade < 1.0) Ef = lerp(gGi.w * sh * RtIndoorSkyScale(px), Ef, fade);
        Ef *= mo;
        float3 aFar = gGi.x * albedo * (gamma ? RtCapGamma(Ef, powG) : Ef);
        const float3 aFar0 = aFar;
        RtCapOut[uint3(px, 1u)] = float4(aFar0, 0.0);
        const float3 aoK = float3(aFar.r > 1.0e-6 ? added.r / aFar.r : 1.0, aFar.g > 1.0e-6 ? added.g / aFar.g : 1.0,
                                  aFar.b > 1.0e-6 ? added.b / aFar.b : 1.0);
        const float  sIn = RtHas(RT_CF_INDOOR) ? saturate(InIndoor[px].a) : 0.0;
        // Indoor blend toward the SH seen from straight up, as in CSComposite.
        float3 gGameSh = gamma ? RtCapGamma(sh, powG) : sh;
        const float blurExp = asfloat(gReserved0.x);
        if (blurExp > 0.0 && sIn > 0.0)
        {
            const float3 shUp = RtShadeSH9(float3(0.0, 1.0, 0.0));
            const float  wTop = 1.0 - exp2(blurExp * log2(max(1.0 - sIn, 1.0e-6)));
            gGameSh = lerp(gGameSh, gamma ? RtCapGamma(shUp, powG) : shUp, saturate(wTop));
        }
        const float3 aGame = albedo * gGameSh * (1.0 - sIn);
        const float  Ld = RtW4bLum(max(ColorRW[px].rgb, 0.0));
        const float  Lf = RtW4bLum(aFar), Lg = RtW4bLum(aGame);
        const float  Tg = Ld + Lg;
        if (Tg > 1.0e-4)
        {
            const float k  = saturate(gReserved1.x);
            const float r  = (Ld + Lf) / Tg;
            const float r2 = lerp(r, RtW4bBand(r, gReserved1.y, max(gReserved1.z, gReserved1.y)), k);
            const float Lt = max(r2 * Tg - Ld, 0.0);
            RtCapOut[uint3(px, 0u)] = float4(r, r2, Lt / max(Lf, 1.0e-6), k);
            RtCapOut[uint3(px, 1u)] = float4(aFar0, Lg);
            if (Lt >= Lf) aFar += (Lt - Lf) * (Lg > 1.0e-6 ? aGame / Lg : float3(1.0, 1.0, 1.0));   // top up in the game's colour
            else          aFar *= Lt / max(Lf, 1.0e-6);
            const float La = RtW4bLum(aFar);
            // Bounded tint, as in CSComposite.
            if (Lg > 1.0e-6 && La > 1.0e-6)
                aFar = lerp(aFar, aGame * (La / Lg), saturate(gReserved1.w) * k * saturate(max(2.0, gReserved1.z) * Lg / La));   // bounded tint
            added = max(aFar * aoK, 0.0);
        }
    }
    // ---- end game match
    // ---- frame-relative bound, as in CSComposite
    if (giOn && matchFrame && (view == RT_DEBUG_OFF || view == RT_DEBUG_GI_ADDED)) added = RtMatchFrame(added, ColorRW[px].rgb);
    // ---- end hideout
    RtCapOut[uint3(px, 2u)] = float4(added, RtW4bLum(max(ColorRW[px].rgb, 0.0)));

    if (view == RT_DEBUG_OFF)
    {
        float4 c = ColorRW[px];
        c.rgb += added;
        ColorRW[px] = c;
        return;
    }

    float3 d;
    switch (view)
    {
    case RT_DEBUG_GI_ADDED:     d = added; break;
    case RT_DEBUG_GI_DENOISED:  d = max(RtDnRead4(GiDenoised, px).rgb, 0.0); break;
    case RT_DEBUG_GI_NOISY:     d = max(GiNoisy[pk].rgb, 0.0); break;
    case RT_DEBUG_AO_DENOISED:  d = saturate(RtDnRead1(AoDenoised, px)).xxx; break;
    case RT_DEBUG_AO_NOISY:     d = saturate(AoNoisy[pk]).xxx; break;
    case RT_DEBUG_SUN_DENOISED: d = saturate(SunDenoised[px]).xxx; break;
    case RT_DEBUG_SUN_NOISY:    d = saturate(SunNoisy[px] / max(gTrace.y, 1.0e-3)).xxx; break;  // 0 m black .. >= sun max ray white
    case RT_DEBUG_NORMALS:      d = sky ? 0.0 : RtOctDecode(Normals[px].rg) * 0.5 + 0.5; break;  // decoded guide
    case RT_DEBUG_DEPTH:        d = saturate(absZ / max(gGi2.y, 1.0e-3)).xxx; break;            // sky white
    case RT_DEBUG_MOTION:
    {
        const float4 m = Motion[px];
        d = float3(saturate(abs(m.xy) * 50.0), saturate(abs(m.z) * 10.0));   // b: 0.1 m of depth change per frame = 1
        break;
    }
    case RT_DEBUG_RR_VIEW:      d = RrDebug[px].rgb; break;
    case RT_DEBUG_ALBEDO:       { const float3 a = DiffuseAlbedo[px].rgb; d = a * a; break; }   // guide, decoded (linear)
    case RT_DEBUG_INDOOR:       d = RtDebugIndoor(px); break;
    case RT_DEBUG_GI_LAMPS:     d = max(GiNoisy[pk].rgb, 0.0); break;                             // = view 3
    default:                    d = float3(1.0, 0.0, 1.0); break;                               // unknown view: magenta
    }
    ColorRW[px] = float4(d, 1.0);
}
