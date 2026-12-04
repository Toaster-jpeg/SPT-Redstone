// camera.hlsl - 1.5: the camera stage (native/Camera.cpp) on Unity's D3D11 device, in the Prism slot.
// Shader model 5 (DXBC via vkd3d-compiler build step: one blob per "// @d3d11 PROFILE ENTRY" line, blob name =
// entry name). Stages: exposure, bloom, white balance, vignette, tone curve, dither; the exact formulas are written out in
// ToastRT.h and repeated where they are used.
//
// Units. The game's frame is gamma space: a buffer value v is decoded to linear light L = max(v, 0)^2.2. The
// exposure ev (log2) multiplies L; "buffer-linear" X = L * 2^ev is what the curves read. Display code c (what the 8-bit
// target stores; the display applies its own gamma) and display luminance Y = c^2.2.
//
// Order per frame (one plug-in event, Camera.cpp records the dispatches):
//   CamHist   1/4-res samples -> 64-bin log2 histogram (counts + in-bin offsets, centre weighted)       -> gHist
//   CamAdapt  one group: log mean between two percentiles, target, frame-rate independent adaptation  -> gState
//   CamDown0  full res -> level 1 (1/2): 4x4 [1 3 3 1]^2 / 64 of decoded texels (energy preserving)
//   CamDown   level i -> i+1: the same kernel as 4 bilinear taps
//   CamUp     u_i = a_i d_i + (1 - a_i) tent3x3(u_i+1): the glow = sum_i w_i blur_i, sum w_i = 1
//   CamFinal  decode, glow lerp, exposure, white balance, vignette, saturation, hue-preserving curve, path to white,
//             encode, game LUT, dither -> 8-bit destination (compute; CamVS + CamPS draw the same into an RTV)
//             The curve's norm is luminance in the toe and max(R, G, B) from the mid-tones up (toe norm, cGame2.yz):
//             with max(R, G, B) alone a dark saturated pixel (sunset light, R/G = 5) came out ~0.75x the luminance of the
//             game's per-channel curve (0.84 / 0.89); with luminance there it keeps the grey curve's luminance. Hue is
//             kept either way (RGB scaled by one factor); display luminance stays monotone in exposure.
//   CamFinalE CamFinal + per-group sums of the linear luminance before / after the glow (energy check)
//
// @d3d11 cs_5_0 CamHist
// @d3d11 cs_5_0 CamAdapt
// @d3d11 cs_5_0 CamDown0
// @d3d11 cs_5_0 CamDown
// @d3d11 cs_5_0 CamUp
// @d3d11 cs_5_0 CamFinal
// @d3d11 cs_5_0 CamFinalE
// @d3d11 vs_5_0 CamVS
// @d3d11 ps_5_0 CamPS

#define CAM_BINS        64
#define CAM_LOG_MIN     (-18.0)     // log2 linear luminance of bin 0's lower edge
#define CAM_BIN_STOPS   0.375       // 64 bins x 0.375 = 24 stops: [-18, +6)
#define CAM_FRAC_Q      255.0       // in-bin offset quantisation (sum of weight x offset fits 32 bits at 1/4 of 3440x1440)
#define CAM_W_Q         16.0        // centre weight quantisation
#define CAM_L_MAX       60000.0     // linear clamp of a texel entering the glow (half-float range; fireflies)

#define CAMF_FIXED_EV   0x01u       // = RT_CAM_FIXED_EV
#define CAMF_HOLD       0x02u       // = RT_CAM_HOLD
#define CAMF_RESET      0x04u       // = RT_CAM_RESET
#define CAMF_GLOW       0x100u      // internal: the glow pyramid was built this frame
#define CAMF_LUT        0x200u      // internal: a game LUT is bound (t3)
#define CAMF_LUT_SRGB   0x400u      // internal: the LUT view decodes sRGB (re-encode the sample)

