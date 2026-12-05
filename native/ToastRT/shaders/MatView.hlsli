// MatView.hlsli - debug views 39-42 show the game's
// material values against physical ranges and the material class read from G-buffer signatures. Debug only: composite.hlsl
// calls RtDebugMatView from the *Debug twin kernels (RtComposite withDebug); the picture kernels never reference this file's
// functions, so their code is unchanged (dead code is not emitted).
//
// Inputs, as the composite reads them: InGBuffer0 / InGBuffer1 are sRGB views, so rgb reads the LINEAR value of what the game
// stored (the physical albedo / F0 of a gamma-space texture); the alpha channels are plain UNORM (no decode). InGBuffer2 =
// world normal * 0.5 + 0.5. t26 StencilMask (0.5 character, 1 hands). Thermal vision replaces GB0 with heat: views are
// meaningless then. The scope view (view 1) shows the normal picture for these views (native keeps 1..10, 12, 13 there).
//
// Colour key (display values; "shade" = 0.65 .. 1.0 by the surface normal against a fixed key direction, so the geometry
// stays readable in the flat-colour views 40-42; sky is black in every view):
//   39 RT_DEBUG_MAT_ALBEDO   albedo vs the non-metal range (luminance of the linear albedo):
//        blue   (0.10, 0.30, 1.00) too dark:      luminance < sRGB 30/255 (0.0130 linear; "The PBR Guide", McDermott 2018)
//        red    (1.00, 0.10, 0.10) too bright:    any channel > sRGB 240/255 (0.8714 linear)
//        yellow (1.00, 0.85, 0.00) too saturated: HSV saturation of the stored (sRGB) value > 0.80 (the weakest channel
//                                  below 20 % of the strongest; heuristic, natural materials rarely go further)
//        grey   0.8 x sRGB(luminance)  in range (texture detail stays visible)
//   40 RT_DEBUG_MAT_F0       specular F0 (max channel, linear) vs the physical range (Hoffman 2013/2015):
//        dark grey (0.12)          no specular (F0 = 0: grass, p0 cut-outs)
//        blue  (0.10, 0.30, 1.00)  below any real dielectric (< 0.02), brightness 30 % .. 100 % with F0 / 0.02
//        green (0.10, 0.85, 0.20)  dielectric 0.02 .. 0.08 (terrain and trees: 0.04)
//        yellow (1.00, 0.80, 0.00) between dielectric and metal (0.08 .. 0.5): no common real material
//        red   (1.00, 0.15, 0.10)  metal (>= 0.5)
//   41 RT_DEBUG_MAT_SMOOTH   smoothness (GB1.a) class, the bins of a measured smoothness histogram (p5 0.07, p50 0.43, p95 0.75):
//        dark grey (0.12)          no specular (F0 = 0: the smoothness is unused)
//        dark blue (0.10, 0.15, 0.60)  0.0 .. 0.2   very rough
//        cyan      (0.10, 0.70, 0.90)  0.2 .. 0.4
//        green     (0.20, 0.85, 0.20)  0.4 .. 0.6
//        yellow    (1.00, 0.85, 0.10)  0.6 .. 0.8
//        orange    (1.00, 0.40, 0.05)  0.8 .. < 1.0  glossy
//        magenta   (1.00, 0.20, 1.00)  exactly 1.0 (255): clamped mirror (`_Specularness` > 1 saturates the UNORM store)
//   42 RT_DEBUG_MAT_CLASS    material class (RtMatClassOf below; G-buffer signatures, first match wins):
//        red        (1.00, 0.15, 0.15)  hands / first person (stencil t26 >= 0.75)
//        orange     (1.00, 0.50, 0.00)  character (stencil t26 0.25 .. 0.75)
//        light green(0.50, 1.00, 0.25)  grass (GPUI): GB1 = (0,0,0,0) and GB0.a = 0
//        dark green (0.05, 0.40, 0.10)  tree (SpeedTreeEFT leaves / bark): GB1.rgb = 56/255 grey, GB1.a = 0, GB0.a = 0
//        brown      (0.55, 0.35, 0.15)  terrain (MicroSplat): GB1.rgb = 56/255 grey, GB1.a > 0 (GB0.a = real AO, any value:
//                                       open flat ground stores 1, so the "GB0.a < 1" part of the signature is not required)
//        blue       (0.15, 0.45, 1.00)  water: puddle decal or wet film (GB1.a >= 0.85, normal within 14 deg of up,
//                                       stored F0 30..90 /255 = 0.12..0.35, around water's 0.02 linear)
//        dark grey  (0.35, 0.35, 0.40)  p0 cut-out, diffuse only (fences, grates): GB1.rgb = 0 and GB0.a = 1
//        light grey (0.80, 0.80, 0.78)  p0 prop / building (GB0.a = 1, any other GB1)
//        magenta    (0.90, 0.20, 0.85)  no signature: a G-buffer edit broke it (blended deferred decals, the Wet or Snow
//                                       pass raising GB0.a off terrain, rain on foliage) or an unknown family. Albedo-only
//                                       decals (blood, oil: "Ultra Deferred Decal Of God 3000") keep the base surface's
//                                       GB0.a / GB1 and cannot be told apart from it
//        + glass:   50 % cyan (0, 1, 1) over the class colour where a glass instance (RT_MASK_GLASS) lies between the camera
//                   and the surface (forward glass is not in the G-buffer; needs glass in the ray-traced scene)
#ifndef TOASTRT_MATVIEW_HLSLI
#define TOASTRT_MATVIEW_HLSLI
#include "Rays.hlsli"

