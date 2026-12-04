// Bindings.hlsli - shared definitions for every ToastRT compute kernel: the root signature, register bindings, the per-frame
// constant buffer, flag values, data encodings and common math helpers. Kernels include it and declare no globals of their own.
// Compiled by build/build.sh: dxc -T cs_6_6 -HV 2021 -O3, one kernel per "// @entry NAME" line in a shaders/*.hlsl file.
// Every kernel: [RootSignature(RT_ROOTSIG)] [numthreads(8, 8, 1)]. The native code creates the root signature from the RTS0
// part of TRT_SHADER_prepare_CSPrepare, so all kernels must carry the identical RT_ROOTSIG string.
// "RR" below is AMD FSR Ray Regeneration, the denoiser the noisy signals are written for.
//
// Kernels (file : entry, command list, dispatch size, purpose):
//   prepare.hlsl   : CSPrepare    list A   W x H          G-buffer + depth -> RR guides, our camera motion vectors
//   trace_sun.hlsl : CSTraceSun   list A   W x H          sun shadow ray -> hit distance (FP16_MAX = lit)
//   composite.hlsl : CSSunApply   list A   W x H          denoised sun visibility -> RT_SHARED_SUN_APPLY layout
//   trace_gi.hlsl  : CSTraceGi    list B   traceW x H     GI ray(s) -> demodulated radiance + hit distance, AO
//   composite.hlsl : CSComposite  list C   W x H          colour += GI strength x albedo x G(GI x AO); debug views
//   trace_refl.hlsl: CSTraceRefl* list B   W x H          reflection rays (GGX VNDF) -> radiance in the frame's space + hit distance
//   trace_direct.hlsl: CSTraceDirect* list B W x H       light-shadow rays of the game's own lights -> deficit (u14..u17)
//   direct_filter.hlsl: CSDirectFilter* list B W x H     the stochastic light-shadow tier's spatial filter (u18) -> deficit
//   area.hlsl      : CSTraceArea, CSAreaTemporal, CSAreaFilterA/B  list B  W x H  area-light shadows (u19..u22, t21)
//   area.hlsl      : CSAreaApply  list D   W x H          colour -= f x sum(w B) at RT_EVENT_AREA_APPLY
//   shafts.hlsl    : CSShaftMaps  list B   S x S x rows   light-space distance maps of the shaft rows (u24)
//   shafts.hlsl    : CSShaftMarch list B   W/2 x H/2      the game's volumetric in-scatter with those maps -> u23 (shared)
#ifndef TOASTRT_BINDINGS_HLSLI
#define TOASTRT_BINDINGS_HLSLI

#pragma pack_matrix(column_major)   // Unity Matrix4x4 memory = columns: mul(M, v) is Unity's M * v

// ---- root signature (root parameter order = rt::RootParam in native/RtInternal.h) ------------------------------
#define RT_ROOTSIG \
    "RootFlags(0)," \
    "CBV(b0)," \
    "RootConstants(num32BitConstants=4, b1)," \
    "SRV(t0, space=1)," \
    "DescriptorTable(SRV(t0, numDescriptors=29, space=0, flags=DESCRIPTORS_VOLATILE | DATA_VOLATILE))," /* t0..t28 (1.4: 24 -> 28; 1.5: 29, t28 SunMask) */ \
    "DescriptorTable(UAV(u0, numDescriptors=31, space=0, flags=DESCRIPTORS_VOLATILE | DATA_VOLATILE))," /* u0..u30 (1.4: 29 -> 31) */ \
    "DescriptorTable(SRV(t1, numDescriptors=4, space=1, flags=DESCRIPTORS_VOLATILE | DATA_VOLATILE))," \
    "StaticSampler(s0, filter=FILTER_MIN_MAG_MIP_POINT, addressU=TEXTURE_ADDRESS_CLAMP, addressV=TEXTURE_ADDRESS_CLAMP, addressW=TEXTURE_ADDRESS_CLAMP)," \
    "StaticSampler(s1, filter=FILTER_MIN_MAG_MIP_LINEAR, addressU=TEXTURE_ADDRESS_CLAMP, addressV=TEXTURE_ADDRESS_CLAMP, addressW=TEXTURE_ADDRESS_CLAMP)," \
    "StaticSampler(s2, filter=FILTER_MIN_MAG_MIP_LINEAR, addressU=TEXTURE_ADDRESS_WRAP, addressV=TEXTURE_ADDRESS_WRAP, addressW=TEXTURE_ADDRESS_WRAP)" /* 1.4: t25 cloud cookie */

