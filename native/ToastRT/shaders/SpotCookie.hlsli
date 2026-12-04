// SpotCookie.hlsli - the default spot-light cookie of the lamp shafts, as the host hands it over at run time.
//
// The DLL carries no cookie data. Once per session the host reads the game's default spot cookie (the texture its volumetric
// lights use for a spot lamp without a cookie of its own) and hands it over with RtSetShaftCookie (feature "shaft-cookie"):
// one byte per texel, row 0 = v 0. Native uploads it as an R8_UINT texture and binds it at t23. Until it exists the lamp-shaft
// pass does not run, so the helper below is never reached with a null view.
//
// Interface (the only thing shaft code should use):
//   float RtShaftCookie(float2 uv)
//     uv:      cookie coordinates in [0, 1]^2 (u = x, v = row); values outside are clamped to the edge texels.
//     returns: the cookie value in [0, 1] (byte / 255), bilinear between the four nearest texels, clamp to edge, mip 0 only,
//              in full fp32 (the hardware filter's 8-bit weight fraction is not modelled).
// Include after Bindings.hlsli (the root signature reserves t23 in its SRV table).
#ifndef TOASTRT_SPOTCOOKIE_HLSLI
#define TOASTRT_SPOTCOOKIE_HLSLI

Texture2D<uint> ShaftCookie : register(t23);   // R8_UINT W x H (RtSetShaftCookie)

// One texel, coordinates clamped to the texture.
float RtShaftCookieTexel(int2 t, int2 size)
{
    t = clamp(t, int2(0, 0), size - 1);
    return float(ShaftCookie.Load(int3(t, 0))) * (1.0 / 255.0);
}

float RtShaftCookie(float2 uv)
{
    uint w, h;
    ShaftCookie.GetDimensions(w, h);
    const int2   size = int2(w, h);
    const float2 t = uv * float2(size) - 0.5;
    const float2 f = frac(t);
    const int2   i = int2(floor(t));
    const float a = RtShaftCookieTexel(i, size),              b = RtShaftCookieTexel(i + int2(1, 0), size);
    const float c = RtShaftCookieTexel(i + int2(0, 1), size), d = RtShaftCookieTexel(i + int2(1, 1), size);
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

#endif // TOASTRT_SPOTCOOKIE_HLSLI