// Debug view numbers; C# RtConfig.DebugViewNames 39..42.
#define RT_DEBUG_MAT_ALBEDO  39u
#define RT_DEBUG_MAT_F0      40u
#define RT_DEBUG_MAT_SMOOTH  41u
#define RT_DEBUG_MAT_CLASS   42u

// Material classes (RtMatClassOf). Reusable by other features (foliage transmission, F0 floor) so the view shows their exact rule.
#define RT_MATC_SKY        0u
#define RT_MATC_PROP       1u
#define RT_MATC_CUTOUT     2u
#define RT_MATC_TERRAIN    3u
#define RT_MATC_TREE       4u
#define RT_MATC_GRASS      5u
#define RT_MATC_WATER      6u
#define RT_MATC_OTHER      7u
#define RT_MATC_CHARACTER  8u
#define RT_MATC_HANDS      9u

static const float  kMatDarkLin    = 0.012983;   // sRGB 30/255 decoded
static const float  kMatBrightLin  = 0.871367;   // sRGB 240/255 decoded
static const float  kMatSatMax     = 0.80;
static const float  kMatF0Lo       = 0.02, kMatF0Hi = 0.08, kMatF0Metal = 0.5;
static const float  kMatOne        = 254.5 / 255.0; // UNORM alpha "1" (exact 255)
static const float  kMatCodeTol    = 0.75;          // stored-code tolerance of the 56/255 test (sRGB decode + our encode)
static const float3 kMatLum        = float3(0.2126, 0.7152, 0.0722);
static const float  kMatNoSpec     = 0.12;

float RtMatMax3(float3 v) { return max(v.r, max(v.g, v.b)); }
float RtMatMin3(float3 v) { return min(v.r, min(v.g, v.b)); }

// Surface orientation shade 0.65 .. 1 (fixed key direction), for the flat-colour views.
float RtMatShade(float3 gb2)
{
    float3 n = gb2 * 2.0 - 1.0;
    const float l2 = dot(n, n);
    n = l2 > 1.0e-6 ? n * rsqrt(l2) : float3(0.0, 1.0, 0.0);
    return 0.65 + 0.35 * saturate(dot(n, float3(0.3487, 0.7970, 0.4483)));   // normalize(0.35, 0.8, 0.45)
}

// Class of a pixel from its G-buffer values as the composite reads them (gb0 / gb1: sRGB views; gb2: normal * 0.5 + 0.5) and
// the stencil value (t26: 0 none, 0.5 character, 1 hands). Sky is the caller's test (RT_MATC_SKY is never returned here).
uint RtMatClassOf(float4 gb0, float4 gb1, float3 gb2, float stencil)
{
    if (stencil >= 0.75) return RT_MATC_HANDS;
    if (stencil >= 0.25) return RT_MATC_CHARACTER;
    const float  a0   = saturate(gb0.a), sm = saturate(gb1.a);
    const bool   f0z  = RtMatMax3(saturate(gb1.rgb)) <= 0.0;                  // sRGB decode of 0 is exactly 0
    const float3 code = RtLinearToSrgb(saturate(gb1.rgb)) * 255.0;            // the stored F0 bytes
    const bool   c56  = all(abs(code - 56.0) <= kMatCodeTol);                 // Unity's gamma dielectric 0.2209 in UNORM
    if (f0z && sm <= 0.0 && a0 <= 0.0) return RT_MATC_GRASS;
    if (c56 && sm <= 0.0 && a0 <= 0.0) return RT_MATC_TREE;
    if (c56 && sm > 0.0)               return RT_MATC_TERRAIN;
    const float ny = gb2.y * 2.0 - 1.0;
    const float cm = RtMatMax3(code);
    if (sm >= 0.85 && ny >= 0.97 && cm >= 30.0 && cm <= 90.0) return RT_MATC_WATER;
    if (a0 >= kMatOne) return f0z ? RT_MATC_CUTOUT : RT_MATC_PROP;
    return RT_MATC_OTHER;
}