cbuffer CamCB : register(b0)
{
    int4   cSize;      // x, y = region width, height; z, w = region origin in the textures
    uint4  cFlags;     // x = flags (RT_CAM_* | CAMF_*), y = colour (0 neutral, 1 game), z = frame index, w = histogram grid width
    float4 cExpo;      // x = log2(targetLin x calib), y = evMin, z = evMax, w = dt (s)
    float4 cExpo2;     // x = tauBright, y = tauDark, z = pctLo, w = pctHi
    float4 cExpo3;     // x = centre sigma (frame heights), y = centre floor, z = evFixed, w = number of neutral points
    float4 cGlow;      // x = k, y = 1 / level-1 width, z = 1 / level-1 height, w = log2(targetLin) (the neutral curve's 0 stops)
    float4 cWb0;       // white balance rows (linear RGB)
    float4 cWb1;
    float4 cWb2;
    float4 cTone;      // x = saturation, y = path-to-white start, z = LUT amount, w = dither amplitude (code units)
    float4 cGame;      // the game's Filmic: A, B, C, toe (secondaryToneValues.x)
    float4 cGame2;     // x = D (secondaryToneValues.y); y, z = toe norm: stops of luminance from targetLin, luminance <= y .. max >= z (z <= y = off)
    float4 cVig;       // x = tan(half fov x), y = tan(half fov y), z = power (0 = off)
    float4 cNeutral[12];  // neutral curve: (stops from the key, log2 display luminance, tangent, 0)
};
cbuffer LvlCB : register(b1)
{
    int4   lSize;      // x, y = source level size; z, w = destination level size
    float4 lParam;     // x = a (share of the fine level in CamUp), y = 1 / source width, z = 1 / source height
};

Texture2D<float4>            gSrc     : register(t0);   // the game's HDR frame (gamma-encoded radiance)
StructuredBuffer<float4>     gStateR  : register(t1);   // exposure state (read in the final pass)
Texture2D<float4>            gGlowR   : register(t2);   // level-1 glow (final pass) / fine down level (CamUp)
Texture2D<float4>            gLut     : register(t3);   // the game's LUT strip
Texture2D<float>             gNoise   : register(t4);   // 64x64 blue noise
Texture2D<float4>            gLvlR    : register(t5);   // source level (CamDown) / coarse up level (CamUp)
SamplerState                 gLinClamp: register(s0);

RWStructuredBuffer<uint>     gHist    : register(u0);   // [0, 64) weights, [64, 128) weight x in-bin offset
RWStructuredBuffer<float4>   gState   : register(u1);   // [0] = (ev, key log2, target ev, valid), [1] = (pLo, pHi, weight, frames)
RWTexture2D<float4>          gLvlW    : register(u2);   // destination level
RWTexture2D<unorm float4>    gDst     : register(u3);   // the game's LDR destination (compute path)
RWStructuredBuffer<float2>   gEnergy  : register(u4);   // CamFinalE: per group (sum L in, sum L after the glow)

static const float3 kLum = float3(0.2126, 0.7152, 0.0722);   // Rec. 709 luminance of linear RGB

float3 Decode(float3 v) { return pow(max(v, 0.0), 2.2); }     // pow(0, 2.2) = 0 (exp2(-inf))
float3 SafeDecode(float4 v)
{
    float3 l = Decode(v.rgb);
    return (any(l != l) || any(l > 3.0e38)) ? (float3)0.0 : l;   // NaN / inf texels contribute nothing
}

// ---------------------------------------------------------------------------------------------------------------------
// Exposure: histogram
// ---------------------------------------------------------------------------------------------------------------------
groupshared uint gsW[CAM_BINS];
groupshared uint gsF[CAM_BINS];

float CentreWeight(int2 q)   // q = pixel inside the region
{
    float2 d = (float2(q) + 0.5 - 0.5 * float2(cSize.xy)) / (float)cSize.y;   // frame heights from the centre
    float s = cExpo3.x;
    float w = s > 0.0 ? exp(-dot(d, d) / (2.0 * s * s)) : 1.0;
    return cExpo3.y + (1.0 - cExpo3.y) * w;
}