// ---- b0: per-frame constants = RtFrameConstants (include/ToastRT.h), 880 bytes, filled entirely by C# ----------------
cbuffer RtFrame : register(b0)
{
    float4x4 gWorldToView;        //   0
    float4x4 gViewToWorld;        //  64
    float4x4 gViewToClip;         // 128 unjittered GPU projection (reversed-Z, Unity render-to-texture flip)
    float4x4 gClipToViewJit;      // 192 inverse of the jittered GPU projection the depth was rendered with
    float4x4 gWorldToClip;        // 256 unjittered
    float4x4 gPrevWorldToClip;    // 320 unjittered, last frame
    float4x4 gPrevWorldToView;    // 384
    float4   gCameraPos;          // 448 xyz
    float4   gCameraDelta;        // 464 xyz = prev - cur
    float4   gSunDir;             // 480 xyz surface -> light (unit), w = angular radius (rad)
    float4   gSunColor;           // 496 rgb linear colour x intensity (gamma project: (color x intensity).linear), w = 1 if lit
    float4   gSH[7];              // 512 EFT _SHAr _SHAg _SHAb _SHBr _SHBg _SHBb _SHC (linear: the game gamma-encodes SH9 after)
    uint4    gSize;               // 624 x W, y H, z trace width, w frameIndex
    uint4    gMode;               // 640 x RT_CF_*, y RT_DEBUG_*, z checkerboard origin, w seed
    uint4    gKnobs;              // 656 x GI rays/pixel 1..4, y AO rays (0 = from GI ray), z RT_SUNAPPLY_*, w: bits 8..11 GI bounces (trace_gi RtGiBounces), 0..7 RR debug viewport (native)
    float4   gJitter;             // 672 xy RR NDC jitter, zw jitterPixelSpace
    float4   gTrace;              // 688 x GI max ray m, y sun max ray m, z normal bias m, w bias per m of view distance
    float4   gGi;                 // 704 x GI strength, y AO radius m, z AO strength, w sky (miss) scale
    float4   gGi2;                // 720 x sky-at-hit scale, y GI max view distance m, z max radiance, w fade width m
    float4   gSun;                // 736 x sun-at-hit scale, y sun shadow strength, z ray tMin m, w use GBuffer0.a occlusion (0/1)
    uint4    gLights;             // 752 x count, y samples/hit, z base row (slot*RT_MAX_LIGHTS), w bits 0..7 debug view 13 mode,
                                  //     bits 8..27 the stochastic light-shadow tier (Lights.hlsli RtDirectMany*)
    float4   gLamp;               // 768 x strength, y shadow end bias m, z max radiance/sample, w indoor strength
    uint4    gMasks;              // 784 x sun(+sun-at-hit), y GI, z AO, w lamp; x == 0 -> RT_INSTANCE_MASK for all
    uint4    gRay;                // 800 x RT_RF_*, y glass word (RT_GLASS_*, 0 = glass ignored), z foliage tests, w GI leaf range
    float4   gFoliage;            // 816 x opacity scale, y min, z max, w leaf distance m (0 = no limit)
    float4   gDyn;                // 832 x first-person motion depth m
    uint4    gReserved0;          // 848 x game match blur exp (asuint); y hint rows after the lights, z bits 0..7 hint mode, 16..31 area records (AreaLights.hlsli), w direct-shadow rows after the hints
    float4   gReserved1;          // 864 game match: x strength, y darkest, z brightest, w tint (composite.hlsl)
    // ---- reflection block: not part of RtFrameConstants. native/Reflect.cpp copies RtReflParams.refl / game / knobs of
    //      the slot here (zero when the slot has no reflection record; RT_CF_REFL is then cleared too)
    float4   gRefl;               // 880 x strength, y roughness cut-off (perceptual), z fade width (perceptual), w max ray m
    float4   gRefl2;              // 896 x the game's _ReflectionIntensity (subtracted), y ours, z _ReflectionBottomShade, w max view distance m
    uint4    gReflK;              // 912 x rays 1..4, y cube mip of missed rays (always 0 since 1.2.0), z cube mip count, w cube face size N
    float4   gSpecOcc;            // 928 specular occlusion (Refl.hlsli RtSpecOcc): x strength 0..1 (0 = off), y open ratio;
                                  //     RAIN: z ripple detail strength 0..1 (Refl.hlsli RtReflRipple),
                                  //     w 1 = reflection rays below roughness 0.15 skip RT_MASK_CHARACTER (trace_refl.hlsl)
    // ---- 1.4 frame extension block (ToastRT.h RtFrameExt, export 52 RtSubmitFrameExt, feature "frame-ext"):
    //      native copies the slot's RtFrameExt to 944..1007; all zero without a block (= every 1.4 feature off). View 1: the
    //      gCloud* rows and the CLOUD bits of gExtFlags.x only, everything else 0.
    float4   gCloud;              // 944 x cloud strength 0..1 (0 = off), y 1 / cookieSize (1/m), zw uv offset
    float4   gCloudU;             // 960 xyz the cookie's u row (world -> cookie space), w 0
    float4   gCloudV;             // 976 xyz the cookie's v row, w 0
    uint4    gExtFlags;           // 992 x RT_EXT_*, y asuint(spec strength 0..1), z 0, w 0
                                  //     1.5: with RT_EXT_REFL_FOG z = asuint(TOD GlobalDensity), w = f16 HeightFalloff (lo) | f16 ZeroLevel (hi)
    uint4    gSunPbr;             // 1008 (1.5; was reserved, 0): with RT_EXT_SUNPBR x = UNORM8 strengths sun | F0 floor << 8 |
                                  //     foliage k << 16 | rough specular << 24, yzw = asuint(the game's _LightColor rgb); else 0 (SunRelight.hlsli)
};                                // 1024 = kCbStride (880 without the reflection block, 944 without the 1.4 block)

// ---- b1: per-dispatch root constants (set by native; x = RT_PASS_*, y bit 0 = collect ray statistics (u10),
//      z = pass bits (the light-shadow kernels: RT_DPASS_*), w = reduced RR size for the composite) --------------------
cbuffer RtPass : register(b1) { uint4 gPass; };
#define RT_PASS_PREPARE    0
#define RT_PASS_TRACE_SUN  1
#define RT_PASS_SUN_APPLY  2
#define RT_PASS_TRACE_GI   3
#define RT_PASS_COMPOSITE  4
#define RT_PASS_TRACE_REFL 5
#define RT_PASS_TRACE_DIRECT  6
#define RT_PASS_DIRECT_FILTER 7
#define RT_PASS_AREA          8   // CSTraceArea, CSAreaTemporal, CSAreaFilterA/B (list B), CSAreaApply (list D)
#define RT_PASS_SHAFTS        9   // gPass.z = map size S (texels per light slot) for CSShaftMaps / CSShaftMarch
#define RT_PASS_SUNSHAFTS     10  // 1.3 sun shafts: CSSunMap, CSSunState, CSSunMarch (sunshafts.hlsl)
// pass id 11 was allocated to the dropped 1.3 GI bounce budget: reserved, unused.
#define RT_PASS_SKIN_MOTION   12  // 1.4: character motion from the skinned BLAS (skin_motion.hlsl; own PSO in Skin.cpp). 13+ free.
// gPass.y bit 1 (1.3 sun shafts, CSSunMarch): add to this frame's lamp shafts in u23 (else overwrite)
#define RT_PASS_Y_SUN_ADD     2u
// gPass.z of the light-shadow kernels: bit 0 = this frame's history half (0 = rows 0..H-1, 1 = rows H..2H-1), bit 1 = the
// other half holds last frame's history (the stochastic tier ran on the previous frame with the same resources, no reset)
#define RT_DPASS_PARITY    1u
#define RT_DPASS_HISTORY   2u
// bit 2 (CSTraceDirect* and CSCompositeDirect): this frame has glow rows (RT_LIGHTF_EMIT_ADD) in the exact block; the trace
// writes u27 EmitAdd and the composite adds it. Without it neither touches u27.
#define RT_DPASS_EMIT      4u

// ---- RT_CF_* (gMode.x), same values as include/ToastRT.h --------------------------------------------------------
#define RT_CF_CHECKERBOARD 0x01u
#define RT_CF_SUN          0x02u
#define RT_CF_GI           0x04u
#define RT_CF_NO_DENOISER  0x08u
#define RT_CF_SUN_AT_HIT   0x10u
#define RT_CF_MV_FLIP_Y    0x20u
#define RT_CF_DEPTH_SIGN   0x40u
#define RT_CF_SH_GAMMA     0x80u   // = RT_CF_GAMMA_FRAME (ABI name kept). C# sets it from QualitySettings.activeColorSpace
#define RT_CF_GAMMA_FRAME  0x80u   // The camera target is gamma space (EFT). The game's WriteScreenAmbient pass computes
                                   // diffuse = GB0.rgb (as stored) x LinearToGammaSpace(max(SH9(N), 0)): the SH is linear and the
                                   // game gamma-encodes the irradiance. Our GI stays linear up to the denoiser output; CSComposite
                                   // then writes stored albedo x RtLinearToGamma(GI x AO). Off (linear project): albedo x GI x AO.
