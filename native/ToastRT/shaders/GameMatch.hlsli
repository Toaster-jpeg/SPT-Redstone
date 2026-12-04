// GameMatch.hlsli - 1.5: the "Lighting look" (Game / Balanced / Realistic) version of the composite's
// "game match" bound, with the character guard, the linear sum of our added light and the readability floor. Included by
// composite.hlsl only; used by CSComposite* and CSCompositeCap when RT_CF_LOOK is set. Without RT_CF_LOOK the composite runs
// its 1.4 bound unchanged (the "Game" look = bit for bit the 1.4 picture).
//
// Constants with RT_CF_LOOK (C# RtGameMatch.FillConstants; the main view only, never the scope view):
//   gReserved1 = four uints (asuint), each two f16 halves: lo half = environment, hi half = characters
//     x: strength k (0..1)        | linear sum m (0..1, environment only; characters always 0)
//     y: darkest  (environment)   | darkest  (characters = the "Game match" band)
//     z: brightest (environment)  | brightest (characters)
//     w: tint      (environment)  | tint      (characters)
//   gReserved0.x = asuint(1 / AmbientBlur) as for the 1.4 bound.
//   RT_CF_LOOK_FLOOR: the readability floor (below). RT_EXT_LOOK_GUARD (native keeps it only on frames whose t26 C# wrote):
//   pixels with StencilMask >= 0.25 (0.5 character, 1 hands) use the character band, gamma sum, no floor.
//
// What it computes, per pixel (luminance in the frame's gamma space, as the 1.4 bound):
//   1. Our added light x (the 1.4 add, albedo x G(E) in the game's ambient convention) as a display increment
//      D(x) = lerp(x, P(Pi(c) + Pi(x)) - c, m) on luminance (x scaled by that ratio of the far field, per pixel),
//      P(v) = v^(1/2.2) (the display's power law), Pi(v) = v^2.2: m = 0 is the 1.4
//      gamma sum c + x; m = 1 sums in linear light: in shade (c = 0) D = x exactly (the game's own ambient
//      convention and our AO-after-gamma stay as they are), on lit surfaces (c > 0) the increment shrinks as light adds
//      physically (sunlit: +37 % -> -0.6 % vs a linear render). Not Unity's curve here: its -0.055 toe makes
//      G(Gi(a) + Gi(b)) far larger than a + b for dark a, b (two dark terms 0.004 each sum to 0.024): dark rooms would brighten.
//   2. r = (L_direct + L(D_far)) / (L_direct + L_game) is pulled into [darkest, brightest] with the 1.4 soft knee (RtW4bBand),
//      against the game's own picture (the vanilla gamma sum, its WriteScreenAmbient term incl. the indoor blend).
//   3. Readability floor (RT_CF_LOOK_FLOOR, environment pixels): where the game's own picture is dark (T_game below
//      RT_LOOK_DARK_T1, fully below RT_LOOK_DARK_T0) the linear sum fades out and the lower limit rises to RT_LOOK_DARK_LO = 1: in dark places our light
//      never takes the game's fill light away (contact shadows from our AO still apply), so dark rooms, night and covered
//      regions stay as readable as the game's (gate G3: >= 0.9x vanilla); the upper limit there is at most RT_LOOK_DARK_HI.
//   4. Tint toward the game's ambient colour (bounded as in 1.4), then the AO factor per channel (contact shadows survive).
#ifndef TOASTRT_GAMEMATCH_HLSLI
#define TOASTRT_GAMEMATCH_HLSLI

#define RT_CF_LOOK          0x00010000u   // gMode.x bit 16: the look bound below replaces the 1.4 bound (ToastRT.h)
#define RT_CF_LOOK_FLOOR    0x00020000u   // gMode.x bit 17: readability floor in dark places (environment pixels)
#ifndef RT_EXT_LOOK_GUARD
#define RT_EXT_LOOK_GUARD   0x400u        // gExtFlags.x: t26 holds this frame's character / hands mask (ToastRT.h)
#endif
#define RT_LOOK_DARK_T0     0.12          // T_game (gamma luminance of the game's pixel) at and below which the floor is full
#define RT_LOOK_DARK_T1     0.20          // ... and above which it is gone (outdoor shade by day: about 0.2-0.35)
#define RT_LOOK_DARK_LO     1.0           // the lower limit there: never darker than the game's fill (before contact AO)
#define RT_LOOK_DARK_HI     1.20          // the upper limit there: the Game band's top (dark places not washed out)

float2 RtLookH(float packed) { const uint u = asuint(packed); return float2(f16tof32(u & 0xFFFFu), f16tof32(u >> 16)); }

struct RtLookOut
{
    float3 added;          // what the composite adds to the colour
    float  r, r2, s, Lg;   // CSCompositeCap slices: ratio before / after the band, Lt / Lf, the game's ambient luminance
    float3 farD;           // far-field add before the band (display increment)
};