[numthreads(16, 16, 1)]
void CamHist(uint3 id : SV_DispatchThreadID, uint gi : SV_GroupIndex)
{
    if (gi < CAM_BINS) { gsW[gi] = 0u; gsF[gi] = 0u; }
    GroupMemoryBarrierWithGroupSync();
    int2 q = int2(id.xy) * 4 + 1;                           // one texel per 4x4 block
    if (q.x < cSize.x && q.y < cSize.y) {
        float L = dot(SafeDecode(gSrc.Load(int3(q + cSize.zw, 0))), kLum);
        float lg = L > 0.0 ? log2(L) : CAM_LOG_MIN;
        float b = clamp((lg - CAM_LOG_MIN) / CAM_BIN_STOPS, 0.0, CAM_BINS - 0.0001);
        uint bin = (uint)b;
        uint w = (uint)(CentreWeight(q) * CAM_W_Q + 0.5);
        uint f = (uint)((b - (float)bin) * CAM_FRAC_Q + 0.5);
        InterlockedAdd(gsW[bin], w);
        InterlockedAdd(gsF[bin], w * f);
    }
    GroupMemoryBarrierWithGroupSync();
    if (gi < CAM_BINS) {
        if (gsW[gi] != 0u) {
            InterlockedAdd(gHist[gi], gsW[gi]);
            InterlockedAdd(gHist[CAM_BINS + gi], gsF[gi]);
        }
    }
}

// ---------------------------------------------------------------------------------------------------------------------
// Exposure: metering + adaptation (one group of 64)
//   key = weighted mean of log2 L over the weight between the pLo and pHi quantiles (each bin at its own mean offset)
//   target = clamp(log2(targetLin x calib) - key, evMin, evMax)
//   ev = target + (ev - target) exp(-dt / tau), tau = tauBright when the exposure goes down, tauDark when it goes up;
//   then ev is clamped to [evMin, evMax] (the limits hold exactly: never more than the boost over the game's cap)
// ---------------------------------------------------------------------------------------------------------------------
groupshared float gsBw[CAM_BINS];
groupshared float gsBm[CAM_BINS];

[numthreads(64, 1, 1)]
void CamAdapt(uint gi : SV_GroupIndex)
{
    uint w = gHist[gi], f = gHist[CAM_BINS + gi];
    gsBw[gi] = (float)w;
    gsBm[gi] = CAM_LOG_MIN + CAM_BIN_STOPS * ((float)gi + (w != 0u ? ((float)f / (float)w) / CAM_FRAC_Q : 0.5));
    GroupMemoryBarrierWithGroupSync();
    gHist[gi] = 0u;                     // cleared for the next frame
    gHist[CAM_BINS + gi] = 0u;
    if (gi != 0u) return;

    float total = 0.0;
    [loop] for (uint i = 0; i < CAM_BINS; ++i) total += gsBw[i];
    float4 s0 = gState[0];
    float4 s1 = gState[1];
    float key = s0.y, pLo = s1.x, pHi = s1.y;
    if (total > 0.0) {
        float lo = cExpo2.z * total, hi = cExpo2.w * total;
        float cum = 0.0, acc = 0.0, accW = 0.0;
        bool gotLo = false, gotHi = false;
        [loop] for (uint j = 0; j < CAM_BINS; ++j) {
            float c = gsBw[j];
            if (c <= 0.0) continue;
            float a = max(cum, lo), b = min(cum + c, hi);
            if (b > a) { acc += (b - a) * gsBm[j]; accW += b - a; }
            float binLo = CAM_LOG_MIN + CAM_BIN_STOPS * (float)j;
            if (!gotLo && cum + c >= lo) { pLo = binLo + CAM_BIN_STOPS * saturate((lo - cum) / c); gotLo = true; }
            if (!gotHi && cum + c >= hi) { pHi = binLo + CAM_BIN_STOPS * saturate((hi - cum) / c); gotHi = true; }
            cum += c;
        }
        key = accW > 0.0 ? acc / accW : gsBm[0];
    }
    float target = clamp(cExpo.x - key, cExpo.y, cExpo.z);
    float ev = s0.x;
    uint fl = cFlags.x;
    if (s0.w < 0.5 || (fl & CAMF_RESET) != 0u) ev = target;
    if ((fl & CAMF_FIXED_EV) != 0u) ev = cExpo3.z;
    else if ((fl & CAMF_HOLD) == 0u && s0.w >= 0.5 && (fl & CAMF_RESET) == 0u) {
        float tau = target < ev ? cExpo2.x : cExpo2.y;
        float dt = max(cExpo.w, 0.0);
        ev = target + (ev - target) * exp(-dt / max(tau, 1e-4));
    }
    if ((fl & CAMF_FIXED_EV) == 0u) ev = clamp(ev, cExpo.y, cExpo.z);
    gState[0] = float4(ev, key, target, 1.0);
    gState[1] = float4(pLo, pHi, total, s1.w + 1.0);
}