#define RT_CF_LAMPS        0x0100u // lamp bounce at GI hits
#define RT_CF_LAMPS_ONLY   0x0200u // debug: GI keeps only the lamp term (sky, sun-at-hit = 0)
#define RT_CF_INDOOR       0x0400u // sky terms x (1 - gLamp.w x InIndoor.a)
#define RT_CF_MATCH_FRAME  0x0800u // frame-relative game-match bound (composite.hlsl RtMatchFrame; hideout / Hideout Siege rows)
#define RT_CF_FP_MOTION    0x1000u // first-person motion fix in CSPrepare
#define RT_CF_HUE_TOE      0x2000u // CSComposite's gamma curve keeps the hue in its toe (RtGammaHue); set by native
                                   // (default on), C# leaves it 0
#define RT_CF_REFL         0x8000u // reflection rays + the composite's reflection replacement (native clears it without data)
#define RT_CF_VIEW_SCOPE   0x00100000u // 1.3 scope view: set by native for view 1 (the optic camera) only
#define RT_SUNAPPLY_OFF      0u
#define RT_SUNAPPLY_MULTIPLY 1u
#define RT_SUNAPPLY_REPLACE  2u
#define RT_SUNAPPLY_SELECT   3u   // penumbra select: CSSunApplySelect; gKnobs.z bits 4..31 = RT_SUNSEL_* below
#define RT_SUNAPPLY_MODE_MASK 0xFu   // gKnobs.z bits 0..3 = mode; CSSunApply compares the whole word (mode 3 = MULTIPLY there)

// ---- RT_DEBUG_* (gMode.y): CSComposite replaces the colour with the view (rgb, a = 1) -----------------------------
#define RT_DEBUG_OFF          0u
#define RT_DEBUG_GI_ADDED     1u   // what the composite adds (strength x albedo x G(GI x AO), in the frame's space)
#define RT_DEBUG_GI_DENOISED  2u   // demodulated denoised GI (linear, game SH units: open sky = SH9(N))
#define RT_DEBUG_GI_NOISY     3u   // demodulated noisy GI (linear; checkerboard: nearest traced pixel)
#define RT_DEBUG_AO_DENOISED  4u
#define RT_DEBUG_AO_NOISY     5u
#define RT_DEBUG_SUN_DENOISED 6u   // visibility
#define RT_DEBUG_SUN_NOISY    7u   // hit distance: black = blocked at 0 m .. white = unblocked
#define RT_DEBUG_NORMALS      8u
#define RT_DEBUG_DEPTH        9u   // |linear depth| / gGi2.y
#define RT_DEBUG_MOTION       10u  // abs(mv) x 50, b = depth delta
#define RT_DEBUG_RR_VIEW      11u  // RR's own debug view (RT_FF_RR_DEBUG), copied from RrDebug
#define RT_DEBUG_ALBEDO       12u
#define RT_DEBUG_INDOOR       13u   // InIndoor.a (white = indoor)
#define RT_DEBUG_GI_LAMPS     14u   // shortcut = RT_DEBUG_GI_NOISY with RT_CF_LAMPS_ONLY forced by C# (lamp term only)
#define RT_DEBUG_REFL_ADDED   15u   // what the composite changes (ours - the game's reflection term), |delta| x 4 (red = removed)
#define RT_DEBUG_REFL_DENOISED 16u  // denoised reflected radiance (the frame's space)
#define RT_DEBUG_REFL_NOISY   17u   // noisy reflected radiance
// 18 = RT_DEBUG_DIRECT (Lights.hlsli): what the light-shadow pass takes out, x 4
#define RT_DEBUG_SPEC_OCC     19u   // specular occlusion factor on the game's reflection term (white = unchanged)
#define RT_DEBUG_DIRECT_MANY  20u   // the stochastic light-shadow tier's deficit (filtered f x sum(w B)) x 4
#define RT_DEBUG_DIRECT_FRAW  21u   // its raw shadow fraction f of this frame (grey)
#define RT_DEBUG_DIRECT_F     22u   // its filtered shadow fraction (grey)
#define RT_DEBUG_SHAFTS       23u   // the light-shaft texture (u23, half / quarter resolution, nearest) x 4
// 24 / 28 / 29: area-light shadows (AreaLights.hlsli RT_DEBUG_AREA_*), drawn by CSAreaApply at RT_EVENT_AREA_APPLY
// 25..27: reserved, unused. 1.3 (values = include/ToastRT.h):
#define RT_DEBUG_SUNSHAFTS    30u   // sun shafts only (u23 sun part x 8, half resolution, nearest)
#define RT_DEBUG_SUNSHAFT_VIS 31u   // shaft visibility fraction along the ray (grey)
#define RT_DEBUG_GLOW_ADDED   32u   // glow light added (x 4)
#define RT_DEBUG_EMISSION     33u   // emission seen by rays (L_e at the primary surface's material)
// 34: reserved, unused (dropped GI bounce budget). 1.4 (values = include/ToastRT.h):
#define RT_DEBUG_CLOUD        35u   // the cloud cookie at the primary surface
#define RT_DEBUG_HIT_SPEC     36u   // hit F0 / smoothness (Spec.hlsli RtDebugHitSpec; drawn by composite.hlsl)
#define RT_DEBUG_STENCIL      37u   // the stencil mask t26
#define RT_DEBUG_SKIN_MOTION  38u   // skin motion x 10 (SkinMotion.hlsli RtDebugSkinMotion; drawn by composite.hlsl).
// 1.5: 39-42 = MatView.hlsli RT_DEBUG_MAT_* (albedo / F0 range, smoothness class, material class). 43+ free.

// ---- RT_EXT_* (gExtFlags.x, 1.4 frame extension block; same values as include/ToastRT.h) --------------------------------
#define RT_EXT_CLOUD_SUN_AT_HIT   0x01u   // cloud cookie on the sun-at-hit term (HitShade.hlsli, trace_gi.hlsl)
#define RT_EXT_CLOUD_SHAFTS       0x02u   // cloud cookie on the sun-shaft march (SunShafts.hlsli)
#define RT_EXT_SPEC_TABLE         0x04u   // reflection hits add specular from the t24 table, strength asfloat(gExtFlags.y)
#define RT_EXT_STENCIL_FP_MOTION  0x08u   // CSPrepare takes the first-person "hands" pixels from t26 (else the gDyn.x depth rule)
#define RT_EXT_SKIN_MOTION        0x10u   // the skin motion pass (RT_PASS_SKIN_MOTION) writes u30; bits 5..31 free
#define RT_EXT_SUN_HISTORY_RESET  0x20u   // 1.4: native only (RR sun history reset this frame); no kernel reads it
bool RtExt(uint bit) { return (gExtFlags.x & bit) != 0u; }
#define RT_EXT_REFL_DFG           0x80u   // 1.5: our reflection weight = split-sum DFG + multiscatter, linear F0 (Refl.hlsli)
#define RT_EXT_REFL_SO            0x100u  // 1.5: full specular occlusion from perceptual roughness 0.2 down to 0.1 (Refl.hlsli RtSpecOcc)
#define RT_EXT_REFL_FOG           0x200u  // 1.5: the game's TOD height fog on reflection hits (trace_refl.hlsl), gExtFlags.zw
#define RT_EXT_SUNPBR             0x800u  // 1.5: gSunPbr holds this frame's words (CSCompositeSun, CSSunFoliage; SunRelight.hlsli)
#define RT_EXT_SUNPBR_FD          0x1000u // 1.5: the sun re-shade divides the median p0 view rim (fd) out of the albedo