// cIn: the game's colour (after light shadows); gb0: GBuffer0 through the sRGB view (linear albedo); gi: denoised GI;
// fade, mo: as in the composite; added: the composite's 1.4 add (gamma convention, AO applied). Call only when giOn.
RtLookOut RtLookBound(uint2 px, float3 cIn, float3 gb0, float3 gi, float fade, float mo, bool gamma, float3 added)
{
    RtLookOut o;
    o.added = added; o.r = 1.0; o.r2 = 1.0; o.s = 1.0; o.Lg = 0.0; o.farD = 0.0;
    const bool  ch   = RtExt(RT_EXT_LOOK_GUARD) && StencilMask[px] >= 0.25;    // character or hands: the Game band
    const float2 km  = RtLookH(gReserved1.x);
    const float2 lo2 = RtLookH(gReserved1.y), hi2 = RtLookH(gReserved1.z), ti2 = RtLookH(gReserved1.w);
    const float k    = saturate(km.x);
    float m          = (ch || !gamma) ? 0.0 : saturate(km.y);
    float lo         = ch ? lo2.y : lo2.x;
    float hi         = ch ? hi2.y : hi2.x;
    const float tint = ch ? ti2.y : ti2.x;

    float3 n = InGBuffer2[px].xyz * 2.0 - 1.0;
    const float nl2 = dot(n, n);
    n = nl2 > 1.0e-6 ? n * rsqrt(nl2) : float3(0.0, 1.0, 0.0);
    const float3 sh = RtShadeSH9(n);
    const float3 albedo = gamma ? RtLinearToSrgb(gb0) : gb0;
    // the game's own ambient (WriteScreenAmbient incl. its indoor blend toward the SH from above), as in the 1.4 bound
    const float  sIn = RtHas(RT_CF_INDOOR) ? saturate(InIndoor[px].a) : 0.0;
    float3 gGameSh = gamma ? RtFrameGamma(sh) : sh;
    const float blurExp = asfloat(gReserved0.x);
    if (blurExp > 0.0 && sIn > 0.0)
    {
        const float3 shUp = RtShadeSH9(float3(0.0, 1.0, 0.0));
        const float  wTop = 1.0 - exp2(blurExp * log2(max(1.0 - sIn, 1.0e-6)));
        gGameSh = lerp(gGameSh, gamma ? RtFrameGamma(shUp) : shUp, saturate(wTop));
    }
    const float3 aGame = albedo * gGameSh * (1.0 - sIn);
    const float  Ld = RtW4bLum(max(cIn, 0.0)), Lg = RtW4bLum(aGame);
    const float  Tg = Ld + Lg;                                        // the game's own picture (vanilla gamma sum)
    o.Lg = Lg;
    if (!ch && RtHas(RT_CF_LOOK_FLOOR))                               // readability floor in dark places
    {
        // Keyed on the game's ambient LIGHT (its SH incl. the indoor blend and mask), not on its picture
        // T_game: the band no longer depends on the pixel's albedo or direct light, so the look stays monotone in both (the
        // T_game key inverted gravel / leaf texture and amplified sun-visibility noise). RT_LOOK_DARK_T0 / T1 / 0.4 (a typical
        // gamma albedo) = 0.30 / 0.50.
        const float Ig  = RtW4bLum(gGameSh) * (1.0 - sIn);
        const float lit = smoothstep(RT_LOOK_DARK_T0 / 0.4, RT_LOOK_DARK_T1 / 0.4, Ig);   // 0 dark .. 1 lit
        lo = max(lo, lerp(RT_LOOK_DARK_LO, lo, lit));
        hi = min(hi, lerp(min(hi, RT_LOOK_DARK_HI), hi, lit));
        m *= lit;                                                     // dark places keep the game's (gamma) sum
    }

    float3 Ef = gi;                                                   // far field: E without the ray-traced AO
    if (fade < 1.0) Ef = lerp(gGi.w * sh * RtIndoorSkyScale(px), Ef, fade);
    Ef *= mo;
    float3 dFar = gGi.x * albedo * (gamma ? RtFrameGamma(Ef) : Ef);   // gamma sum (m = 0)
    float3 dAdd = added;
    if (m > 0.0)                                                      // linear sum, blended by m
    {
        // on luminance (3 scalar powers, not 15 per-channel ones: +0.06 -> see report): the far field's increment shrinks by
        // q = (P(Pi(Ld) + Pi(Lf)) - Ld) / Lf; both adds take the same q, so our AO ratio and the colour stay as they are
        const float Lc = RtW4bLum(max(cIn, 0.0)), Lx = RtW4bLum(dFar);
        if (Lx > 1.0e-6)
        {
            const float lc = Lc > 0.0 ? exp2(2.2 * log2(Lc)) : 0.0;
            const float q  = (exp2((1.0 / 2.2) * log2(lc + exp2(2.2 * log2(Lx)))) - Lc) / Lx;
            const float s  = lerp(1.0, saturate(q), m);
            dFar *= s; dAdd *= s;
        }
    }
    o.farD = dFar;
    const float3 aoK = float3(dFar.r > 1.0e-6 ? dAdd.r / dFar.r : 1.0, dFar.g > 1.0e-6 ? dAdd.g / dFar.g : 1.0,
                              dFar.b > 1.0e-6 ? dAdd.b / dFar.b : 1.0);
    if (Tg <= 1.0e-4) { o.added = max(dAdd, 0.0); return o; }
    const float  Lf = RtW4bLum(dFar);
    hi = max(hi, lo);
    const float r  = (Ld + Lf) / Tg;
    const float r2 = lerp(r, RtW4bBand(r, lo, hi), k);
    const float Lt = max(r2 * Tg - Ld, 0.0);
    if (Lt >= Lf) dFar += (Lt - Lf) * (Lg > 1.0e-6 ? aGame / Lg : float3(1.0, 1.0, 1.0));   // top up in the game's colour
    else          dFar *= Lt / max(Lf, 1.0e-6);
    const float La = RtW4bLum(dFar);
    if (Lg > 1.0e-6 && La > 1.0e-6)                                   // bounded tint (as in 1.4)
        dFar = lerp(dFar, aGame * (La / Lg), saturate(tint) * k * saturate(max(2.0, hi) * Lg / La));
    o.added = max(dFar * aoK, 0.0);
    o.r = r; o.r2 = r2; o.s = Lt / max(Lf, 1.0e-6);
    return o;
}

#endif