// ---------------------------------------------------------------------------------------------------------------------
// Bloom: pyramid
// ---------------------------------------------------------------------------------------------------------------------
float3 LoadLin(int2 q)   // decoded texel of the region, clamped to its edge
{
    q = clamp(q, int2(0, 0), cSize.xy - 1);
    return min(SafeDecode(gSrc.Load(int3(q + cSize.zw, 0))), CAM_L_MAX);
}

[numthreads(8, 8, 1)]
void CamDown0(uint3 id : SV_DispatchThreadID)
{
    if ((int)id.x >= lSize.z || (int)id.y >= lSize.w) return;
    static const float k[4] = { 1.0, 3.0, 3.0, 1.0 };
    int2 b = int2(id.xy) * 2 - 1;
    float3 s = 0.0;
    [unroll] for (int y = 0; y < 4; ++y)
        [unroll] for (int x = 0; x < 4; ++x)
            s += (k[x] * k[y]) * LoadLin(b + int2(x, y));
    gLvlW[id.xy] = float4(s * (1.0 / 64.0), 1.0);
}

[numthreads(8, 8, 1)]
void CamDown(uint3 id : SV_DispatchThreadID)
{
    if ((int)id.x >= lSize.z || (int)id.y >= lSize.w) return;
    // [1 3 3 1] / 8 over source texels 2x-1 .. 2x+2 = two bilinear taps at 2x + 0.25 and 2x + 1.75 (texel-edge units)
    float2 t0 = (float2(id.xy) * 2.0 + 0.25) * lParam.yz, t1 = (float2(id.xy) * 2.0 + 1.75) * lParam.yz;
    float3 s = gLvlR.SampleLevel(gLinClamp, float2(t0.x, t0.y), 0).rgb + gLvlR.SampleLevel(gLinClamp, float2(t1.x, t0.y), 0).rgb
             + gLvlR.SampleLevel(gLinClamp, float2(t0.x, t1.y), 0).rgb + gLvlR.SampleLevel(gLinClamp, float2(t1.x, t1.y), 0).rgb;
    gLvlW[id.xy] = float4(s * 0.25, 1.0);
}

[numthreads(8, 8, 1)]
void CamUp(uint3 id : SV_DispatchThreadID)
{
    if ((int)id.x >= lSize.z || (int)id.y >= lSize.w) return;
    float2 uv = (float2(id.xy) + 0.5) / float2(lSize.zw);    // fine texel centre
    float2 d = lParam.yz;                                     // one coarse texel
    float3 t = 4.0 * gLvlR.SampleLevel(gLinClamp, uv, 0).rgb;
    t += 2.0 * (gLvlR.SampleLevel(gLinClamp, uv + float2(d.x, 0), 0).rgb + gLvlR.SampleLevel(gLinClamp, uv - float2(d.x, 0), 0).rgb
              + gLvlR.SampleLevel(gLinClamp, uv + float2(0, d.y), 0).rgb + gLvlR.SampleLevel(gLinClamp, uv - float2(0, d.y), 0).rgb);
    t += gLvlR.SampleLevel(gLinClamp, uv + d, 0).rgb + gLvlR.SampleLevel(gLinClamp, uv - d, 0).rgb
       + gLvlR.SampleLevel(gLinClamp, uv + float2(d.x, -d.y), 0).rgb + gLvlR.SampleLevel(gLinClamp, uv + float2(-d.x, d.y), 0).rgb;
    float3 fine = gGlowR[id.xy].rgb;   // uint index: vkd3d 2.1 reused the utof of id.xy above as the integer ld address for Load(int3(id.xy, 0))
    gLvlW[id.xy] = float4(lParam.x * fine + (1.0 - lParam.x) * (t * (1.0 / 16.0)), 1.0);
}