// ---- scene / light values (same as include/ToastRT.h) -----------------------------------------------------------
#define RT_MAX_LIGHTS      256u
#define RT_MASK_WORLD      0x01u
#define RT_MASK_FIXTURE    0x02u
#define RT_MASK_RESERVED   0x04u
#define RT_MASK_GLASS      0x04u   // glass instances (ToastRT.h)
#define RT_MASK_FOLIAGE    0x08u
#define RT_MASK_CHARACTER  0x10u
#define RT_MASK_DOOR       0x20u
#define RT_MASK_LOCAL      0x40u
#define RT_MASK_FX         0x80u
#define RT_RF_SUN          0x01u
#define RT_RF_GI           0x02u
#define RT_RF_AO           0x04u
#define RT_RF_SUNHIT       0x08u
#define RT_RF_LAMP         0x10u
#define RT_GLASS_KINDS_MASK 0x000000FFu   // gRay.y bits 1 << RT_RAY_*; bits 16..31 = transmission x 65535
#define RT_GLASS_T_SHIFT    16u
#define RT_LIGHT_POINT     0u
#define RT_LIGHT_SPOT      1u
#define RT_LIGHT_RECT      2u
#define RT_LIGHT_TUBE      3u
#define RT_LIGHTF_SHADOW   0x100u
#define RT_LIGHTF_DYNAMIC  0x200u
#define RT_LIGHTF_HINT     0x400u   // denoiser history-reset hint row (ToastRT.h)
// 1.3 row flags and packed bits (ToastRT.h): glow rows (exact block), the sun-shaft row and its presence bit / word
#define RT_LIGHTF_EMIT_ADD    0x04000000u
#define RT_LIGHTF_EMIT_4      0x08000000u
#define RT_LIGHTF_SUNSHAFT    0x10000000u
#define RT_LIGHTS_W_SUNSHAFT  0x20000000u   // gLights.w bit 29
#define RT_SUNSHAFT_WORD_MASK 0x0000FF00u   // gReserved0.z bits 8..15
#define RT_MAT_OPACITY_SHIFT 8u
#define RT_MAT_OPACITY_MASK  0x0000FF00u
// 1.4 ("shadow-only-rows"): RtMaterialDesc.flags bit 1. Native writes Materials[row].a = -1 (a < 0 marks the row): sun and
// light-shadow rays keep it, GI / AO / reflection / lamp rays ignore it.
#define RT_MAT_SHADOW_ONLY   0x00000002u
// ray kinds (Rays.hlsli)
#define RT_RAY_SUN    0u
#define RT_RAY_GI     1u
#define RT_RAY_AO     2u
#define RT_RAY_SUNHIT 3u
#define RT_RAY_LAMP   4u

// ---- space0 SRVs (one table; native writes null SRVs for absent resources) ----------------------------------------
// Inputs (shared with D3D11; SRV format chosen by native: GBuffer0/1 as R8G8B8A8_UNORM_SRGB => linear rgb, linear a)
Texture2D<float>  InDepth       : register(t0);   // R32_FLOAT device depth, reversed-Z (1 near .. 0 far/sky)
Texture2D<float4> InGBuffer0    : register(t1);   // rgb albedo (linear via sRGB view), a occlusion
Texture2D<float4> InGBuffer1    : register(t2);   // rgb specular F0 (linear), a smoothness
Texture2D<float4> InGBuffer2    : register(t3);   // rgb world normal * 0.5 + 0.5, a unused
// Guides written by CSPrepare (RR inputs)
Texture2D<float>  LinearDepth   : register(t4);   // R32_FLOAT signed view z (negative in front); RT_SKY_LINEAR_DEPTH on sky
Texture2D<float4> Motion        : register(t5);   // R16G16B16A16_FLOAT rg = prevUV - curUV, b = prevZ - curZ, a = 0
Texture2D<float4> Normals       : register(t6);   // R10G10B10A2_UNORM rg = RtOctEncode(N), b = perceptual roughness (1 - smoothness), a = 0 (material 0)
Texture2D<float4> DiffuseAlbedo : register(t7);   // R8G8B8A8_UNORM rgb = sqrt(albedo), a = GBuffer0.a
Texture2D<float4> SpecularAlbedo: register(t8);   // R8G8B8A8_UNORM rgb = sqrt(RtEnvBrdfApprox(F0, perceptual roughness, NdotV))
// Noisy signals
Texture2D<float4> GiNoisy       : register(t9);   // R16G16B16A16_FLOAT traceW x H: rgb demodulated linear irradiance/pi (>= 0), a hit distance
Texture2D<float>  AoNoisy       : register(t10);  // R8_UNORM traceW x H: 1 = open, 0 = occluded
Texture2D<float>  SunNoisy      : register(t11);  // R16_FLOAT W x H: hit distance, RT_FP16_MAX = lit
// RR outputs
Texture2D<float4> GiDenoised    : register(t12);  // R16G16B16A16_FLOAT W x H (rgb; a = hit distance preserved)
Texture2D<float>  AoDenoised    : register(t13);  // R8_UNORM W x H
Texture2D<float>  SunDenoised   : register(t14);  // R8_UNORM W x H visibility
Texture2D<float4> RrDebug       : register(t15);  // R8G8B8A8_UNORM W x H (null unless RT_FF_RR_DEBUG)
// t16 light rows, t17 shared RT_SHARED_INDOOR
struct RtLightGpu { float3 pos; float range; float3 color; uint typeFlags; float3 dir; float cosOuter;
                    float cosInner; float sizeA; float sizeB; uint tangentOct;
                    float boxX; float boxY; float hardness; uint cookie; };                  // 80 B = RtLightDesc (color is gamma)
StructuredBuffer<RtLightGpu> Lights   : register(t16);   // RT_RING x RT_MAX_LIGHTS rows; this frame: [gLights.z, gLights.z + gLights.x)
Texture2D<float4>            InIndoor : register(t17);   // shared RT_SHARED_INDOOR: a = AmbientLight indoor factor (0 outdoor .. 1 indoor)
// t18 / t19 reflection signals (W x H, rgb radiance in the frame's space, a hit distance), t20 the game's cubemap
// copied into an atlas (6N x 2N: face f, mip m of size n = N >> m at (f N, 2N - 2n); Refl.hlsli RtReflCubeSample)
Texture2D<float4>   ReflNoisy    : register(t18);
Texture2D<float4>   ReflDenoised : register(t19);
Texture2D<float4>   ReflAtlas    : register(t20);
// t21: the game's three 64x64 area-light lookup tables (read from the running game by the host, RtSetAreaLut; slice 0 inverse
// LTC matrix Disney diffuse, 1 inverse LTC matrix GGX, 2 = (diffuse amplitude, GGX amplitude, GGX Fresnel, 0)), RGBA half,
// sampled bilinear clamped (LinearClamp) like the game's textures. Null until the tables arrived and a frame has area records.
Texture2DArray<float4> AreaLut   : register(t21);