bool RtIsFoliageClass(uint c) { return c == RT_MATC_TREE || c == RT_MATC_GRASS; }   // DENOISE 1.5.1 (trace_sun.hlsl)

float3 RtMatClassColour(uint c)
{
    switch (c)
    {
    case RT_MATC_HANDS:     return float3(1.00, 0.15, 0.15);
    case RT_MATC_CHARACTER: return float3(1.00, 0.50, 0.00);
    case RT_MATC_GRASS:     return float3(0.50, 1.00, 0.25);
    case RT_MATC_TREE:      return float3(0.05, 0.40, 0.10);
    case RT_MATC_TERRAIN:   return float3(0.55, 0.35, 0.15);
    case RT_MATC_WATER:     return float3(0.15, 0.45, 1.00);
    case RT_MATC_CUTOUT:    return float3(0.35, 0.35, 0.40);
    case RT_MATC_PROP:      return float3(0.80, 0.80, 0.78);
    case RT_MATC_OTHER:     return float3(0.90, 0.20, 0.85);
    default:                return 0.0;
    }
}

float3 RtMatAlbedoView(float4 gb0)
{
    const float3 lin = saturate(gb0.rgb);
    const float  L   = dot(lin, kMatLum);
    if (L < kMatDarkLin)              return float3(0.10, 0.30, 1.00);
    if (RtMatMax3(lin) > kMatBrightLin) return float3(1.00, 0.10, 0.10);
    const float3 s  = RtLinearToSrgb(lin);
    const float  mx = RtMatMax3(s);
    if (mx > 0.0 && (mx - RtMatMin3(s)) / mx > kMatSatMax) return float3(1.00, 0.85, 0.00);
    return 0.8 * RtLinearToSrgb(L.xxx);
}

float3 RtMatF0View(float4 gb1)
{
    const float f = RtMatMax3(saturate(gb1.rgb));
    if (f <= 0.0)          return kMatNoSpec.xxx;
    if (f < kMatF0Lo)      return float3(0.10, 0.30, 1.00) * (0.3 + 0.7 * f / kMatF0Lo);
    if (f <= kMatF0Hi)     return float3(0.10, 0.85, 0.20);
    if (f < kMatF0Metal)   return float3(1.00, 0.80, 0.00);
    return float3(1.00, 0.15, 0.10);
}

float3 RtMatSmoothView(float4 gb1)
{
    if (RtMatMax3(saturate(gb1.rgb)) <= 0.0) return kMatNoSpec.xxx;
    const float s = saturate(gb1.a);
    if (s >= kMatOne) return float3(1.00, 0.20, 1.00);
    const uint b = min((uint)(s * 5.0), 4u);
    return b == 0u ? float3(0.10, 0.15, 0.60) : b == 1u ? float3(0.10, 0.70, 0.90) : b == 2u ? float3(0.20, 0.85, 0.20)
         : b == 3u ? float3(1.00, 0.85, 0.10) : float3(1.00, 0.40, 0.05);
}

// Is there a glass instance between the camera and the pixel's surface? One camera ray (debug view 42 only).
bool RtMatGlassInFront(uint2 px, float deviceDepth)
{
    const float3 P   = RtWorldPos(RtViewPos(px, deviceDepth));
    const float3 toP = P - gCameraPos.xyz;
    const float  d   = length(toP);
    if (!(d > 0.1)) return false;
    RayDesc ray;
    ray.Origin    = gCameraPos.xyz;
    ray.Direction = toP / d;
    ray.TMin      = 0.0;
    ray.TMax      = d - max(0.02, 0.002 * d);   // stop short of the surface itself
    return RtTraceGlassOnly(ray);
}

// The colour of debug views 39-42 (frame display values, rgb). view must be one of RT_DEBUG_MAT_*.
float3 RtDebugMatView(uint2 px, uint view, bool sky)
{
    if (sky) return 0.0;
    const float4 gb0 = InGBuffer0[px], gb1 = InGBuffer1[px];
    const float3 gb2 = InGBuffer2[px].xyz;
    if (view == RT_DEBUG_MAT_ALBEDO) return RtMatAlbedoView(gb0);
    if (view == RT_DEBUG_MAT_F0)     return RtMatF0View(gb1) * RtMatShade(gb2);
    if (view == RT_DEBUG_MAT_SMOOTH) return RtMatSmoothView(gb1) * RtMatShade(gb2);
    float3 c = RtMatClassColour(RtMatClassOf(gb0, gb1, gb2, StencilMask[px])) * RtMatShade(gb2);   // t26 as view 37 (0 = not written)
    if (RtMatGlassInFront(px, InDepth[px])) c = lerp(c, float3(0.0, 1.0, 1.0), 0.5);
    return c;
}

#endif // TOASTRT_MATVIEW_HLSLI