// ---------------------------------------------------------------------------------------------------------------------
// Tone curves
// ---------------------------------------------------------------------------------------------------------------------
// The game's Filmic (Prism pass 0, PRISM_FILMIC_TONEMAP): y' = max(y - toe, 0); code = (y'(A y' + B) / (y'(A y' + C) + D))^2
float GameCode(float y)
{
    float x = max(y - cGame.w, 0.0);
    float v = x * (cGame.x * x + cGame.y) / (x * (cGame.x * x + cGame.z) + cGame2.x);
    return v * v;
}

// Neutral: monotone cubic Hermite in (stops from the key, log2 display luminance); linear below the first point, flat after
// the last. Points and tangents come from Camera.cpp (Fritsch-Butland tangents, last tangent 0).
float NeutralLog2Y(float u)
{
    int n = (int)cExpo3.w;
    float4 p0 = cNeutral[0];
    if (u <= p0.x) return p0.y + p0.z * (u - p0.x);
    float4 pl = cNeutral[11];
    [unroll] for (int k = 11; k > 0; --k) if (k == n - 1) pl = cNeutral[k];
    if (u >= pl.x) return pl.y;
    float4 a = p0, b = cNeutral[1];
    [unroll] for (int i = 1; i < 11; ++i)
        if (i < n - 1 && u >= cNeutral[i].x) { a = cNeutral[i]; b = cNeutral[i + 1]; }
    float h = b.x - a.x, t = (u - a.x) / h, t2 = t * t, t3 = t2 * t;
    return (2.0 * t3 - 3.0 * t2 + 1.0) * a.y + (t3 - 2.0 * t2 + t) * h * a.z + (-2.0 * t3 + 3.0 * t2) * b.y + (t3 - t2) * h * b.z;
}

float3 SrgbEncode(float3 x) { return lerp(1.055 * pow(max(x, 0.0), 1.0 / 2.4) - 0.055, x * 12.92, step(x, 0.0031308)); }

// The game's CC_LookupFilter pass 0 on a display code (64^3 LUT as 8x8 tiles of 64 x 64 in a 512 x 512 strip), including its
// own indexing: blue slice ceil / floor of b x 63, row / column of the tile, u = r x 63/512 + 0.5/512, v = -(...) with the
// texture's repeat wrap = 1 - (...) here with a clamp sampler.
float3 LutSample(float3 c)
{
    c = saturate(c);
    float bs = c.b * 63.0;
    float2 rg = c.rg * 0.123046875 + 0.0009765625;
    float sHi = ceil(bs), sLo = floor(bs);
    float rowH = floor(sHi * 0.125), colH = sHi - rowH * 8.0;
    float rowL = floor(sLo * 0.125), colL = sLo - rowL * 8.0;
    float3 hiS = gLut.SampleLevel(gLinClamp, float2(colH * 0.125 + rg.x, 1.0 - (rowH * 0.125 + rg.y)), 0).rgb;
    float3 loS = gLut.SampleLevel(gLinClamp, float2(colL * 0.125 + rg.x, 1.0 - (rowL * 0.125 + rg.y)), 0).rgb;
    if ((cFlags.x & CAMF_LUT_SRGB) != 0u) { hiS = SrgbEncode(hiS); loS = SrgbEncode(loS); }   // an sRGB view decoded the bytes: back to the stored values
    return loS + frac(bs) * (hiS - loS);
}

// Triangular dither in (-1, 1) from the blue-noise tile, advanced per frame by the golden ratio
float Dither(int2 p)
{
    float n = gNoise.Load(int3(p & 63, 0));
    n = frac(n + 0.61803398875 * (float)(cFlags.z & 1023u));
    float x = 2.0 * n - 1.0;
    return (x < 0.0 ? -1.0 : 1.0) * (1.0 - sqrt(1.0 - abs(x)));
}