// ---- space0 UAVs (one table) -------------------------------------------------------------------------------------
RWTexture2D<float>        LinearDepthOut   : register(u0);
RWTexture2D<float4>       MotionOut        : register(u1);
RWTexture2D<unorm float4> NormalsOut       : register(u2);
RWTexture2D<unorm float4> DiffuseAlbedoOut : register(u3);
RWTexture2D<unorm float4> SpecularAlbedoOut: register(u4);
RWTexture2D<float4>       GiNoisyOut       : register(u5);
RWTexture2D<unorm float>  AoNoisyOut       : register(u6);
RWTexture2D<float>        SunNoisyOut      : register(u7);
RWTexture2D<float4>       ColorRW          : register(u8);   // shared R16G16B16A16_FLOAT camera target copy (load + store)
RWTexture2D<unorm float4> SunApplyOut      : register(u9);   // shared R8G8B8A8_UNORM, layout below
// u10: ray statistics (diagnostics, read by native only). Raw 4 KB buffer of uint counters that only grow
// (wrapping uint32; native reads them with the ring-slot delay and takes per-frame differences, so nothing is reset).
// Three regions of RT_STATS_BINS bins x 16 uints: SUN at byte 0 (CSTraceSun), GI at byte 2048 (CSTraceGi), DIRECT at byte 4096
// (CSTraceDirect*). Bins spread the
// atomics over cache lines: one InterlockedAdd per counter per wave (WaveActiveSum first). Gate: gPass.y & 1.
RWByteAddressBuffer       RtRayStats       : register(u10);
// u11: frame-capture output (debug; native/Capture.cpp). Only the *Cap kernel variants touch it (live capture:
// CSTraceGi*Cap, 4 slices traceW x H; replay: CSCompositeCap, 4 slices W x H). Null in every other state; the normal kernels
// never reference it.
RWTexture2DArray<float4>  RtCapOut         : register(u11);
RWTexture2D<float4>       ReflNoisyOut     : register(u12);
// u13: the world-space light grid (Lights.hlsli "light grid"): built by lightgrid.hlsl, read by the many-lights trace kernels,
// which also count their lamp shadow-ray outcomes into it. Null raw view when it does not exist.
RWByteAddressBuffer       RtLightGrid      : register(u13);
// u14..u18: ray-traced light shadows (trace_direct.hlsl, direct_filter.hlsl). Internal textures, created by native on the
// first frame with direct-shadow rows (null views before), always in UNORDERED_ACCESS state. W x H unless noted.
//   u14 rgb = the deficit the composite subtracts (exact rows; the filter adds the stochastic part), a = 0
//   u15 rgb = sum(w B) of the stochastic rows, a = raw shadow fraction f of this frame
//   u16 W x 2H, two halves (gPass.z parity): r = temporally accumulated f, g = history length (frames), b = lum(sum(w B)),
//       a = |view z| (disocclusion test)
//   u17 W x 2H: 16-bit hash of the dominant (strongest) stochastic light's stable id, 0 = none (history drop on change)
//   u18 W x 2H: rows 0..H-1 = the first a-trous pass, rows H..2H-1 = the filtered f
RWTexture2D<float4>       DirectDeficit    : register(u14);
RWTexture2D<float4>       DirectSumB       : register(u15);
RWTexture2D<float4>       DirectHist       : register(u16);
RWTexture2D<uint>         DirectId         : register(u17);
RWTexture2D<float>        DirectFilt       : register(u18);
// u19..u22: area-light shadows (area.hlsl). Internal, created by native on the first frame with area records (null
// views before), always in UNORDERED_ACCESS state. W x H unless noted.
//   u19 rgb = sum_i w_i B_i (the game's unshadowed panel light), a = this frame's raw shadowed fraction (-1 = not traced
//       this frame: checkerboard, or no panel light)
//   u20 W x 2H, two halves (gPass.z parity): r = S, g = U (the ratio estimator's accumulated sums, f = S / U), b = history
//       length (frames), a = |view z|
//   u21 W x 2H: bits 0..15 = 16-bit hash of the dominant panel's stable id (0 = none), bits 16..31 = f16 of lum(sum w B)
//   u22 W x 2H: rows 0..H-1 = the first a-trous pass, rows H..2H-1 = the filtered f (what CSAreaApply uses; -1 = none)
RWTexture2D<float4>       AreaSumB         : register(u19);
RWTexture2D<float4>       AreaHist         : register(u20);
RWTexture2D<uint>         AreaId           : register(u21);
RWTexture2D<float>        AreaFilt         : register(u22);
// ---- light shafts (shafts.hlsl; Shafts.hlsli) ------------------------------------------------------------------
// u23: shared RT_SHARED_SHAFTS, R16G16B16A16_FLOAT (W/2) x (H/2): rgb = in-scatter of the shaft rows, a = 1 (C# adds it into the
//      game's volume buffer with Hidden/BlitAdd). COMMON between lists; UNORDERED_ACCESS only inside CSShaftMarch / view 23.
// u24: the visibility-map atlas, R16_FLOAT RT_SHAFT_ATLAS^2 (private, always UNORDERED_ACCESS): per shaft row one S x S slot,
//      distance from the light to the first occluder along each texel's ray (RT_FP16_MAX = none). Null until the first shaft frame.
RWTexture2D<float4>       ShaftsOut        : register(u23);
// u28 (shafts-merge, lights.w bit 30): the game's volume buffer as C# copied it in before FRAME_END (same size / format as u23);
// CSShaftMerge writes u23 = u28 + this frame's shafts, and C# copies u23 back over the game's buffer after FRAME_END.
RWTexture2D<float4>       ShaftsGame       : register(u28);
#define RT_LIGHTS_W_SHAFT_MERGE 0x40000000u   // gLights.w bit 30
RWTexture2D<float>        ShaftMaps        : register(u24);
// ---- 1.3 registers (declared by the feature that uses them, with RT_ROOTSIG / kSrvCount / kUavCount
//      = highest register merged + 1; gaps get null views):
//   t22 MaterialEmission (emissive surfaces: float4 per material row)
//   t23 ShaftCookie (shaft-cookie: the default spot cookie, R8_UINT; declared in SpotCookie.hlsli with its helper)
//   u25 SunMap (sun shafts: R32_FLOAT N x N), u26 SunState (sun shafts: RWByteAddressBuffer 64 B),
//   u27 EmitAdd (emissive surfaces: RGBA16F W x H); u28 ShaftsGame (shafts-merge); u29: reserved, unused (dropped GI bounce budget); u30+ free
// u25 SunMap: the sun visibility map (SunShafts.hlsli): per world cell of a camera-centred orthographic grid perpendicular to
//     the sun, the absolute sun-axis coordinate dot(hit, s) of the first blocker seen from the sun (-1e30 = none), stored
//     toroidally at (cell mod N). u26 SunState: 64 B written by CSSunState once per frame (window, epoch, basis). Null until
//     the first frame with a sun-shaft row.
RWTexture2D<float>        SunMap           : register(u25);
RWByteAddressBuffer       SunState         : register(u26);
// t22 MaterialEmission: rgb = linear radiance of the material row (RtSceneSetEmission; already x its live scale), a = asfloat(
//     RT_EMIS_* flags). A null view (reads 0) while no table exists, and in every view but the main one.
// u27 EmitAdd, main view, frames with glow rows: rgb = sum over glow rows of the linear irradiance they add (form factor x
//     radiance x weight x visibility), a = the largest glow row colour in the frame's space (the per-pixel cap). Debug view 33
//     writes the primary surface's emission into rgb instead.
StructuredBuffer<float4>  MaterialEmission : register(t22);
RWTexture2D<float4>       EmitAdd          : register(u27);
// ---- 1.4 registers (declared together with RT_ROOTSIG 28 / 31 and kSrvCount / kUavCount).
//      Every one is a null view of its declared type until the feature that fills it writes it (native/RtInternal.h kSrv* /
//      kUav*); view 1
//      (scope) keeps all five null (its ext block carries only the cloud rows, and t25 is null there: RtCloud reads 1).
//   t24 MaterialSpec  StructuredBuffer<float4>: rgb F0 linear, a smoothness (null view: reads 0)
//   t25 CloudCookie   Texture2D<float>: the sun's cloud cookie (RT_SHARED_CLOUD), sampled wrap + bilinear (s2)
//   t26 StencilMask   Texture2D<float>: RT_SHARED_STENCIL, 0 none, 0.5 character, 1 hands
//   t27 SkinPrevPos   ByteAddressBuffer: the previous pose's skinned positions per slot
//   u29 stays reserved and unused (null); u30 SkinMotionOut RWTexture2D<float2> RG16F render size
StructuredBuffer<float4>  MaterialSpec     : register(t24);
Texture2D<float>          CloudCookie      : register(t25);
Texture2D<float>          StencilMask      : register(t26);
ByteAddressBuffer         SkinPrevPos      : register(t27);
// 1.5: t28 SunMask = RT_SHARED_SUN_MASK (R8_UNORM render size, main view): the sun's final screen-space mask as E2
// leaves it (the game's PCF mask x our ray-traced shadow; C# copies it at the end of E2). Null view without it; read only when
// native left the sun re-shade / foliage words (it zeroes them without this frame's copy, RT_FF_SUN_MASK).
Texture2D<float>          SunMask          : register(t28);
RWTexture2D<float2>       SkinMotionOut    : register(u30);


// ---- space1: scene (built by native; TLAS bound as root SRV, the table from SceneWriteDescriptors) ----------------
// TLAS InstanceID = index into Instances (== InstanceIndex). Geometry row = inst.geometryBase + GeometryIndex().
// Material row = inst.materialBase + GeometryIndex(). Triangle normal = TriNormals[geom.triangleBase + PrimitiveIndex()].
struct RtInstanceRecord { uint geometryBase; uint materialBase; uint flags; uint pad; };    // 16 B
struct RtGeometryRecord { uint triangleBase; uint flags; uint pad0; uint pad1; };            // 16 B
RaytracingAccelerationStructure Scene      : register(t0, space1);
StructuredBuffer<RtInstanceRecord> Instances  : register(t1, space1);
StructuredBuffer<RtGeometryRecord> Geometries : register(t2, space1);
StructuredBuffer<uint>             TriNormals : register(t3, space1);  // object-space face normal, RtPackSnorm16x2(RtOctEncodeSigned(n))
StructuredBuffer<float4>           Materials  : register(t4, space1);  // rgb linear mean albedo (C# linearises gamma-project means),
                                                                      // a = opacity: alpha-tested rows RT_MAT_OPACITY byte / 255
                                                                      // (0 -> 0.5), opaque rows 1; glass rows 2 + opacity (Rays.hlsli)

SamplerState PointClamp  : register(s0);
SamplerState LinearClamp : register(s1);
SamplerState LinearWrap  : register(s2);   // 1.4: the cloud cookie (t25)

// ---- conventions ---------------------------------------------------------------------------------------------------
#define RT_FP16_MAX          65504.0
#define RT_SKY_LINEAR_DEPTH  (-1.0e7)   // outside RR's linearDepthBounds -> passthrough
#define RT_RAY_FLAGS_BASE    (RAY_FLAG_CULL_NON_OPAQUE | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_CULL_BACK_FACING_TRIANGLES)
                                        // back-face culling only affects the terrain: every other instance is TRIANGLE_CULL_DISABLE
#define RT_INSTANCE_MASK     0xFBu      // all but RT_MASK_RESERVED (0x04)
// SunApply layout (u9), per RT_SUNAPPLY_*: C# blits it into the sun's screen-space mask and EFT's distant-shadow mask.
//   MULTIPLY: rgba = (0,0,0, 1 - v)   blitted with SrcAlpha/OneMinusSrcAlpha  => mask *= v
//   REPLACE : rgba = (v,v,v,1)        blitted as a copy                       => mask  = v
//   OFF / sky / no sun: MULTIPLY (0,0,0,0), REPLACE (1,1,1,1)
//   v = lerp(1, sunVisibility, gSun.y)

bool  RtHas(uint cf)  { return (gMode.x & cf) != 0; }
uint2 RtSize()        { return gSize.xy; }
bool  RtIsSky(float deviceDepth) { return deviceDepth <= 1.0e-7; }   // reversed-Z far plane / no geometry

// Pixel centre -> NDC (D3D: row 0 = NDC y +1; the GPU projection already carries Unity's render-to-texture flip).
float2 RtPixelToNdc(uint2 px) { float2 uv = (float2(px) + 0.5) / float2(gSize.xy); return float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0); }
float2 RtNdcToUv(float2 ndc)  { return float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5); }
float3 RtViewPos(uint2 px, float deviceDepth)
{
    float4 v = mul(gClipToViewJit, float4(RtPixelToNdc(px), deviceDepth, 1.0));
    return v.xyz / v.w;                                               // Unity view space: z < 0 in front
}
float3 RtWorldPos(float3 viewPos) { return mul(gViewToWorld, float4(viewPos, 1.0)).xyz; }
float2 RtProjectUv(float4x4 worldToClip, float3 worldPos)
{
    float4 c = mul(worldToClip, float4(worldPos, 1.0));
    return RtNdcToUv(c.xy / c.w);
}
// Ray origin: normal offset growing with distance (the BLAS holds LOD0 while the game may draw a coarser LOD); gSun.z is
// the ray's tMin.
float3 RtRayOrigin(float3 worldPos, float3 n, float viewDist) { return worldPos + n * (gTrace.z + gTrace.w * viewDist); }