// The whole per-pixel stage for pixel q of the region. lin = linear before the glow, glow = after it (energy check).
float4 Final(int2 q, out float lin, out float glowed)
{
    float4 src = gSrc.Load(int3(q + cSize.zw, 0));
    float3 L = SafeDecode(src);
    lin = dot(L, kLum);
    uint fl = cFlags.x;
    if ((fl & CAMF_GLOW) != 0u) {
        float2 uv = (float2(q) + 0.5) / float2(cSize.xy);
        float3 G = gGlowR.SampleLevel(gLinClamp, uv, 0).rgb;
        L = lerp(min(L, CAM_L_MAX), G, cGlow.x);
    }
    glowed = dot(L, kLum);
    float3 X = L * exp2(gStateR[0].x);
    X = float3(dot(cWb0.xyz, X), dot(cWb1.xyz, X), dot(cWb2.xyz, X));
    if (cVig.z > 0.0) {
        float2 ndc = ((float2(q) + 0.5) / float2(cSize.xy)) * 2.0 - 1.0;
        float t = ndc.x * ndc.x * cVig.x * cVig.x + ndc.y * ndc.y * cVig.y * cVig.y;
        X *= pow(1.0 + t, -0.5 * cVig.z);                    // cos(field angle)^p
    }
    float Y = dot(X, kLum);
    X = max(Y + (X - Y) * cTone.x, 0.0);
    float n = max(X.r, max(X.g, X.b));
    if (cGame2.z > cGame2.y) {                                // toe norm: luminance in the toe, max(R, G, B) above
        float Yl = dot(X, kLum);
        n = lerp(Yl, n, smoothstep(cGame2.y, cGame2.z, log2(max(Yl, 1e-30)) - cGlow.w));
    }
    float3 code = 0.0;
    if (n > 0.0) {
        float Yn;
        if (cFlags.y == 1u) Yn = pow(GameCode(pow(n, 1.0 / 2.2)), 2.2);
        else Yn = exp2(NeutralLog2Y(log2(n) - cGlow.w));   // stops from the game's target (calib only moves the exposure)
        float3 o = X * (Yn / n);                              // hue kept: the norm takes the curve, RGB follow
        float t = saturate((Yn - cTone.y) / max(1.0 - cTone.y, 1e-4));
        o = lerp(o, Yn.xxx, t * t * (3.0 - 2.0 * t));         // path to white
        code = pow(saturate(o), 1.0 / 2.2);
    }
    if ((fl & CAMF_LUT) != 0u) code = lerp(code, LutSample(code), cTone.z);
    if (cTone.w > 0.0) code += Dither(q + cSize.zw) * cTone.w;
    return float4(saturate(code), saturate(src.a));
}

[numthreads(8, 8, 1)]
void CamFinal(uint3 id : SV_DispatchThreadID)
{
    if ((int)id.x >= cSize.x || (int)id.y >= cSize.y) return;
    float a, b;
    gDst[int2(id.xy) + cSize.zw] = Final(int2(id.xy), a, b);
}

groupshared float2 gsE[64];
[numthreads(8, 8, 1)]
void CamFinalE(uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint gi : SV_GroupIndex)
{
    float a = 0.0, b = 0.0;
    if ((int)id.x < cSize.x && (int)id.y < cSize.y) gDst[int2(id.xy) + cSize.zw] = Final(int2(id.xy), a, b);
    gsE[gi] = float2(a, b);
    GroupMemoryBarrierWithGroupSync();
    [unroll] for (uint s = 32u; s > 0u; s >>= 1) {
        if (gi < s) gsE[gi] += gsE[gi + s];
        GroupMemoryBarrierWithGroupSync();
    }
    if (gi == 0u) gEnergy[gid.y * ((uint)(cSize.x + 7) / 8u) + gid.x] = gsE[0];
}

// Draw path (a destination without random write): one triangle over the viewport = the region
float4 CamVS(uint vid : SV_VertexID) : SV_Position
{
    float2 uv = float2((vid << 1) & 2, vid & 2);
    return float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
}

float4 CamPS(float4 pos : SV_Position) : SV_Target0
{
    float a, b;
    return Final(int2(pos.xy) - cSize.zw, a, b);
}