// Octahedral normal encoding exactly as the FSR Ray Regeneration docs specify (UV in [0,1]); sign-not-zero avoids sign(0) = 0.
float2 RtSignNotZero(float2 v) { return float2(v.x >= 0.0 ? 1.0 : -1.0, v.y >= 0.0 ? 1.0 : -1.0); }
float2 RtOctEncodeSigned(float3 n)          // [-1,1]^2
{
    n /= abs(n.x) + abs(n.y) + abs(n.z);
    float2 e = n.xy;
    if (n.z < 0.0) e = (1.0 - abs(n.yx)) * RtSignNotZero(n.xy);
    return e;
}
float2 RtOctEncode(float3 n) { return RtOctEncodeSigned(n) * 0.5 + 0.5; }   // [0,1]^2 (RR normals.rg)
float3 RtOctDecodeSigned(float2 e)
{
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    float t = saturate(-n.z);
    n.xy -= RtSignNotZero(n.xy) * t;
    return normalize(n);
}
float3 RtOctDecode(float2 uv) { return RtOctDecodeSigned(uv * 2.0 - 1.0); }
float3 RtUnpackTriNormal(uint p)            // low 16 bits = x, high = y, snorm16
{
    int2 i = int2((int)(p << 16) >> 16, (int)p >> 16);
    return RtOctDecodeSigned(max(float2(i) / 32767.0, -1.0));
}
// Object-space face normal -> world (inverse transpose via WorldToObject), then the caller orients it against the ray.
float3 RtNormalToWorld(float3 nObj, float3x4 worldToObject) { return normalize(mul(nObj, (float3x3)worldToObject)); }

// ---- colour space ----------------------------------------------------------------------------------------------------
// Unity's LinearToGammaSpace, exactly as EFT's WriteScreenAmbient applies it to SH9 (log2 x 0.41666, x 1.055 - 0.055, max 0).
float3 RtLinearToGamma(float3 c) { return max(1.055 * exp2(0.41666667 * log2(max(c, 1.0e-10))) - 0.055, 0.0); }
// Unity's curve per channel zeroes every channel below 0.00083 linear, so a dark coloured irradiance loses its channels one
// at a time along a luminance gradient (visible as teal -> magenta -> yellow bands). RtGammaHue applies the same curve to the
// luminance and keeps the hue in the toe (luminance < 0.0015), blending to the per-channel curve by luminance 0.012.
// Grey input: identical to RtLinearToGamma everywhere; dark brightness unchanged.
float3 RtGammaHue(float3 c)
{
    const float L  = max(dot(c, float3(0.2126, 0.7152, 0.0722)), 1.0e-10);
    const float gl = max(1.055 * exp2(0.41666667 * log2(L)) - 0.055, 0.0) / L;
    const float t  = smoothstep(0.0015, 0.012, L);
    return lerp(max(c, 0.0) * gl, RtLinearToGamma(c), t);
}
// RT_CF_AO_POST (set by native, default on): the ray-traced AO multiplies after the gamma curve as ao^(1/2.4)
// (= Unity's curve on a power law: G(x ao) ~ G(x) ao^(1/2.4)) instead of inside it, where the curve's steep toe amplified
// every frame-to-frame change of AO in dark pixels 2-6x. Same brightness outside the toe.
#define RT_CF_AO_POST      0x4000u
float RtAoPost(float ao) { return exp2(0.41666667 * log2(max(ao, 1.0e-6))); }
float3 RtFrameGamma(float3 c) { return (gMode.x & RT_CF_HUE_TOE) != 0u ? RtGammaHue(c) : RtLinearToGamma(c); }
// Exact sRGB encode: inverse of the hardware decode of the GBuffer0 sRGB view -> the albedo value the game stores and uses.
float3 RtLinearToSrgb(float3 c)
{
    c = saturate(c);
    return select(c <= 0.0031308, c * 12.92, 1.055 * pow(c, 1.0 / 2.4) - 0.055);
}

// EFT's SH (Unity SH9 layout, _SHAr.._SHC): linear values. RtShadeSH9(n) = what the game's ambient pass evaluates
// for a surface of normal n (irradiance / pi, cosine-convolved, the game's diffuse = albedo x G(RtShadeSH9(n))).
float3 RtShadeSH9(float3 n)
{
    float4 n1 = float4(n, 1.0);
    float3 x1 = float3(dot(gSH[0], n1), dot(gSH[1], n1), dot(gSH[2], n1));
    float4 b = n.xyzz * n.yzzx;
    float3 x2 = float3(dot(gSH[3], b), dot(gSH[4], b), dot(gSH[5], b));
    float3 x3 = gSH[6].rgb * (n.x * n.x - n.y * n.y);
    return max(x1 + x2 + x3, 0.0);
}
// Sky radiance in direction d (same units): the SH9 bands de-convolved by the clamped-cosine kernel (band 0 x 1, band 1 x 3/2,
// band 2 x 4). With cosine-weighted rays the mean of RtShRadiance over an unoccluded hemisphere of normal n is exactly
// RtShadeSH9(n) (Funk-Hecke), so an open surface gets the game's own value and every blocked ray removes its real share.
// Unity's packing folds band 2's -sh6 into _SHA*.w: band 0 = A.w + B.z / 3, band 2 = B . b + C (x^2 - y^2) - B.z / 3.
// max(., 0): ringing below zero is clamped (a slight upward bias only near the darkest direction).
float3 RtShRadiance(float3 d)
{
    float4 b = d.xyzz * d.yzzx;
    float3 sh6 = float3(gSH[3].z, gSH[4].z, gSH[5].z) * (1.0 / 3.0);
    float3 band0 = float3(gSH[0].w, gSH[1].w, gSH[2].w) + sh6;
    float3 band1 = float3(dot(gSH[0].xyz, d), dot(gSH[1].xyz, d), dot(gSH[2].xyz, d));
    float3 band2 = float3(dot(gSH[3], b), dot(gSH[4], b), dot(gSH[5], b)) + gSH[6].rgb * (d.x * d.x - d.y * d.y) - sh6;
    return max(band0 + 1.5 * band1 + 4.0 * band2, 0.0);
}

// Karis' analytic environment BRDF (the RR docs allow an approximation): specular albedo for the sun context.
float3 RtEnvBrdfApprox(float3 f0, float roughness, float NdotV)
{
    const float4 c0 = float4(-1.0, -0.0275, -0.572, 0.022);
    const float4 c1 = float4( 1.0,  0.0425,  1.04, -0.04);
    float4 r = roughness * c0 + c1;
    float a004 = min(r.x * r.x, exp2(-9.28 * NdotV)) * r.x + r.y;
    float2 ab = float2(-1.04, 1.04) * a004 + r.zw;
    return saturate(f0 * ab.x + ab.y);
}

// White noise (RR wants uncorrelated samples): PCG hash per pixel, frame and stream.
uint RtPcg(uint v) { uint s = v * 747796405u + 2891336453u; uint w = ((s >> ((s >> 28u) + 4u)) ^ s) * 277803737u; return (w >> 22u) ^ w; }
uint RtRngInit(uint2 px, uint stream) { return RtPcg(px.x + RtPcg(px.y + RtPcg(gSize.w ^ gMode.w ^ (stream * 0x9E3779B9u)))); }
float RtRand(inout uint s) { s = RtPcg(s); return float(s >> 8) * (1.0 / 16777216.0); }
void RtBasis(float3 n, out float3 t, out float3 b)   // Duff et al. 2017
{
    float sg = n.z >= 0.0 ? 1.0 : -1.0;
    float a = -1.0 / (sg + n.z), c = n.x * n.y * a;
    t = float3(1.0 + sg * n.x * n.x * a, sg * c, -sg * n.x);
    b = float3(c, sg + n.y * n.y * a, -n.y);
}
float3 RtCosineSample(float3 n, float2 u)            // pdf = cos / pi; estimator of the game's diffuse term = mean of L_in
{
    float r = sqrt(u.x), phi = 6.28318530718 * u.y;
    float3 t, b; RtBasis(n, t, b);
    return normalize(t * (r * cos(phi)) + b * (r * sin(phi)) + n * sqrt(max(0.0, 1.0 - u.x)));
}
float3 RtConeSample(float3 dir, float angularRadius, float2 u)   // uniform in the cone; must match RR angularRadius (gSunDir.w)
{
    // 1 - cosT = u.x * (1 - cosMax) = u.x * 2 sin^2(r/2): no fp32 cancellation for the 0.0047 rad sun
    float x = u.x * 2.0 * sin(0.5 * angularRadius) * sin(0.5 * angularRadius);
    float cosT = 1.0 - x, sinT = sqrt(max(0.0, x * (2.0 - x))), phi = 6.28318530718 * u.y;
    float3 t, b; RtBasis(dir, t, b);
    return normalize(t * (sinT * cos(phi)) + b * (sinT * sin(phi)) + dir * cosT);
}
// ---- ray statistics (u10; layout shared with native/Frame.cpp kStat*) ---------------------------------------------
#define RT_STATS_BINS        32u
#define RT_STATS_REGION_SUN  0u
#define RT_STATS_REGION_GI   2048u
#define RT_STATS_REGION_DIRECT 4096u
// SUN counters
#define RT_STAT_SUN_PIXELS   0u   // threads with a pixel inside the render size
#define RT_STAT_SUN_SKY      1u   // device depth = sky
#define RT_STAT_SUN_EARLY    2u   // not sky, but RT_CF_SUN off or gSunColor.w <= 0 (the early-out)
#define RT_STAT_SUN_BACK     3u   // N.L <= 0: no ray, 0 written
#define RT_STAT_SUN_TRACED   4u
#define RT_STAT_SUN_HIT      5u
#define RT_STAT_SUN_BADRAY   6u   // non-finite origin / direction / tMin / tMax (ray still traced)
#define RT_STAT_SUN_TSUM     7u   // sum of hit distances, whole metres (rounded)
// GI counters
#define RT_STAT_GI_PIXELS    0u
#define RT_STAT_GI_SKY       1u
#define RT_STAT_GI_TRACED    2u   // GI rays
#define RT_STAT_GI_HIT       3u
#define RT_STAT_GI_AO_NEAR   4u   // GI hits closer than the AO radius (what AO noisy shows with AO rays = 0)
#define RT_STAT_GI_AO_TRACED 5u   // dedicated AO rays (gKnobs.y > 0)
#define RT_STAT_GI_AO_HIT    6u
#define RT_STAT_GI_SUN_RAYS  7u   // sun-at-hit shadow rays
#define RT_STAT_GI_SUN_BLOCK 8u
#define RT_STAT_GI_BADRAY    9u
#define RT_STAT_GI_TSUM      10u  // sum of GI hit distances, whole metres (rounded)
#define RT_STAT_GI_FAR       11u  // not sky, but |view z| >= GI max view distance (gGi2.y)
#define RT_STAT_GI_OFF       12u  // not sky, but RT_CF_GI off (or the checkerboard padding column)
#define RT_STAT_GI_LAMP_RAYS   13u  // lamp shadow rays
#define RT_STAT_GI_LAMP_BLOCK  14u  // of those, blocked
#define RT_STAT_GI_NONOPAQUE   15u  // non-opaque candidates resolved
// DIRECT counters
#define RT_STAT_DIR_PIXELS     0u   // threads with a non-sky pixel inside the render size
#define RT_STAT_DIR_EX_RAYS    1u   // exact-tier shadow rays
#define RT_STAT_DIR_EX_BLOCK   2u   // of those, blocked
#define RT_STAT_DIR_MANY_PX    3u   // pixels with sum(w B) > 0 from the stochastic rows
#define RT_STAT_DIR_MANY_ROWS  4u   // stochastic rows that survived the group culling, summed over those pixels
#define RT_STAT_DIR_MANY_RAYS  5u   // stochastic-tier shadow rays
#define RT_STAT_DIR_MANY_BLOCK 6u   // of those, blocked
#define RT_STAT_DIR_HIST_DROP  7u   // stochastic pixels whose history was dropped (no valid reprojection)
#define RT_STAT_AREA_PX        8u   // pixels with area-panel light (sum w B > 0)
#define RT_STAT_AREA_ROWS      9u   // panels that reach those pixels (after the group culling and the masks), summed
#define RT_STAT_AREA_RAYS      10u  // area shadow rays
#define RT_STAT_AREA_BLOCK     11u  // of those, blocked
#define RT_STAT_AREA_DROP      12u  // area pixels whose history was dropped
bool RtStatsOn() { return (gPass.y & 1u) != 0u; }
// Call from uniform control flow (every live lane), once per counter. Lanes that returned early do not take part.
void RtStatAdd(uint region, uint2 groupId, uint counter, uint v)
{
    const uint sum = WaveActiveSum(v);
    if (WaveIsFirstLane() && sum != 0u)
    {
        const uint bin = (groupId.x * 7u + groupId.y * 13u) & (RT_STATS_BINS - 1u);
        RtRayStats.InterlockedAdd(region + bin * 64u + counter * 4u, sum);
    }
}
bool RtFiniteRay(RayDesc r)
{
    const float4 a = float4(r.Origin, r.TMin), b = float4(r.Direction, r.TMax);
    return all((asuint(a) & 0x7F800000u) != 0x7F800000u) && all((asuint(b) & 0x7F800000u) != 0x7F800000u)
        && r.TMin >= 0.0 && r.TMin <= r.TMax && dot(r.Direction, r.Direction) > 0.5;
}

// Half-width checkerboard (RR's checkerboard layout): traced when ((x ^ y) & 1) == origin; packed at (x >> 1, y).
uint2 RtCheckerPixel(uint2 packedId) { return uint2(packedId.x * 2u + ((packedId.y & 1u) ^ gMode.z), packedId.y); }
bool  RtIsTraced(uint2 px)           { return !RtHas(RT_CF_CHECKERBOARD) || (((px.x ^ px.y) & 1u) == gMode.z); }
uint2 RtPackedOf(uint2 px)           { return RtHas(RT_CF_CHECKERBOARD) ? uint2(px.x >> 1, px.y) : px; }

#endif // TOASTRT_BINDINGS_HLSLI
