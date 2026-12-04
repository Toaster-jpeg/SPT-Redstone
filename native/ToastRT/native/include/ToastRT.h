/* ToastRT.h - the public C ABI of ToastRT.dll, the native ray tracing module used by the SPT-Redstone plugin.
 * Any change to a struct layout, an export or the meaning of a value is an ABI change: bump RT_ABI_VERSION and update the
 * C# declarations (the reference block at the end of this file).
 *
 * Rules
 *  - cdecl, extern "C", undecorated x64 names. No C++ types, exceptions or STL across the boundary. No long double.
 *  - Memory is never freed across the boundary (own CRT heap). Strings out = caller buffer + capacity, UTF-8, NUL-ended.
 *  - Main-thread exports (marked [M]) never touch D3D: they copy into mutex-protected staging. Everything that touches
 *    D3D11/D3D12 runs on Unity's render thread inside the render-event callback (marked [R]), under the SEH guard.
 *  - Every struct is plain-old-data with a fixed size checked by static_assert here and by Marshal.SizeOf in C#.
 *  - Matrices are Unity Matrix4x4 memory (column-major, column vectors: m00 m10 m20 m30 m01 ...). HLSL reads them
 *    column_major (Bindings.hlsli); the denoiser takes them by memcpy (ffx_denoiser.h: "column-major with column vectors: memcpy").
 *  - RR = AMD FSR Ray Regeneration, the denoiser (FidelityFX ffx_denoiser API).
 *  - Lists A, B and C are the three D3D12 command lists of a frame: A = scene update + sun shadow (submitted at FRAME_BEGIN,
 *    waited for at SUN_WAIT), B = GI, AO and reflections (FRAME_BEGIN), C = composite (FRAME_END).
 *
 * Where the exports are defined:
 *   Exports.cpp : RtGetAbiVersion RtInit RtGetRenderEventFunc RtSubmitFrame RtGetStatus RtGetStatusText RtQueryStats
 *                 RtNextLogLine RtSetLogDetail
 *   Frame.cpp   : RtPrewarm RtGetSharedTexture RtGetSharedGeneration RtSetAreaLut (feature "area-lut")
 *                 RtSetShaftCookie (feature "shaft-cookie")
 *   Scene.cpp   : RtScene* RtGetSceneState
 *   Denoiser.cpp: RtConfigureDenoiser RtGetProviderName
 *   Lights.cpp  : RtSubmitLights
 *   Dynamic.cpp : RtSceneUpdateInstances
 *   Reflect.cpp : RtSubmitReflection
 *   Capture.cpp, Timeline.cpp: the RtDebug* exports (debug tools, see the end of this file)
 *   Skin.cpp    : RtSkinAddMesh RtSkinReleaseMesh RtSkinSetSlot RtSkinSubmitPose (feature "skinned-characters")
 * 1.3 (declared in the "1.3" section at the end of the declarations; each is defined, and listed in EXPORTS.txt, only with its
 * feature):
 *   Fsr.cpp     : RtFsrConfigure RtFsrPrewarm RtFsrSubmit RtFsrGetStats RtFsrGetProviders (feature "fsr-upscale")
 *   Scene.cpp   : RtSceneSetEmission (feature "emissive-surfaces")
 *   Frame.cpp   : RtViewPrewarm RtViewSubmit RtViewGetSharedTexture RtViewGetStats (feature "scope-view")
 * 1.4 (each defined and listed in EXPORTS.txt together with its feature word - see
 * the "1.4" section after the 1.3 one):
 *   Frame.cpp   : 52 RtSubmitFrameExt (feature "frame-ext"), 54 RtSetCloudCookie (feature "cloud-shadows")
 *   Scene.cpp   : 53 RtSceneSetMaterialSpec (feature "material-spec")
 *   Fsr.cpp     : 55 RtFsrGetStatsEx (feature "fsr-scope")
 */
#ifndef TOAST_RT_H
#define TOAST_RT_H

#include <stdint.h>
#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(TOASTRT_BUILD)
#define RT_API __declspec(dllexport)
#else
#define RT_API __declspec(dllimport)
#endif

#define RT_ABI_VERSION 5   /* 25 core exports. New values in existing fields (no struct or export change) keep the version.
                              * 4 (1.3): the RtFsr* flags word, status codes and RtFsrFrameParams field order (own numbering, AMD's order).
                              * 5 (1.3): exports RtGetAbiVersion, RtQueryStats, RtNextLogLine, RtSetLogDetail; RtFsrFrameParams
                              *   and RtFsrStats fields carry AMD's ffxDispatchDescUpscale names (layout unchanged). */

/* ---- status (RtGetStatus). >= RT_STATUS_FATAL_FIRST: the module turns itself off for the session. ---------------- */
enum RtStatus {
    RT_STATUS_OK               = 0,
    RT_STATUS_NOT_INIT         = 1,   /* RtInit not called, or the INIT event has not run yet */
    RT_STATUS_SCENE_FAILED     = 2,   /* scene build failed: no RT this raid, retry next raid (not fatal) */
    RT_STATUS_FATAL_FIRST      = 10,
    RT_STATUS_FILES_MISSING    = 10,  /* loader / denoiser DLL missing or entry points not found */
    RT_STATUS_NO_DEVICE        = 11,  /* D3D12 device creation failed (Agility and inbox) */
    RT_STATUS_NO_DXR11         = 12,  /* no ray tracing tier 1.1 */
    RT_STATUS_NO_SM66          = 13,  /* device reports shader model < 6.6 */
    RT_STATUS_NO_INTEROP       = 14,  /* D3D11.4/5 interfaces, shared fence or shared texture failed */
    RT_STATUS_NO_RR            = 15,  /* ffx denoiser: no provider (not RX 9000 / driver) */
    RT_STATUS_PIPELINE_FAILED  = 16,  /* root signature / PSO / heap creation */
    RT_STATUS_CONTEXT_FAILED   = 17,  /* ffxCreateContext (denoiser) failed */
    RT_STATUS_DISPATCH_FAILED  = 18,  /* ffxDispatch or ExecuteCommandLists failed */
    RT_STATUS_OUT_OF_MEMORY    = 19,  /* a frame resource allocation failed */
    RT_STATUS_DEVICE_LOST      = 20,  /* our D3D12 device was removed (reason in RtGetStatusText) */
    RT_STATUS_CRASHED          = 21,  /* an SEH exception was caught in the render event */
    RT_STATUS_BAD_PARAMS       = 22   /* structSize / version mismatch */
};

/* ---- render events: CommandBuffer.IssuePluginEventAndData(RtGetRenderEventFunc(), id, data) ------------------------ */
enum RtEvent {
    RT_EVENT_INIT          = 0x7401, /* data = any ID3D11Resource* of Unity (a small RT): device, PSOs, RR probe */
    RT_EVENT_BUILD_SCENE   = 0x7402, /* data = null: builds what RtSceneCommit froze (seconds; behind the loading screen) */
    RT_EVENT_PREWARM       = 0x7403, /* data = null: frame resources + RR contexts for the size given to RtPrewarm */
    RT_EVENT_FRAME_BEGIN   = 0x7404, /* data = (void*)slot. Camera BeforeLighting: inputs in, start lists A (sun) + B (GI) */
    RT_EVENT_SUN_WAIT      = 0x7405, /* data = (void*)slot. Sun light AfterScreenspaceMask: D3D11 waits for list A */
    RT_EVENT_FRAME_END     = 0x7406, /* data = (void*)slot. Camera AfterLighting: colour in, list C (composite), wait, out */
    RT_EVENT_RELEASE_SCENE = 0x7407, /* data = null: QuiesceGpu, drop scene + frame resources + RR contexts (raid end) */
    RT_EVENT_SHUTDOWN      = 0x7408  /* data = null: everything, device included */
};

#define RT_RING 4                    /* params ring; slot = Time.frameCount & 3 */

/* ---- RtInit flags --------------------------------------------------------------------------------------------- */
#define RT_INIT_PREFER_AGILITY   0x1u /* create the device through ID3D12SDKConfiguration1::CreateDeviceFactory(616, agilityDir) */
#define RT_INIT_DRED             0x2u /* enable DRED breadcrumbs + page fault (log on device removal) */
#define RT_INIT_VERBOSE          0x4u
#define RT_INIT_FSR_ONLY         0x8u /* 1.3 "fsr-upscale": no RT this session (no RR loader, no INIT event); RT_EVENT_FSR_INIT makes
                                         the device (SM 6.6 only). See the 1.3 section. */

/* ---- RtFrameParams.flags (RT_FF_*) : CPU-side decisions. Bits marked (ctx) affect the RR contexts. ---------------
 * SUN and GI create their context the first time they are set; when they are cleared the context is kept (no dispatch,
 * its memory stays) and re-used with a history reset when they come back. A SUN / GI change neither re-creates frame
 * resources nor waits for the GPU, so C# may switch them without a PREWARM.
 * CHECKERBOARD / RR_DEBUG / RR_VALIDATION and a size change re-create frame resources and/or contexts.               */
#define RT_FF_RESET          0x0001u /* RR history reset (camera cut, first frame, A/B back on, size change) */
#define RT_FF_SUN            0x0002u /* trace + denoise + apply the sun shadow (ctx: context B) */
#define RT_FF_GI             0x0004u /* trace + denoise + composite indirect diffuse + AO (ctx: context A) */
#define RT_FF_CHECKERBOARD   0x0008u /* GI + AO half-width checkerboard (ctx) */
#define RT_FF_RR_DEBUG       0x0010u /* create contexts with FFX_DENOISER_ENABLE_DEBUGGING (ctx); debug view 10 */
#define RT_FF_RR_VALIDATION  0x0020u /* FFX_DENOISER_ENABLE_VALIDATION (ctx) */
#define RT_FF_NO_DENOISER    0x0040u /* skip ffxDispatch; composite/sun read the noisy signals (cost + debugging) */
#define RT_FF_SUN_ACTIVE     0x0080u /* the sun light's mask events are attached this frame (else list A skips SUN_APPLY) */
#define RT_FF_NO_SELFCHECK   0x0100u /* no slow-state self-check (default: a denoiser context that stays far slower
                                        than its own best for 3 s is re-created, at most every 20 s, at most 5 times a raid) */
/* None of the following is a (ctx) bit, except RT_FF_REFL.                                                         */
#define RT_FF_LIGHTS         0x0200u /* native copies this slot's submitted lights into the GPU buffer (else count is 0)      */
#define RT_FF_DYNAMIC        0x0400u /* native applies pending RtSceneUpdateInstances + TLAS update at FRAME_BEGIN            */
#define RT_FF_INDOOR         0x0800u /* the indoor mask is valid this frame (texIndoor != NULL: native copies it; NULL: C# did) */
#define RT_FF_REFL           0x1000u /* trace + denoise + composite reflections (ctx: indirect specular in context A, or context C
                                        when rt\debug-refl-ctx.txt contains "C"). Needs RtSubmitReflection for the slot. */

#define RT_MAX_LIGHTS        256u   /* light buffer rows per ring slot (presets use <= 128; the rest is headroom for dynamic lights) */
#define RT_MAX_DYN_UPDATES   1024u  /* instance updates applied per frame (more wait for the next frame) */

/* ---- GPU timing stages (RtStats.gpuMs index) ------------------------------------------------------------------ */
enum RtStage {
    RT_STAGE_PREPARE = 0,    /* list A */
    RT_STAGE_TRACE_SUN,      /* list A */
    RT_STAGE_RR_SUN,         /* list A: ffxDispatch context B */
    RT_STAGE_SUN_APPLY,      /* list A: SunApply pack */
    RT_STAGE_TRACE_GI,       /* list B (GI + AO rays) */
    RT_STAGE_RR_GI,          /* list B: ffxDispatch context A */
    RT_STAGE_COMPOSITE,      /* list C */
    RT_STAGE_D3D12_TOTAL,    /* first timestamp of A .. last of C */
    RT_STAGE_D3D11_COPY_IN,  /* D3D11 timestamps around the native input copies (FRAME_BEGIN) */
    RT_STAGE_D3D11_WAIT_SUN, /* D3D11 timestamps around the wait for list A at SUN_WAIT: the exposed sun cost */
    RT_STAGE_D3D11_WAIT_END, /* D3D11 timestamps around copy-in + wait for list C + copy-out at FRAME_END: the exposed GI cost */
    RT_STAGE_SCENE_UPDATE,   /* = 11, list A, first: instance copies + TLAS update/rebuild. Its D3D12 query pair is 7
                              * (the pair RT_STAGE_D3D12_TOTAL does not use): 8 D3D12 pairs x 2 = 16 = kQueriesPerSlot. */
    RT_STAGE_TRACE_REFL,     /* = 12, list B: reflection rays (query pair 8) */
    RT_STAGE_RR_REFL,        /* = 13, list B: ffxDispatch context C (only in the context-C mode; else inside RR_GI) (pair 9) */
    RT_STAGE_DIRECT,         /* = 14, list B: light-shadow rays (CSTraceDirect) + the stochastic tier's filter (CSDirectFilter*),
                              * only on frames with direct-shadow rows (query pair 10); also the area-shadow passes of
                              * list B (CSTraceArea / CSAreaTemporal / CSAreaFilter*) plus list D's apply (CSAreaApply, own
                              * timestamps, added to this stage's value) on frames with area records */
    RT_STAGE_TRACE_SHAFTS,   /* = 15, list B (light shafts): visibility maps (CSShaftMaps) + the in-scatter march (CSShaftMarch),
                              * only on frames with shaft rows (query pair 11). The last of the 16 fixed slots: a further
                              * stage needs an ABI bump. */
    RT_STAGE_COUNT_USED,     /* 16 */
    RT_STAGE_COUNT = 16      /* fixed array size (ABI); unused entries = -1 */
};

/* ---- shared textures (RtGetSharedTexture): D3D12-created, opened in D3D11. C# wraps them with
 *      Texture2D.CreateExternalTexture(w, h, fmt, false, linear, ptr) and re-wraps when RtGetSharedGeneration changes. */
enum RtShared {
    RT_SHARED_DEPTH = 0,  /* R32_FLOAT          device depth (reversed-Z). Native copies it from params.texDepth (RFloat RT) */
    RT_SHARED_GBUFFER0,   /* R8G8B8A8_TYPELESS  Unity RT0: albedo rgb (sRGB), occlusion a. C#: CopyTexture into it */
    RT_SHARED_GBUFFER1,   /* R8G8B8A8_TYPELESS  Unity RT1: specular rgb (sRGB), smoothness a */
    RT_SHARED_GBUFFER2,   /* R10G10B10A2_TYPELESS Unity RT2: world normal * 0.5 + 0.5 */
    RT_SHARED_COLOR,      /* R16G16B16A16_FLOAT camera target RT3 (HDR linear): in at FRAME_END, composited in place, out */
    RT_SHARED_SUN_APPLY,  /* R8G8B8A8_UNORM     what C# blits into the sun's screen-space mask (layout: Bindings.hlsli) */
    RT_SHARED_INDOOR,     /* = 6, R16G16B16A16_FLOAT render size: copy of AmbientLight's _StencilShadow (a = indoor factor) */
    RT_SHARED_COUNT,      /* 7: the render-size set (array size; index 7 is reserved for a cookie atlas, RtGetSharedTexture(7) = NULL) */
    /* light shafts: R16G16B16A16_FLOAT at (W / 2) x (H / 2) (integer division; the game's half-resolution volume buffer
     * size), created with the render-size set (same generation). rgb = the in-scatter of this frame's shaft rows in the game's
     * units (what Sandbox/VolumetricLight would have added), a = 1. The host puts it into VolumetricLightRenderer's volume
     * buffer with texture copies only (1.3; never the game's Hidden/BlitAdd, whose named GrabPass blacked out the frame):
     * with "shafts-merge" list C writes this texture = RT_SHARED_SHAFTS_GAME + this frame's shafts and the host copies it back
     * over the game's buffer after FRAME_END; without it the host copies this texture over the buffer (exact only while the
     * game draws no volumetric light of its own). Quarter resolution (knobs.w code 1): only the top-left (W / 4) x (H / 4)
     * texels are written. Defined (rgb 0, a = 1: a neutral texel) on frames without shaft rows once a frame had rows.
     * NULL from a DLL without the feature string "light-shafts". */
    RT_SHARED_SHAFTS = 8,
    /* shafts-merge: the game's volume buffer as the host copies it in before FRAME_END: R16G16B16A16_FLOAT, same size and
     * generation as RT_SHARED_SHAFTS. On frames with lights.w RT_LIGHTS_W_SHAFT_MERGE, list C writes RT_SHARED_SHAFTS = this
     * texture (alpha kept) + this frame's shafts; the host copies RT_SHARED_SHAFTS back over the game's buffer after FRAME_END.
     * NULL from a DLL without the feature string "shafts-merge" (and for view 1). */
    RT_SHARED_SHAFTS_GAME = 9
};

/* ---- structs shared with C# ----------------------------------------------------------------------------------- */
typedef struct RtFloat4 { float x, y, z, w; } RtFloat4;              /* = UnityEngine.Vector4 */
typedef struct RtUInt4  { uint32_t x, y, z, w; } RtUInt4;
typedef struct RtMatrix4 { float m[16]; } RtMatrix4;                 /* = UnityEngine.Matrix4x4 memory */

/* GPU constants: copied verbatim by native into the per-slot upload CBV (b0). Layout = cbuffer RtFrame in Bindings.hlsli.
 * Every member is 16-byte sized, so HLSL packing matches C. C# fills all of it; native only adjusts a few mode.x
 * bits (see RT_CF_*). */
typedef struct RtFrameConstants {
    RtMatrix4 worldToView;        /*   0 camera.worldToCameraMatrix                                   (RR 'view')       */
    RtMatrix4 viewToWorld;        /*  64 camera.cameraToWorldMatrix                                                     */
    RtMatrix4 viewToClip;         /* 128 GL.GetGPUProjectionMatrix(cam.nonJitteredProjectionMatrix, true) (RR 'projection') */
    RtMatrix4 clipToViewJittered; /* 192 inverse(GL.GetGPUProjectionMatrix(cam.projectionMatrix, true)): depth -> view pos */
    RtMatrix4 worldToClip;        /* 256 viewToClip * worldToView (unjittered)                                          */
    RtMatrix4 prevWorldToClip;    /* 320 last frame's worldToClip (unjittered): our camera motion vectors               */
    RtMatrix4 prevWorldToView;    /* 384 last frame's worldToView: the RR depth delta                                   */
    RtFloat4  cameraPos;          /* 448 xyz world camera position                                                      */
    RtFloat4  cameraDelta;        /* 464 xyz = previous position - current position (RR cameraPositionDelta)            */
    RtFloat4  sunDir;             /* 480 xyz unit, surface -> light (-LightObject.transform.forward), w = angular radius rad */
    RtFloat4  sunColor;           /* 496 rgb linear _LightColor (game is gamma space: (color x intensity).linear), w = 1 if lit */
    RtFloat4  sh[7];              /* 512 _SHAr _SHAg _SHAb _SHBr _SHBg _SHBb _SHC from AmbientLight.SetSH (before zeroing) */
    RtUInt4   size;               /* 624 x = W, y = H (render size), z = GI trace width (W or (W+1)/2), w = frameIndex   */
    RtUInt4   mode;               /* 640 x = RT_CF_* flags, y = RT_DEBUG_* view, z = checkerboard origin (frameIndex&1), w = seed */
    RtUInt4   knobs;              /* 656 x = GI rays per pixel 1..4, y = AO rays (0 = from the GI ray), z = RT_SUNAPPLY_*,
                                   *     w: bits 0..7 RR debug viewport (debug view 11 only: 0 = overview, n = viewport n-1),
                                   *     bits 8..11 GI bounces (RT_GI_BOUNCES: 0 or 1 = single bounce, 2..4 = multi-bounce kernels),
                                   *     bits 12..31 light shafts (RT_KNOBS_W_SHAFT_*): 12..19 shaft row count, 20..21
                                   *     volume resolution code, 22..23 map size code, 24..31 shadow strength x 255 */
    RtFloat4  jitter;             /* 672 xy = RR jitter (NDC), zw = TemporalAntialiasing.jitterPixelSpace as is           */
    RtFloat4  trace;              /* 688 x = GI max ray m, y = sun max ray m, z = normal bias m, w = extra bias per m of view distance */
    RtFloat4  gi;                 /* 704 x = GI strength, y = AO radius m, z = AO strength 0..1, w = sky (miss) scale    */
    RtFloat4  gi2;                /* 720 x = sky-at-hit scale, y = GI max view distance m, z = max radiance, w = fade width m */
    RtFloat4  sun;                /* 736 x = sun-at-hit scale, y = sun shadow strength 0..1, z = ray tMin m, w = AO from material occlusion 0/1 */
    /* ---- lights, ray masks, foliage, dynamic objects ---- */
    RtUInt4   lights;             /* 752 x = light count (0..RT_MAX_LIGHTS), y = lamp samples per GI hit (0..2), z = base row = slot x RT_MAX_LIGHTS,
                                   *     w = bits 0..7 debug view 13 mode (1 = direct lamp value), bits 8..28 the stochastic light-shadow
                                   *     tier (RT_LIGHTS_W_*: row count, rays per pixel, history cap, checkerboard); 0 = off;
                                   *     bit 29 = RT_LIGHTS_W_SUNSHAFT (1.3 "sun-shafts"); bit 30 =
                                   *     RT_LIGHTS_W_SHAFT_MERGE (1.3 "shafts-merge"); bit 31 = 0 */
    RtFloat4  lamp;               /* 768 x = lamp bounce strength, y = lamp shadow ray end bias m, z = max lamp radiance per sample, w = indoor factor strength 0..1 */
    RtUInt4   masks;              /* 784 instance masks (RtRays): x = sun + sun-at-hit, y = GI, z = AO, w = lamp; x == 0 -> RT_INSTANCE_MASK (0xFB) for all */
                                 /* x bits 0..7 = the primary sun ray (RT_RAY_SUN); bits 8..15 = extra bits the sun-at-hit rays
                                    (RT_RAY_SUNHIT) see as well: (x | x >> 8) & 0xFF. 0 there = both kinds use the same mask. */
    RtUInt4   ray;                /* 800 x = RT_RF_* bits; y = RT_GLASS_* word (0 = glass ignored by every ray);
                                   *     z bits 0..15 = the host's "Leaf ray test" knob (C# RtRays, no shader reads it), bits 16..31 = 0
                                   *     (16..24 were allocated to the 1.3 GI bounce budget, dropped: reserved, unused);
                                   *     w = GI leaf range (float bits) */
    RtFloat4  foliage;            /* 816 x = opacity scale, y = opacity min, z = opacity max, w = leaf distance m (0 = no limit:
                                   *     Rays.hlsli RtRaySeesLeaves) */
    RtFloat4  dyn;                /* 832 x = first-person motion depth m (0.7), y = TLAS rebuild every N frames (0 = only on request;
                                   *     Dynamic.cpp), z > 0.5 = rebuild the TLAS this frame (host request), w = denoiser resolution
                                   *     scale (0 = full) */
    RtUInt4   reserved0;          /* 848 x = indoor blend matching the game (asuint 1/AmbientBlur); y = history-reset hint rows
                                   *     (0..8) submitted right after the lights.x light rows (RtSubmitLights count = lights.x + y), z bits 0..7 = hint
                                   *     mode bits (0 = 3; 1 = motion off screen, 2 = depth delta 1000 m, 4 = material type 3), z bits 8..15 =
                                   *     the sun-shaft word (1.3 "sun-shafts", RT_SUNSHAFT_*; 0 = none), z bits 16..31 =
                                   *     the area-shadow records (RT_AREA_*, see there); prepare.hlsl: a pixel inside a hint
                                   *     sphere (pos, range) loses its denoiser history (FSR RR has no reactive-mask input); w = direct-shadow rows
                                   *     (0..16) submitted after the hint rows (RtSubmitLights count = lights.x + y + w), each flagged
                                   *     RT_LIGHTF_DIRECT: CSComposite takes the ray-traced shadow out of that light's direct term (Lights.hlsli) */
    RtFloat4  reserved1;          /* 864 "game match" (composite.hlsl): x = strength 0..1 (0 = off), y = darkest ratio, z = brightest
                                   *     ratio, w = tint 0..1 */
} RtFrameConstants;               /* 880 */

/* One frame, submitted by C# in OnPreRender of the FPS camera (main thread) into ring[slot]; read by the three events. */
typedef struct RtFrameParams {
    uint32_t structSize;          /*  0 sizeof(RtFrameParams) = 944                                                      */
    uint32_t flags;               /*  4 RT_FF_*                                                                         */
    uint32_t width, height;       /*  8 render size (= every input's size)                                              */
    void*    texDepth;            /* 16 ID3D11Texture2D* RFloat RT (Blit of _CameraDepthTexture). Required              */
    void*    texGBuffer0;         /* 24 ID3D11Texture2D* or NULL. NULL = C# already CopyTexture'd into RT_SHARED_GBUFFER0 */
    void*    texGBuffer1;         /* 32 same, RT_SHARED_GBUFFER1                                                        */
    void*    texGBuffer2;         /* 40 same, RT_SHARED_GBUFFER2                                                        */
    void*    texColor;            /* 48 ID3D11Texture2D* ARGBHalf RT or NULL. Non-NULL: native copies it into RT_SHARED_COLOR at
                                   *    FRAME_END and back after the composite. NULL = C# copies CameraTarget <-> the external itself */
    void*    texIndoor;           /* 56 ID3D11Texture2D* ARGBHalf owned RT, or NULL (C# copied into RT_SHARED_INDOOR, or RT_FF_INDOOR off) */
    RtFrameConstants gpu;         /* 64 880 bytes                                                                       */
} RtFrameParams;                  /* 944 */

/* RT_CF_* : RtFrameConstants.mode.x (shader-visible) */
#define RT_CF_CHECKERBOARD   0x01u
#define RT_CF_SUN            0x02u
#define RT_CF_GI             0x04u
#define RT_CF_NO_DENOISER    0x08u
#define RT_CF_SUN_AT_HIT     0x10u  /* GI hit radiance includes the sun with a shadow ray */
#define RT_CF_MV_FLIP_Y      0x20u  /* debug switch: negate motion.y (verify with the RR debug view) */
#define RT_CF_DEPTH_SIGN     0x40u  /* debug switch: write +|z| instead of the signed (negative) Unity view z */
#define RT_CF_SH_GAMMA       0x80u  /* the frame is in gamma space (EFT): GI stays linear, CSComposite writes albedo x LinearToGammaSpace(GI) (C#: from activeColorSpace) */
#define RT_CF_LAMPS          0x0100u /* lamp bounce at GI hits                                                               */
#define RT_CF_LAMPS_ONLY     0x0200u /* debug: GI keeps only the lamp term (sky, sun-at-hit = 0)                             */
#define RT_CF_INDOOR         0x0400u /* sky terms x (1 - gLamp.w x InIndoor.a)                                               */
#define RT_CF_MATCH_FRAME    0x0800u /* frame-relative game-match bound: the added light is at most (reserved1.z - 1) x the
                                        game's own lit colour per channel and never negative (hideout / Hideout Siege rows of C#
                                        RtCalibMaps); the ambient-based bound, its tint and specular occlusion are off with it  */
#define RT_CF_FP_MOTION      0x1000u /* first-person motion fix in CSPrepare (pixels nearer than 0.7 m: motion 0)            */
#define RT_CF_HUE_TOE        0x2000u /* set by native (C# leaves it 0): CSComposite's gamma keeps the hue in its toe
                                        (default on; rt\debug-composite-hue.txt "0" = off)                                    */
#define RT_CF_AO_POST        0x4000u /* set by native: AO multiplies after the gamma curve as ao^(1/2.4) (default on;
                                        rt\debug-composite-ao.txt "0" = off)                                                  */
#define RT_CF_REFL           0x8000u /* CSTraceRefl traces, CSComposite replaces the game's reflection term. Native clears
                                        it for a frame without RtSubmitReflection data or without the game's cubemap copy */
#define RT_CF_VIEW_SCOPE     0x00100000u /* 1.3 "scope-view": bit 20, set by native for view 1 (the scope) only; C# leaves it 0 */
#define RT_CF_LOOK           0x00010000u /* 1.5: "Lighting look" bound (GameMatch.hlsli) replaces the 1.4 bound;
                                            reserved1 = f16 pairs (env | characters); C# sets it on the main view only      */
#define RT_CF_LOOK_FLOOR     0x00020000u /* 1.5: readability floor in dark places (with RT_CF_LOOK)                         */
/*      bits 18..19 and 21..31: unused                                                                                     */

/* RT_RF_* (RtFrameConstants.ray.x): ray kinds that resolve non-opaque triangles stochastically (else they cull them) */
#define RT_RF_SUN     0x01u   /* primary sun shadow ray */
#define RT_RF_GI      0x02u
#define RT_RF_AO      0x04u
#define RT_RF_SUNHIT  0x08u   /* sun shadow ray from a GI hit */
#define RT_RF_LAMP    0x10u   /* lamp shadow ray from a GI hit */

/* Glass: RtFrameConstants.ray.y. Glass = non-opaque triangles whose material row carries RT_MAT_GLASS.
 * A ray kind treats a glass candidate as glass only when (a) the kind resolves non-opaque triangles at all (its RT_RF_* bit,
 * the leaf distance and the GI leaf range; elsewhere every non-opaque triangle is culled, so glass is transparent) and
 * (b) its bit is set in RT_GLASS_KINDS; then it stops there with probability 1 - T x (1 - o_row) (T = the transmission
 * below, o_row = the row's glass opacity), else passes. A kind without its RT_GLASS_KINDS bit passes every glass
 * candidate. Glass outside doors / fixtures is in its own instances (RT_MASK_GLASS): kinds whose mask lacks the bit never
 * meet it (zero cost). ray.y = 0: glass ignored everywhere. */
#define RT_GLASS_KINDS_MASK   0x000000FFu   /* bit (1 << RT_RAY_*): sun 0, GI + reflections 1, AO 2, sun-at-hit 3, lamp 4 */
#define RT_GLASS_T_SHIFT      16u           /* bits 16..31: transmission T x 65535 (clear glass; 0.85 default)           */

/* light types (RtLightDesc.typeFlags bits 0..7) and flags (bits 8..31) */
#define RT_LIGHT_POINT 0u
#define RT_LIGHT_SPOT  1u
#define RT_LIGHT_RECT  2u     /* AreaLight: one-sided along dir, half extents sizeA (tangent) x sizeB (bitangent = dir x tangent) */
#define RT_LIGHT_TUBE  3u     /* TubeLight: segment centre +- sizeA x tangent, radius sizeB */
#define RT_LIGHTF_SHADOW   0x100u   /* trace a shadow ray (currently always set) */
#define RT_LIGHTF_DYNAMIC  0x200u   /* a row of C#'s dynamic-light registry (muzzle / explosion / flare / ...); kernels ignore it */
#define RT_LIGHTF_HINT     0x400u   /* a history-reset hint row (after the gLights.x light rows; see reserved0 y/z), never a light */
/*      0x800u = RT_LIGHTF_LINEAR (internal: Lights.hlsli)                                                                 */
#define RT_LIGHTF_DIRECT   0x1000u  /* a direct-shadow row (after the hint rows, count reserved0.w): the game's own light (pos, range,
                                       color = _LightColor as the game sends it, dir, cosOuter, tangentOct = spot right axis), sizeA = emitter
                                       radius (0 = hard), boxX = shadow-ray end bias m, boxY = blend weight 0..1, cookie = stable id or 0 (the
                                       shadow uses Unity's default spot cookie) */
#define RT_LIGHTF_DIRECT_MANY 0x2000u /* a stochastic light-shadow row (after the exact RT_LIGHTF_DIRECT rows; count in lights.w
                                       bits 8..15). Same fields as a RT_LIGHTF_DIRECT row, except: boxY = weight w = (1 - the game's
                                       own shadow strength) x the enter / leave fade, cookie = the light's stable id (must not be 0:
                                       the filter drops a pixel's history when its dominant light changes). Each pixel adds the
                                       game term B of every row, traces rays to a few of them and turns the result into a shadow
                                       fraction f, which our own filter denoises; the composite takes saturate(f) x sum(w B) out. */
#define RT_DIRECT_MAX         16u   /* exact rows (reserved0.w) at most */
#define RT_DIRECT_MANY_MAX    64u   /* stochastic rows at most */
/* RtFrameConstants.lights.w, the stochastic tier (bits 0..7 stay the debug view 13 mode): */
#define RT_LIGHTS_W_MANY_SHIFT 8u   /* bits 8..15: stochastic row count 0..RT_DIRECT_MANY_MAX (0 = tier off) */
#define RT_LIGHTS_W_RAYS_SHIFT 16u  /* bits 16..19: rays per pixel 1..3 (0 = 1): the strongest (rays - 1) lights at a pixel are
                                       traced exactly, one ray picks among the rest by their share of sum(w B) */
#define RT_LIGHTS_W_HIST_SHIFT 20u  /* bits 20..27: history cap of the temporal filter, frames 2..64 (0 = 16) */
#define RT_LIGHTS_W_MANY_CB    0x10000000u   /* bit 28: checkerboard - each frame only half the 8x8 pixel groups trace their stochastic rays
                                              (alternating); the others keep their history: about half the ray cost, slower to settle.
                                              Bit 29 = RT_LIGHTS_W_SUNSHAFT (1.3), bit 30 = RT_LIGHTS_W_SHAFT_MERGE (1.3), bit 31 = 0. */
#define RT_LIGHTS_W_MANY(w)    (((w) >> RT_LIGHTS_W_MANY_SHIFT) & 0xFFu)

/* ---- area-light shadows (feature string "area-shadows"; C# sends none of this to a DLL without it) ---------------
 * The game draws its AreaLight panels (Labs ceiling lights) after our composite, at CameraEvent.AfterImageEffectsOpaque.
 * For up to RT_AREA_MAX of them C# sends a "record" of two rows; list B (inside stage RT_STAGE_DIRECT) computes the part of
 * each panel's light that is in shadow, and the second apply point (render event RT_EVENT_AREA_APPLY, C#: first buffer at
 * CameraEvent.BeforeForwardAlpha, after every area-light buffer) takes it out of the colour:
 *     colour = max(colour - f x sum_i w_i B_i, 0)
 * B_i = exactly what the game's Hidden/AreaLight pass added for panel i (LTC diffuse + specular x clip box x ShadowCube x
 * (1 - inverted cube)), f = the luminance-weighted shadowed fraction (ray-traced, ratio estimator, our own temporal + spatial
 * filter). Pixels that see every listed panel completely are not changed. No game state is changed.
 * Placement: the records follow the light-shadow rows of (first row = lights.z-relative index lights.x + reserved0.y +
 * reserved0.w + stochastic rows; Lights.hlsli RtAreaFirst()), 2 rows per record (main row, then its extension row), count
 * in reserved0.z bits 16..23. Rows of later features start after them (Lights.hlsli RtAreaRowsEnd()).
 * reserved0.z: bits 0..7 = the history-reset hint mode (prepare.hlsl reads z & 0xFF), bits 8..15 = the sun-shaft word (1.3
 *              "sun-shafts", RT_SUNSHAFT_*; 0 = no sun shafts),
 *              bits 16..23 = area record count (0..RT_AREA_MAX; 0 = off), bits 24..26 = panels traced exactly per pixel
 *              (0..4; the rest share one weighted pick), bit 27 = checkerboard (each frame half the 8x8 pixel groups trace,
 *              alternating), bits 28..31 = history cap / 4 (0 = RT_AREA_HIST_DEFAULT frames).
 * Main row (RT_LIGHT_RECT | RT_LIGHTF_SHADOW | RT_LIGHTF_AREA_DIRECT), one per AreaLight (not m_Spot, not m_Shadows, not
 *   ambient / negative, no ShadowRendererToDraw):
 *   pos = transform.position; dir = transform.forward; tangentOct = transform.right (RtPackSnorm16x2(RtOctEncodeSigned));
 *   sizeA = 0.5 x length x size (half extent along right), sizeB = 0.5 x size (along up = cross(dir, right));
 *   range = m_ClipBoxSize.z, boxX = 0.5 x m_ClipBoxSize.x, boxY = 0.5 x m_ClipBoxSize.y (after CalculateSize), hardness = m_Hardness;
 *   color = m_Color x m_Intensity (the game's _LightColor, gamma space, as is);
 *   cosOuter = weight w = fade x the "strength" setting (0..1; 0 = the record does nothing);
 *   cosInner = shadow-ray end bias in m (0 = RT_AREA_END_BIAS_DEFAULT); cookie = stable id (non-zero).
 * Extension row (typeFlags = RT_LIGHTF_AREA_EXT | RT_AREA_EXT_*), the game's light-limiting boxes as boxes (centre c, unit axes
 *   X = cross(F, U) (game plane 3), U = transform.up, F = transform.forward of the cube's transform, half sizes
 *   h = 0.5 x lossyScale (x along X, y along U, z along F)); inside = |dot(P - c, axis)| < h per axis:
 *   ShadowCube (RT_AREA_EXT_CUBE):        pos = c, dir = h, range = ShadowFeather, tangentOct = oct(F), boxY = psi(F, U);
 *   InvertedShadowCube (RT_AREA_EXT_INVCUBE): color = c, sizeA / sizeB / boxX = h.x / h.y / h.z, cosOuter = InvertedShadowFeather,
 *                                         cookie = oct(F), hardness = psi(F, U);
 *   cosInner = m_SpecularScale; RT_AREA_EXT_SPECULAR = m_Specular (the SPECULAR pass variant). oct(v) = RtPackSnorm16x2(RtOctEncodeSigned(v))
 *   (only in uint fields: a packed oct value can be a NaN bit pattern). psi(F, U) = atan2(dot(U, b), dot(U, t)) in radians, a plain
 *   float, with (t, b) = the Duff et al. 2017 basis of the exact unit F (Bindings.hlsli RtBasis: s = F.z >= 0 ? 1 : -1,
 *   a = -1 / (s + F.z), k = F.x F.y a, t = (1 + s F.x^2 a, s k, -s F.x), b = (k, s + F.y^2 a, -F.y)); native rebuilds
 *   U = cos(psi) t + sin(psi) b from the decoded F and re-orthogonalises it.
 *   Mask per box (the game's SHADOWCUBEPLANES): prod over the 6 planes of smoothstep(saturate((h - |d| + 1e-4 + F) / (2F))),
 *   d = the signed distance along each axis (both signs = two planes); inverted box: 1 - that product. */
#define RT_LIGHTF_AREA_DIRECT 0x8000u      /* main row of an area-shadow record */
#define RT_LIGHTF_AREA_EXT    0x02000000u  /* extension row of an area-shadow record (never a light by itself) */
#define RT_AREA_EXT_CUBE      0x00010000u  /* extension row: the ShadowCube box is valid */
#define RT_AREA_EXT_INVCUBE   0x00020000u  /* extension row: the InvertedShadowCube box is valid */
#define RT_AREA_EXT_SPECULAR  0x00040000u  /* extension row: the panel draws its specular term (m_Specular) */
#define RT_AREA_MAX           48u          /* records at most (96 rows) */
#define RT_AREA_COUNT_SHIFT   16u          /* reserved0.z bits 16..23 */
#define RT_AREA_EXACT_SHIFT   24u          /* reserved0.z bits 24..26 */
#define RT_AREA_CB            0x08000000u  /* reserved0.z bit 27 */
#define RT_AREA_HIST_SHIFT    28u          /* reserved0.z bits 28..31: history cap / 4 */
#define RT_AREA_HIST_DEFAULT  20u
#define RT_AREA_END_BIAS_DEFAULT 0.06f
#define RT_AREA_COUNT(z)      (((z) >> RT_AREA_COUNT_SHIFT) & 0xFFu)
#define RT_HINT_MODE_MASK     0xFFu        /* reserved0.z bits the hint mode uses */
/* Debug views (mode.y), drawn at RT_EVENT_AREA_APPLY on frames with area records (they replace the colour there):
 * 24 = the deficit x 4 (what is taken out), 28 = sum_i w_i B_i (the game's own panel light, unshadowed), 29 = the filtered
 * shadowed fraction f (grey; red = no value yet). */
#define RT_DEBUG_AREA_DEFICIT 24u
#define RT_DEBUG_AREA_B       28u
#define RT_DEBUG_AREA_F       29u
/* RT_EVENT_AREA_APPLY = 0x740A, data = (void*)slot of the frame: C# blits the camera target into params.texColor right before
 * it and back right after it (as at FRAME_END). Native copies texColor into RT_SHARED_COLOR, runs list D (CSAreaApply) on the
 * GPU, D3D11 waits for it, copies back. A frame without area records (or whose list B did not run the area pass) does
 * nothing: C# adds the buffer only on frames with records. */
#define RT_EVENT_AREA_APPLY   0x740A
/* ---- the area-light lookup tables (feature string "area-lut"; additive inside API 3) ----------------------------------
 * The DLL ships no copy of the game's area-light lookup tables. The host reads them from the running game once per session
 * (the three 64x64 RGBA half-float tables its area-light pass samples: [table][texel y * 64 + x][rgba]; table 0 = inverse LTC
 * matrix, diffuse (m00, m02, m11, m20); 1 = inverse LTC matrix, GGX (same layout); 2 = (diffuse amplitude, GGX amplitude,
 * GGX Fresnel, 0)) and hands them over with RtSetAreaLut before its first area-shadow record. Until then the area pass does
 * not run (records are accepted and ignored, RT_EVENT_AREA_APPLY leaves the colour as it is).
 * Returns 0 = stored (or the same data again), -RT_STATUS_BAD_PARAMS (-22) = data NULL or bytes != RT_AREA_LUT_BYTES,
 * -2 = different data after tables were already stored (ignored: the first tables stay for the process). */
#define RT_FEATURE_AREA_LUT   "area-lut"
#define RT_AREA_LUT_SIZE      64u
#define RT_AREA_LUT_BYTES     (3u * RT_AREA_LUT_SIZE * RT_AREA_LUT_SIZE * 4u * 2u)   /* 98304 */
/* ---- the default spot cookie of the light shafts (feature string "shaft-cookie"; additive inside API 3) ----------------
 * The DLL ships no copy of the game's default spot cookie (the texture its volumetric lights use for a spot lamp without a
 * cookie of its own). The host reads it from the running game once per session and hands it over with RtSetShaftCookie
 * before its first RT_LIGHTF_SHAFT row: format RT_SHAFT_COOKIE_FMT_A8 = width x height bytes, one per texel (the cookie value
 * the game's shader samples, 0..255), row y at byte offset y x width, row 0 = v 0 (Unity's row order); mip 0 only; sides
 * 1..RT_SHAFT_COOKIE_MAX. Native samples it bilinear, clamp to edge. Until it arrives the lamp-shaft pass does not run
 * (shaft rows are accepted and ignored; RT_SHARED_SHAFTS stays as it is); the sun-shaft row does not use it.
 * Returns 0 = stored (or the same data again), -RT_STATUS_BAD_PARAMS (-22) = data NULL, a side 0 or > RT_SHAFT_COOKIE_MAX or
 * an unknown format, -2 = different data after a cookie was already stored (ignored: the first stays for the process). */
#define RT_FEATURE_SHAFT_COOKIE  "shaft-cookie"
#define RT_SHAFT_COOKIE_FMT_A8   1u
#define RT_SHAFT_COOKIE_MAX      2048u

/* RtMaterialDesc.flags: opacity of alpha-tested rows (foliage) */
#define RT_MAT_OPACITY_SHIFT 8u
#define RT_MAT_OPACITY_MASK  0x0000FF00u  /* opacity x 255; 0 on an alpha-tested row = 128 (0.5). Opaque rows: ignored (a = 1) */
#define RT_MAT_GLASS         0x00000001u  /* a glass row of a RT_SUB_GLASS submesh. RT_MAT_OPACITY = the glass's
                                           * own opacity o_row (0 = clear pane, 255 = drawn opaque by the game, e.g.
                                           * "City_glass5_opaque"). Native writes Materials[row].a = 2 + o_row (a >= 2 marks
                                           * glass; leaf rows stay <= 1). rgb = what a ray that stops on the glass sees. */

/* RtInstanceUpdate.flags */
#define RT_UPD_TRANSFORM 0x1u
#define RT_UPD_MASK      0x2u

/* GI bounce count: RtFrameConstants.knobs.w bits 8..11 (0 or 1 = single bounce, clamped to RT_GI_BOUNCES_MAX). C# writes
 * the RT_GI_BOUNCES_SHIFT-shifted "Bounces" setting only when it is > 1, so a single bounce leaves knobs.w = 0. */
#define RT_GI_BOUNCES_SHIFT   8u
#define RT_GI_BOUNCES_MAX     4u
#define RT_GI_BOUNCES(w)      ((((w) >> RT_GI_BOUNCES_SHIFT) & 0xFu) < 1u ? 1u : (((w) >> RT_GI_BOUNCES_SHIFT) & 0xFu) > RT_GI_BOUNCES_MAX ? RT_GI_BOUNCES_MAX : (((w) >> RT_GI_BOUNCES_SHIFT) & 0xFu))
#define RT_KNOBS_W_RRVIEW_MASK 0xFFu

/* ---- light shafts (ABI v3: new values only) -------------------------------------------------------------------
 * RT_LIGHTF_SHAFT rows: the game's VolumetricLight (Sandbox/VolumetricLight) of a point or spot lamp, drawn by us with the
 * game's own maths (single-scatter march, same step count, Bayer dither, half-resolution depth rule, cone / sphere bounds,
 * attenuation, cookie, Henyey-Greenstein phase, extinction, raw gamma colour) and a ray-traced visibility term. They follow
 * every earlier row block: lamps | hints | exact | stochastic | area records | shafts (Lights.hlsli
 * RtShaftFirst()). Row count: knobs.w bits 12..19 (0..RT_SHAFT_MAX, clamped to the slot's rows). Fields per row:
 *   pos = light position, range = light.range, color = light.color x light.intensity (raw gamma, = the game's _LightColor)
 *   x the enter / leave fade w (C# scales the game's own draw by 1 - w, and skips it at w = 1);
 *   typeFlags = RT_LIGHT_POINT or RT_LIGHT_SPOT | RT_LIGHTF_SHAFT | (cookie tile + 1) << 16 (0 = the renderer's default
 *   spot cookie; the only value in 1.2);
 *   dir = transform.forward (spot), cosOuter = cos((spotAngle + 1) / 2) (= _CosAngle, the volume cone), cosInner =
 *   cos(spotAngle / 2) (the cookie projection), tangentOct = transform.right (RtPackSnorm16x2(RtOctEncodeSigned));
 *   point: dir 0, cosOuter = cosInner = -1, tangentOct 0;
 *   sizeA = ScatteringCoef, sizeB = ExtinctionCoef, boxX = MieG, boxY = SampleCount (1..64, as a float);
 *   hardness = start gap of the visibility rays in metres (the lamp's own housing); cookie = the stable light id (non-zero). */
#define RT_LIGHTF_SHAFT          0x4000u
#define RT_SHAFT_MAX             16u
#define RT_SHAFT_COOKIE_SHIFT    16u    /* typeFlags bits 16..23: cookie tile + 1 (0 = default spot cookie) */
#define RT_KNOBS_W_SHAFT_SHIFT   12u    /* bits 12..19: shaft row count 0..RT_SHAFT_MAX (0 = feature off this frame) */
#define RT_KNOBS_W_SHAFT_RES_SHIFT 20u  /* bits 20..21: 0 = half resolution (W/2 x H/2, the game's FSR setting), 1 = quarter
                                           (W/4 x H/4), 2 = reserved (C# sends no rows at the game's Full setting),
                                           3 = half + test probe (a = the half-resolution depth replica instead of 1; test tools only) */
#define RT_KNOBS_W_SHAFT_MAP_SHIFT 22u  /* bits 22..23: visibility map size per light: 0 = 512 (spot 512^2, point 6 x 170^2),
                                           1 = 256, 2 = 1024 (at most 4 lights), 3 = 384 */
#define RT_KNOBS_W_SHAFT_STR_SHIFT 24u  /* bits 24..31: shadow strength x 255 (vis x s + 1 - s per march step; 255 = full) */
#define RT_KNOBS_W_SHAFTS(w)     (((w) >> RT_KNOBS_W_SHAFT_SHIFT) & 0xFFu)
#define RT_DEBUG_SHAFTS          23u    /* debug view (mode.y): the shafts texture x 4, nearest */

/* RT_SUNAPPLY_* : knobs.z */
#define RT_SUNAPPLY_OFF       0u
#define RT_SUNAPPLY_MULTIPLY  1u    /* mask *= vis (keeps the game's character/foliage shadows) - default */
#define RT_SUNAPPLY_REPLACE   2u    /* mask = vis (characters lose their sun shadows: not in the RT scene) */
/* 1.5: mode 3 = "RT edges lead" (composite.hlsl CSSunApplySelect, optional kernel; missing = CSSunApply,
 * which treats the word as MULTIPLY). knobs.z bits 0..3 mode, 4..7 select band px (<= 12), 8..15 game blur K x 8 (px at the
 * cascade far edge), 16..25 cascade-0 far edge x 10 (m), 26..31 shadow distance / 4 (m). Output layout: a = 1 - (1 - s) v,
 * rgb = s v / a (UI/Default premultiplied blit: mask = v * lerp(game, 1, s)); s = 0 is the MULTIPLY layout bit for bit. */
#define RT_SUNAPPLY_SELECT    3u
#define RT_SUNAPPLY_MODE_MASK 0xFu

/* Scene hand-over (main thread). Indices are global in the order added; every list is cleared by RtSceneBegin. */
typedef struct RtMeshDesc {
    void*    vertexBuffer;        /*  0 ID3D11Buffer* of the POSITION stream (Mesh.GetNativeVertexBufferPtr(stream)); AddRef'd by
                                   *    RtSceneAddMeshes, Released after the build or by RtSceneBegin. NULL = CPU mesh (internal) */
    void*    indexBuffer;         /*  8 ID3D11Buffer* (Mesh.GetNativeIndexBufferPtr()), AddRef'd likewise                  */
    int32_t  vertexCount;         /* 16                                                                                 */
    int32_t  vertexStride;        /* 20 GetVertexBufferStride(stream)                                                   */
    int32_t  positionOffset;      /* 24 GetVertexAttributeOffset(Position)                                              */
    int32_t  positionFormat;      /* 28 RT_POS_*                                                                        */
    int32_t  indexFormat;         /* 32 0 = UInt16, 1 = UInt32                                                          */
    int32_t  firstSubmesh;        /* 36 into the RtSubmeshDesc list                                                     */
    int32_t  submeshCount;        /* 40 >= 1 (kept triangle submeshes only; they become BLAS geometries in this order)   */
    uint32_t flags;               /* 44 0                                                                               */
} RtMeshDesc;                     /* 48 */
#define RT_POS_FLOAT32 0          /* 3 floats read                                                                      */
#define RT_POS_FLOAT16 1          /* 3 halves read (dim 3 or 4)                                                         */

typedef struct RtSubmeshDesc {
    int32_t  indexStart, indexCount, baseVertex;  /* Mesh.GetSubMesh(k) */
    uint32_t flags;               /* RT_SUB_*                                                                           */
} RtSubmeshDesc;                  /* 16 */
#define RT_SUB_ALPHA_TESTED 0x1u  /* built as non-opaque geometry: rays with RAY_FLAG_CULL_NON_OPAQUE skip it            */
#define RT_SUB_GLASS        0x2u  /* always together with RT_SUB_ALPHA_TESTED; informational (Geometries[].flags), the
                                     kernels tell glass by the material row (RT_MAT_GLASS)                                   */

typedef struct RtMaterialDesc { float r, g, b; uint32_t flags; } RtMaterialDesc;  /* 16: linear mean albedo (1x1 mip x tint) */

typedef struct RtInstanceDesc {
    float    transform[12];       /*  0 rows 0..2 of Unity localToWorldMatrix, row-major (m00 m01 m02 m03 m10 ...) = D3D12 Transform[3][4] */
    int32_t  meshIndex;           /* 48                                                                                 */
    int32_t  firstMaterial;       /* 52 submeshCount consecutive RtMaterialDesc entries, one per kept submesh            */
    uint32_t mask;                /* 56 RT_MASK_*                                                                       */
    uint32_t flags;               /* 60 RT_INST_*                                                                       */
} RtInstanceDesc;                 /* 64 */
/* instance masks: every instance carries exactly one category bit (D3D12 includes an instance when (inst & ray) != 0) */
#define RT_MASK_WORLD     0x01u
#define RT_MASK_FIXTURE   0x02u   /* lamp fixtures (default rays use 0xFF & ~RT_MASK_RESERVED; lamp rays exclude it) */
#define RT_MASK_RESERVED  0x04u   /* same bit as RT_MASK_GLASS (the default ray mask 0xFB excludes it) */
#define RT_MASK_GLASS     0x04u   /* glass submeshes of WORLD renderers, split into instances of their own (door / fixture
                                     glass stays inside its DOOR / FIXTURE instance as RT_SUB_GLASS geometry) */
#define RT_MASK_FOLIAGE   0x08u   /* trees / bushes (SpeedTree GOs and terrain trees) */
#define RT_MASK_CHARACTER 0x10u   /* character proxies */
#define RT_MASK_DOOR      0x20u   /* door parts */
#define RT_MASK_LOCAL     0x40u   /* the player's own view model and body, and held-light casters (skin slots shown with this
                                     mask); never in a default ray mask or a sun mask: the host adds it to the GI, AO and lamp masks */
#define RT_MASK_SUNLESS   0x80u   /* world geometry on the game's "CullingMask" layer (21), which the game's sun light
                                     skips (cullingMask 0xFFD7FFFF: no sun shadow, no sun light). Seen by GI / AO / lamp / sun-at-hit
                                     rays like WORLD; the primary sun ray only when the host puts the bit into masks.x bits 0..7 */
#define RT_MASK_FX        0x80u   /* unused name; shares the bit with RT_MASK_SUNLESS (an FX category would need another bit) */
#define RT_INST_CULL_BACK 0x1u    /* terrain only: no TRIANGLE_CULL_DISABLE; every other instance is two-sided            */
/*      0x2u = RT_INST_SKIN_SLOT (skinned characters, see the end of this file): a skin slot row, also back-face culled      */

typedef struct RtStats {
    uint32_t structSize;          /* in: sizeof(RtStats) = 200                                                          */
    int32_t  status;
    uint32_t framesRendered;      /* FRAME_END events completed                                                         */
    uint32_t lastFrameIndex;
    float    gpuMs[RT_STAGE_COUNT];    /* last resolved frame (3 frames late), -1 = n/a                                  */
    float    gpuMsAvg[RT_STAGE_COUNT]; /* mean of the last 60 resolved frames                                            */
    float    renderThreadMs;      /* CPU time of the three events of the last frame                                     */
    float    sceneBuildMs;
    uint32_t sceneInstances, sceneBlas, sceneTriangles, sceneSkipped;
    float    vramUsedMB, vramBudgetMB;          /* process, DXGI QueryVideoMemoryInfo LOCAL                               */
    float    sceneMB, rrMB, texturesMB, peakBuildMB;
    uint32_t width, height;
} RtStats;                        /* 200 */

/* ---- lights and instance updates (all members 4 bytes, no padding) --------------------------------------------- */
typedef struct RtLightDesc {          /* Stride 80 = the HLSL RtLightGpu row. World space, metres. */
    float    pos[3];                  /*  0 */
    float    range;                   /* 12 point/spot: Unity range; AdvancedLight: Radius; tube: m_Range + m_Radius + 0.5(m_Length - m_Radius);
                                       *    rect: clip box depth (GetFrustumBounds().size.z) */
    float    color[3];                /* 16 gamma space as the game stores it: color x intensity x fade x type scale, no .linear (the kernel
                                       *    linearises the whole product C·I·falloff·N·L) */
    uint32_t typeFlags;               /* 28 RT_LIGHT_* | RT_LIGHTF_* */
    float    dir[3];                  /* 32 spot axis / rect normal (unit); point/tube: 0 */
    float    cosOuter;                /* 44 spot: cos(spotAngle/2); else -1 */
    float    cosInner;                /* 48 spot: cos(innerSpotAngle/2); else -1 */
    float    sizeA;                   /* 52 point/spot: source radius for soft shadow rays (0.05 default); rect: half width; tube: half length */
    float    sizeB;                   /* 56 rect: half height; tube: radius; else 0 */
    uint32_t tangentOct;              /* 60 rect/tube axis: RtPackSnorm16x2(RtOctEncodeSigned(tangent)) (low 16 = x); else 0 */
    float    boxX;                    /* 64 rect: clip box half size along tangent (m); else 0 */
    float    boxY;                    /* 68 rect: clip box half size along bitangent (m); else 0 */
    float    hardness;                /* 72 rect: _Hardness of the clip-box edge fade; else 0 */
    uint32_t cookie;                  /* 76 stable light id across frames, 0 = none (C#: static lamp index + 1, dynamic lights
                                       *    0x80000000 | slot handle). Keys the light grid's visibility history (Lights.hlsli
                                       *    RtLgKey); rows without one are keyed by position. Spot cookies are folded into the
                                       *    colour by C#, so the field never held a cookie index. */
} RtLightDesc;                        /* 80 */

typedef struct RtInstanceUpdate {     /* one dynamic instance change */
    float    transform[12];           /*  0 rows 0..2 of localToWorld, row-major (as RtInstanceDesc.transform) */
    int32_t  instance;                /* 48 global instance index in the order added (RtSceneAddInstances return value + i) */
    uint32_t mask;                    /* 52 new RT_MASK_* (0 = hidden) when RT_UPD_MASK */
    uint32_t flags;                   /* 56 RT_UPD_* */
    uint32_t reserved;                /* 60 0 */
} RtInstanceUpdate;                   /* 64 */

/* ---- exports ---------------------------------------------------------------------------------------------- */
RT_API int32_t RtGetAbiVersion(void);                                                    /* [M] RT_ABI_VERSION */
/* [M] pluginDir: folder with amd_fidelityfx_loader_dx12.dll + amd_fidelityfx_denoiser_dx12.dll + ToastRT.dll (BepInEx/plugins/SPT-Redstone/rt).
 * The loader is loaded by full path: a bare-name load returns FSR's already-loaded copy, whose folder has no denoiser.
 * agilityDir: folder holding D3D12Core.dll 1.616 (SPT-Redstone/rt/D3D12/), or NULL/"". It is handed to the D3D12 device factory
 * (Windows: ID3D12SDKConfiguration1::CreateDeviceFactory), so the process-wide D3D12 runtime is not changed.
 * Loads the ffx loader (LoadLibraryW, full path) and resolves its 5 entry points. No D3D work. Returns RtStatus. */
RT_API int32_t RtInit(const wchar_t* pluginDir, const wchar_t* agilityDir, uint32_t initFlags);
/*      RtInit returns 0 (OK) on success while RtGetStatus stays RT_STATUS_NOT_INIT until the INIT render event has run:
 *      C# checks RtInit() == 0, then issues RT_EVENT_INIT and polls RtGetStatus. agilityDir with or without trailing '\'. */
RT_API void*   RtGetRenderEventFunc(void);  /* [M] UnityRenderingEventAndData: void (*)(int eventId, void* data) */
/* [M] copy p into ring[slot & 3]. Returns RtStatus (BAD_PARAMS if p->structSize != sizeof). */
RT_API int32_t RtSubmitFrame(int32_t slot, const RtFrameParams* p);
RT_API int32_t RtGetStatus(void);                                                     /* [M] */
RT_API int32_t RtGetStatusText(char* buf, int32_t cap);                              /* [M] why, for notices; returns length */
RT_API void    RtQueryStats(RtStats* out);                                              /* [M] out->structSize must be set */
RT_API int32_t RtNextLogLine(char* buf, int32_t cap);                                      /* [M] 0 = queue empty, else length */
RT_API void    RtSetLogDetail(int32_t on);                                              /* [M] */

/* Frame resources and shared textures (Frame.cpp) */
RT_API int32_t RtPrewarm(int32_t width, int32_t height, uint32_t frameFlags);       /* [M] store; RT_EVENT_PREWARM applies */
RT_API void*   RtGetSharedTexture(int32_t which);   /* [M] ID3D11Texture2D* (RtShared) or NULL before PREWARM/first frame */
RT_API int32_t RtGetSharedGeneration(void);         /* [M] +1 whenever the shared set is (re)created; 0 = none yet        */
RT_API int32_t RtSetAreaLut(const uint16_t* data, uint32_t bytes);   /* [M] copy of the game's area-light lookup tables
                                                                      * (feature "area-lut", see RT_AREA_LUT_BYTES)           */
RT_API int32_t RtSetShaftCookie(const void* data, uint32_t width, uint32_t height, uint32_t format);   /* [M] copy of the game's
                                                                      * default spot cookie (feature "shaft-cookie", see
                                                                      * RT_SHAFT_COOKIE_FMT_A8)                                 */

/* Scene (Scene.cpp). RtSceneBegin..Commit on the main thread (any number of frames apart), then RT_EVENT_BUILD_SCENE. */
RT_API int32_t RtSceneBegin(void);                                                    /* [M] clears lists, Releases held buffers */
RT_API int32_t RtSceneAddMeshes(const RtMeshDesc* meshes, int32_t count);            /* [M] returns first mesh index, <0 error */
RT_API int32_t RtSceneAddSubmeshes(const RtSubmeshDesc* subs, int32_t count);        /* [M] returns first submesh index        */
/* [M] terrain: object-space positions (float3 x vertexCount) + uint32 indices, one implicit opaque submesh. Returns mesh index. */
RT_API int32_t RtSceneAddCpuMesh(const float* positions, int32_t vertexCount, const uint32_t* indices, int32_t indexCount);
RT_API int32_t RtSceneAddMaterials(const RtMaterialDesc* mats, int32_t count);       /* [M] returns first material index       */
RT_API int32_t RtSceneAddInstances(const RtInstanceDesc* inst, int32_t count);       /* [M] returns first instance index       */
RT_API int32_t RtSceneCommit(void);                                                   /* [M] freezes; state -> RT_SCENE_PENDING */
RT_API int32_t RtGetSceneState(void);                                                 /* [M] RtSceneState                       */
enum RtSceneState { RT_SCENE_NONE = 0, RT_SCENE_PENDING = 1, RT_SCENE_BUILDING = 2, RT_SCENE_READY = 3, RT_SCENE_FAILED = -1 };

/* Denoiser (Denoiser.cpp) */
/* [M] key = FFX_API_CONFIGURE_DENOISER_KEY_* value (ffx_denoiser.h); applied on the render thread before the next dispatch,
 * to both contexts. value < 0 = restore the AMD default (ffxQueryDescDenoiserGetDefaultKeyValue). */
RT_API int32_t RtConfigureDenoiser(int32_t key, float value);
RT_API int32_t RtGetProviderName(char* buf, int32_t cap);   /* [M] e.g. "FSR Ray Regeneration - 1.2.1"; "none" before INIT */

/* Lights (Lights.cpp). [M] Copy count lights (clamped to RT_MAX_LIGHTS) into the CPU staging of ring[slot & 3]; the
 * FRAME_BEGIN of that slot moves them to the GPU (rows past count are zeroed). Call in OnPreRender next to RtSubmitFrame.
 * Returns the number accepted, RT_STATUS_BAD_PARAMS (as negative: -22) for count < 0 or lights == NULL with count > 0. */
RT_API int32_t RtSubmitLights(int32_t slot, const RtLightDesc* lights, int32_t count);

/* Dynamic instances (Dynamic.cpp). [M] Stage instance updates (latest per instance wins) until the next FRAME_BEGIN with RT_FF_DYNAMIC
 * applies them (<= RT_MAX_DYN_UPDATES per frame, the rest the frame after). Valid from RtSceneCommit on; RtSceneBegin drops
 * staged updates. Returns the number staged, -22 for bad arguments, -1 if an index is out of range (none staged then). */
RT_API int32_t RtSceneUpdateInstances(const RtInstanceUpdate* u, int32_t count);

/* Reflections (Reflect.cpp): ray-traced reflections. One record per ring slot, copied by native behind the
 * 880 bytes of RtFrameConstants into the slot's constant buffer (Bindings.hlsli gRefl / gRefl2 / gReflK / gSpecOcc at 880..943).
 * Specular occlusion (1.1.0, same ABI v3 struct, formerly zero fields): knobs.z / knobs.w carry floats bit for bit (asuint).
 * With knobs.z > 0 the composite scales the game's own reflection term where ours does not replace it (rough surfaces, or
 * RT_FF_REFL off) by an occlusion factor from the denoised GI and AO (shaders/Refl.hlsli RtSpecOcc); it needs RT_CF_GI.
 * A record with knobs.z > 0 is used even without RT_FF_REFL / RT_CF_REFL: then only the cube is copied (no reflection rays,
 * no denoiser change). Older DLLs ignore knobs.z / w (they overwrite them), older callers send 0 (= off).
 * Rain (1.2.0, rain, same ABI v3 struct): knobs.y is the "rain word" (RT_REFL_RAIN_*), announced by the "rain-ripples"
 * feature in the RtInit log line. Before 1.2.0 knobs.y was the cube mip of missed reflection rays; every caller sent 0, and
 * missed rays now always use mip 0 (the sharp sky). A caller must send 0 to an older DLL (it would read the word as a mip). */
#define RT_REFL_RAIN_RIPPLE_MASK 0x0000FFFFu   /* knobs.y bits 0..15: ripple detail strength, unorm16 (0 = off): the composite
                                                * puts the ripple detail of the G-buffer normal back into the denoised reflection
                                                * (shaders/Refl.hlsli RtReflRipple) */
#define RT_REFL_RAIN_SKIP_CHAR   0x00010000u   /* knobs.y bit 16: reflection rays of pixels with perceptual roughness below 0.15
                                                * skip RT_MASK_CHARACTER (capsule proxies would show in near-mirror puddles) */
typedef struct RtReflParams {
    uint32_t structSize;          /*  0 = 64                                                                            */
    uint32_t flags;               /*  4 0 (reserved)                                                                    */
    void*    texCube;             /*  8 ID3D11Texture2D* of the game's reflection cubemap (AmbientLight.CubeRT, global
                                   *    _MyGlobalReflectionProbe: ARGBHalf, 6 faces, a mip chain) or NULL (= no reflections) */
    RtFloat4 refl;                /* 16 x strength (0..2; 1 = the game's own reflection weighting), y roughness cut-off (perceptual
                                   *    roughness 1 - smoothness: above it the game's probe term stays), z fade width (perceptual),
                                   *    w max reflection ray length m                                                    */
    RtFloat4 game;                /* 32 x the game's _ReflectionIntensity this frame (what its ambient pass multiplied: subtracted),
                                   *    y the intensity our term uses, z the global _ReflectionBottomShade, w max view distance m */
    RtUInt4  knobs;               /* 48 x rays per pixel 1..4, y rain word (RT_REFL_RAIN_*; before 1.2.0 the miss-ray cube mip, always 0), z asuint(specular occlusion strength
                                   *    0..1, 0 = off), w asuint(open ratio: GI / the game's sky light at or above it = open, no
                                   *    change; 0 = default 0.8)                                                         */
} RtReflParams;                   /* 64 */
/* [M] Copy p into the staging of ring[slot & 3]; read at that slot's FRAME_BEGIN. Call in OnPreRender next to RtSubmitFrame.
 * Returns 0, or RT_STATUS_BAD_PARAMS (22) for p == NULL / structSize != 64. p->texCube is AddRef'd by nobody: keep it alive. */
RT_API int32_t RtSubmitReflection(int32_t slot, const RtReflParams* p);

/* ==== DEBUG: frame capture + replay (capture.json + fNNN/<name>.raw per frame; the format is defined in Capture.cpp). These debug exports are not covered
 * by RT_ABI_VERSION. Nothing below runs unless a capture is armed or a replay is called: the render-thread hooks are one
 * relaxed atomic load each while idle.                                                                                   */
#define RT_CAP_SET_IN       0x01u   /* in.*  (game inputs as we copied them) */
#define RT_CAP_SET_RR       0x02u   /* rr.*  (every resource bound to every Ray Regeneration dispatch) */
#define RT_CAP_SET_RT       0x04u   /* rt.*  (our intermediates: GI parts before clamp/packing, sun apply) */
#define RT_CAP_SET_OUT      0x08u   /* out.* (composite result) */
#define RT_CAP_SET_ALL      0x0Fu   /* flags & 0xFF == 0 also means all sets */
#define RT_CAP_NO_GI_PARTS  0x100u  /* do not switch the GI trace to its capture variant (no rt.gi.* textures, less memory per frame) */

enum RtCaptureState {
    RT_CAPTURE_IDLE = 0, RT_CAPTURE_ALLOCATING = 1, /* worker thread allocates the readback memory                      */
    RT_CAPTURE_ARMED = 2,                           /* ready: recording starts at the next FRAME_BEGIN                    */
    RT_CAPTURE_RECORDING = 3, RT_CAPTURE_WRITING = 4, /* worker writes the files after the last frame                   */
    RT_CAPTURE_DONE = 5, RT_CAPTURE_FAILED = 6, RT_CAPTURE_CANCELLED = 7
};
enum RtCaptureError {   /* negative return values of the RtDebug* exports */
    RT_CAPERR_BUSY = -1, RT_CAPERR_NO_FRAME = -2 /* no render size yet (no frame resources) */, RT_CAPERR_NO_MEMORY = -3,
    RT_CAPERR_BAD_PARAMS = -4, RT_CAPERR_IO = -5, RT_CAPERR_ABORTED = -6 /* size / resource change, release, cancel */,
    RT_CAPERR_NOT_INIT = -7, RT_CAPERR_FORMAT = -8 /* capture folder unreadable / other version */,
    RT_CAPERR_CROPPED = -9 /* replay needs an uncropped capture */, RT_CAPERR_DEVICE = -10, RT_CAPERR_NO_DISK = -11
};

typedef struct RtCaptureStatus {
    uint32_t structSize;          /*  0 in: sizeof(RtCaptureStatus) = 64 */
    int32_t  state;               /*  4 RtCaptureState */
    int32_t  error;               /*  8 0 or RtCaptureError of the current / last capture (text: RtDebugGetText(1)) */
    uint32_t framesRequested;     /* 12 */
    uint32_t framesChosen;        /* 16 after the memory check (>= min(24, requested) or the arm failed) */
    uint32_t framesRecorded;      /* 20 FRAME_BEGINs recorded so far */
    uint32_t framesComplete;      /* 24 frames whose lists A, B and C were all recorded */
    uint32_t width, height;       /* 28 captured texture size (crop or render size) */
    float    mbPerFrame;          /* 36 readback bytes per frame / 2^20 (row pitch 256, 64 KB rounded: memory, not files) */
    float    mbTotal;             /* 40 file bytes the capture will write (tight rows, all frames, in.motion incl.; RR debug view
                                   *    excluded) = mbWritten at DONE when every frame is complete */
    float    mbWritten;           /* 44 written to disk so far */
    float    cpuMsMax;            /* 48 render-thread time of the capture hooks, worst frame */
    float    cpuMsMean;           /* 52 */
    float    gpuMsMean;           /* 56 GPU time of the capture copies per frame (own timestamps; valid from WRITING on) */
    uint32_t reserved;            /* 60 0 */
} RtCaptureStatus;                /* 64 */

/* [M] Arm a capture of `frames` consecutive frames (<= 0: 64) into folder `dir` (created; the caller names it
 * <root>/<stamp>-<map>). crop: cropW <= 0 or cropH <= 0 = full render size, else the render-resolution rectangle (clamped).
 * flags: RT_CAP_SET_* | RT_CAP_NO_GI_PARTS. metaJson: NULL or a UTF-8 JSON OBJECT whose members are copied into capture.json
 * (map, trigger, note, build, output_size, gpu, settings ...; native owns format, created_utc, render_size, crop,
 * frames, notes, native). Checks GlobalMemoryStatusEx (uses at most half the available physical memory) and the free disk
 * space, lowers the frame count down to min(24, frames) if needed, starts the worker that preallocates the readback memory,
 * and returns the CHOSEN frame count (> 0) or an RtCaptureError. Needs a frame size (a frame or PREWARM ran). */
RT_API int32_t RtDebugCaptureArm(const wchar_t* dir, int32_t frames, int32_t cropX, int32_t cropY, int32_t cropW, int32_t cropH,
                                 uint32_t flags, const char* metaJson);
RT_API int32_t RtDebugCaptureStatus(RtCaptureStatus* out);   /* [M] returns the state (RtCaptureState) or BAD_PARAMS */
RT_API int32_t RtDebugCaptureCancel(void);                   /* [M] stop recording / writing; returns the state before */
/* [M] optional, next to RtSubmitFrame for the same slot: the game's frame number and times for capture.json (else native
 * fills unity_frame = gpu.size.w and time / dt from its own FRAME_BEGIN clock). Cheap; ignored unless armed. */
RT_API int32_t RtDebugCaptureFrameInfo(int32_t slot, uint32_t unityFrame, float timeS, float dtS);
/* [M] optional: a game texture the capture also records (ID3D11Texture2D*, NULL = none). which 0 = the game's camera motion
 * vectors (Unity's _CameraMotionVectorsTexture native pointer): recorded as in.motion, copied at the FRAME_BEGIN after each
 * captured frame (EFT writes them after lighting). Set it before arming; the pointer must stay valid while a capture runs. */
RT_API int32_t RtDebugCaptureGameTexture(int32_t which, void* tex11);
/* [M] what: 0 = folder of the current / last capture, 1 = last error text, 2 = last replay summary (one JSON line).
 * UTF-8, returns the length (like RtGetStatusText). */
RT_API int32_t RtDebugGetText(int32_t what, char* buf, int32_t cap);
/* [R*] Replay: re-run every captured Ray Regeneration dispatch (contexts created exactly as the live path, same flags and
 * allocation callbacks) and the composite (CSSunApply + CSComposite, capture variant) from the captured inputs, overrides
 * applied (UTF-8 JSON object of setting overrides, or NULL; see Capture.cpp), and write outDir/ (replay.json + fNNN/<name>.raw, same format). Blocking.
 * Call on the thread that issues the render events, after INIT, with no frame in flight (e.g. a standalone test host). Uses its own
 * contexts, textures and descriptor heap: the live frame state is not touched. Returns 0 or an RtCaptureError. */
RT_API int32_t RtDebugReplay(const wchar_t* captureDir, const char* overridesJson, const wchar_t* outDir);

/* ==== DEBUG: GPU timeline recorder (one JSON file per recording; the format is defined in Timeline.cpp). Not covered by RT_ABI_VERSION, like
 * the capture exports. Idle cost: one relaxed atomic load per hook; the host adds its mark command buffers only while a
 * recording runs.
 * RT_EVENT_TL_MARK (render event, data = (void*)(intptr_t)markId, 1..199): a D3D11 timestamp at this point of the command stream
 * while recording; mark 1 = FRAME_END (end of the host frame, before Present) closes a frame - the host must send it once per
 * frame (recording starts at the first one after the arm). Any other time the event returns at once.                    */
#define RT_EVENT_TL_MARK 0x7409
enum RtTimelineState {
    RT_TL_IDLE = 0, RT_TL_ARMED = 1 /* waits for the next FRAME_END mark */, RT_TL_RECORDING = 2,
    RT_TL_DRAINING = 3 /* last frame recorded: collecting the GPU results (a few frames) */, RT_TL_WRITING = 4,
    RT_TL_DONE = 5, RT_TL_FAILED = 6, RT_TL_CANCELLED = 7
};
typedef struct RtTimelineStatus {
    uint32_t structSize;          /*  0 in: sizeof(RtTimelineStatus) = 32 */
    int32_t  state;               /*  4 RtTimelineState */
    int32_t  error;               /*  8 0 or an RtCaptureError (BUSY, NOT_INIT, NO_MEMORY, IO, ABORTED) */
    uint32_t framesRequested;     /* 12 */
    uint32_t framesRecorded;      /* 16 */
    uint32_t events;              /* 20 events recorded so far */
    uint32_t eventsLost;          /* 24 events without a GPU time (query pool full / result never came) */
    uint32_t reserved;            /* 28 0 */
} RtTimelineStatus;               /* 32 */
/* [M] Arm a recording of `frames` frames (<= 0: 300, max 2000) into the file `path` (folder must exist; written as path.part,
 * then renamed). metaJson: NULL or a UTF-8 JSON OBJECT copied verbatim as "meta" (map, mark names, settings ...). Returns the
 * frame count (> 0) or an RtCaptureError (BUSY, BAD_PARAMS, NOT_INIT). The file is written by a worker thread after the
 * last frame's GPU results arrived (state DONE). */
RT_API int32_t RtDebugTimelineArm(const wchar_t* path, int32_t frames, const char* metaJson);
RT_API int32_t RtDebugTimelineStatus(RtTimelineStatus* out);   /* [M] returns the state or BAD_PARAMS (-4) */
RT_API int32_t RtDebugTimelineCancel(void);                    /* [M] returns the state before */

/* Post-chain capture (1.5) ---------------------------------------------------------------------------------------------
 * Capture additions (RtDebugCaptureGameTexture which 1..3, flag RT_CAP_POST_ALL; texture in.stencil): see Capture.cpp.
 * which 1 = the display-size HDR target PrismEffects reads (post.prism_in), 2 = Prism's
 * LDR output (post.prism_out), 3 = Prism's adaptation texture (post.prism_adapt): textures the HOST owns and refreshes per frame;
 * 4 = the game's _ScopeMask global texture (post.scope_mask);
 * copied at the FRAME_BEGIN after each captured frame, for the first RT_CAP_POST_FRAMES frames (every frame with RT_CAP_POST_ALL).
 * Post-chain timer: RT_EVENT_TL_MARK ids 10/11 and 20..41 (Timeline.h TlPostMark) also feed a continuous D3D11 timestamp
 * timer while it is on; RtDebugPostTimes reads its cumulative per-stage sums (the host differences two reads for a window).
 * Stage i is the span from mark begin(i) to mark end(i) in the same frame: 0 total (20 -> 21), 1 FSR (10 -> 11), 2..11 the
 * pairs (22 + 2(i-2), 23 + 2(i-2)). Debug export, not covered by RT_ABI_VERSION. */
#define RT_CAP_POST_ALL     0x200u  /* record post.* on every captured frame (default: the first RT_CAP_POST_FRAMES) */
#define RT_CAP_POST_FRAMES  8
#define RT_POST_STAGES      12
typedef struct RtPostTimes {
    uint32_t structSize;          /*   0 in: sizeof(RtPostTimes) = 168 */
    uint32_t on;                  /*   4 1 = the timer runs (RT_EVENT_TL_MARK post marks are timed) */
    uint32_t frames;              /*   8 frames harvested with valid timestamps (cumulative since the DLL loaded) */
    uint32_t dropped;             /*  12 frames not timed: query ring full, or no begin / end mark */
    uint32_t marks;               /*  16 post marks seen (cumulative) */
    uint32_t disjoint;            /*  20 frames not timed: D3D11 reported a disjoint clock (GPU clock change) */
    double   sumMs[RT_POST_STAGES];   /*  24 cumulative GPU ms per stage */
    uint32_t count[RT_POST_STAGES];   /* 120 frames that had stage i (both marks, end >= begin) */
} RtPostTimes;                    /* 168 */
/* [M] enable: 1 = on, 0 = off, < 0 = unchanged. out: NULL or a struct with structSize set. Returns 1 / 0 (the state after the
 * call) or RT_CAPERR_BAD_PARAMS (-4) for a wrong structSize. Cost while on: one D3D11 timestamp query per mark (about 20 per
 * frame) + one disjoint query per frame on the render thread, non-blocking reads; off: nothing (marks are not even routed). */
RT_API int32_t RtDebugPostTimes(int32_t enable, RtPostTimes* out);   /* export 56 */

/* ==== Skinned characters (Skin.cpp, shaders/skin.hlsl) ===========================================================
 * Real character, gear and view-model shapes in the rays: the DLL skins character meshes itself on its D3D12 device and
 * keeps one bottom-level acceleration structure (BLAS) per "slot", refitted every frame. Additive inside RT_ABI_VERSION 3:
 * the RtInit log line announces "features: ... skinned-characters" and the host uses the four exports, RT_INST_SKIN_SLOT
 * rows and RT_LIGHTF_SKIP_LOCAL only when it sees that word (an older DLL has none of them; an older host never calls them).
 * No existing struct layout or value changes.
 *
 * Model
 *  - Slot rows. At scene hand-over the host adds up to RT_SKIN_MAX_SLOTS instances with flags RT_INST_SKIN_SLOT and
 *    meshIndex = slot number (0..RT_SKIN_MAX_SLOTS-1, each at most once; firstMaterial, mask and transform are ignored:
 *    the row starts hidden). Native reserves geometry, material and triangle-normal table rows for each. Without such rows
 *    the scene is built exactly as before.
 *  - Meshes (RtSkinAddMesh). A cache of mesh-space vertices with up to 4 bone weights, triangle indices and bind poses.
 *    CPU arrays (readable meshes) or, for rigid meshes only, D3D11 buffers that native copies through a staging buffer
 *    and maps without waiting (non-readable meshes such as weapon parts). Meshes outlive scenes: the host releases them
 *    (RtSkinReleaseMesh) when it no longer needs them, e.g. at raid end; SHUTDOWN drops all.
 *  - Compositions (RtSkinSetSlot). A slot shows a list of parts (mesh + its bone map into the slot's palette + colour). A
 *    composition is built (static data, one BLAS build) at a FRAME_BEGIN once all its meshes are ready, at most a capped
 *    number of triangles per frame. Each RtSkinSetSlot returns a generation number; poses carry it.
 *  - Poses (RtSkinSubmitPose). Per frame and ring slot: for each slot, the row transform (root to world) and one 3x4
 *    matrix per palette entry = root-from-bone (inverse(root) x bone.localToWorldMatrix). Native multiplies in each
 *    mesh's bind pose, blends with the vertex weights (Unity's linear blend skinning), refits the slot BLAS and the TLAS.
 *    A slot without a pose this frame keeps its last one (no GPU work). The BLAS is built in root space, so walking only
 *    moves the row; the root transform should be rigid (rotation + translation, no scale).
 *  - Freezing. A pose flagged RT_SKP_FREEZE_OK whose matrices did not change for RT_SKIN_FREEZE_FRAMES frames (a still
 *    corpse) is rebuilt once as a compacted, non-updatable BLAS and then costs no GPU time; a change of its matrices
 *    makes it updatable again (one rebuild).
 *  - Rebuilds. Besides refits, a slot is rebuilt when its composition changes and when any vertex group has moved far
 *    from its build pose (more than RT_SKIN_REBUILD_M from where it was at the last build: crouch to prone, ragdoll);
 *    such quality rebuilds go in one batch at most every RT_SKIN_REBUILD_FRAMES frames.
 *  - Faces. Slot rows cull back faces (no TRIANGLE_CULL_DISABLE): a ray that starts inside a closed body leaves it.
 *  - Failure. Anything native cannot do (memory, a mesh it cannot read, a bad composition) leaves that slot hidden and
 *    reports it in RtSkinSetSlot's query (n = -1) and the "[skin]" log lines; the host then keeps its capsule proxies.
 *  - Timing: inside RT_STAGE_SCENE_UPDATE (list A, before the instance updates). The "skin:" log line every 10 s
 *    gives its own GPU time, slots, triangles, refits, rebuilds by reason and memory.
 *
 * Masks: a slot shows with RT_MASK_CHARACTER (other characters) or RT_MASK_LOCAL (the player's own view model and body,
 * and a character's weapon while its own light casts ray-traced shadows). RT_MASK_LOCAL belongs in the GI, AO and lamp
 * masks, never in the sun masks: the game's own shadow maps keep drawing character sun shadows. */
#define RT_FEATURE_SKINNED_CHARACTERS "skinned-characters"
#define RT_INST_SKIN_SLOT        0x2u        /* RtInstanceDesc.flags: a skin slot row (meshIndex = slot number) */
#define RT_SKIN_MAX_SLOTS        48
#define RT_SKIN_MAX_SLOT_TRIS    65536       /* triangles per composition (parts beyond are refused) */
#define RT_SKIN_MAX_SLOT_GEOMS   16          /* BLAS geometries (material rows) per composition: parts are grouped */
#define RT_SKIN_MAX_PALETTE      1024        /* palette entries (pose matrices) per composition */
#define RT_SKIN_MAX_PARTS        64          /* parts per composition */
#define RT_SKIN_MAX_MESH_VERTS   262144      /* vertices per mesh */
#define RT_SKIN_FREEZE_FRAMES    60          /* unchanged frames before a RT_SKP_FREEZE_OK slot freezes */
#define RT_SKIN_REBUILD_M        0.25f       /* bone travel from its build pose (m, in root space) that asks for a rebuild */
#define RT_SKIN_REBUILD_FRAMES   15          /* at most one batch of quality rebuilds every N frames */
#define RT_SKIN_PALETTE_DROP     0xFFFFu     /* palette value: vertices weighted to this bone are dropped (inactive triangles) */
/* RtLightDesc.typeFlags: on a RT_LIGHTF_DIRECT row, the shadow ray ignores RT_MASK_LOCAL instances (the player's own
 * flashlight is not shadowed by the player's own gun, hands or body, as the game hides them from it). */
#define RT_LIGHTF_SKIP_LOCAL     0x01000000u

typedef struct RtSkinMeshDesc {
    uint32_t structSize;          /*  0 = 112                                                                            */
    uint32_t flags;               /*  4 RT_SKM_*                                                                         */
    int32_t  vertexCount;         /*  8 1..RT_SKIN_MAX_MESH_VERTS                                                        */
    int32_t  indexCount;          /* 12 CPU path: entries in indices (multiple of 3); D3D11 path: ignored               */
    const float*    positions;    /* 16 CPU path: float3 x vertexCount, mesh space                                       */
    const uint32_t* indices;      /* 24 CPU path: triangle list, each < vertexCount (the opaque submeshes concatenated)  */
    const void*     boneWeights;  /* 32 CPU path: UnityEngine.BoneWeight x vertexCount (float weight0..3, int32 boneIndex0..3,
                                   *    32 B, weights sorted high to low as Unity stores them) or NULL = rigid           */
    const float*    bindposes;    /* 40 float[12] x boneCount: rows 0..2 of Mesh.bindposes[k] (row-major m00 m01 m02 m03 m10 ..);
                                   *    NULL = identity for every bone                                                   */
    int32_t  boneCount;           /* 48 bone indices of the weights are < boneCount; rigid: 0 or 1                       */
    int32_t  submeshCount;        /* 52 D3D11 path: entries in submeshes (indexStart, indexCount, baseVertex; flags ignored) */
    const RtSubmeshDesc* submeshes;   /* 56 D3D11 path                                                                    */
    RtMeshDesc d3d11;             /* 64 D3D11 path: vertexBuffer (position stream), indexBuffer, vertexCount, vertexStride,
                                   *    positionOffset, positionFormat, indexFormat as for RtSceneAddMeshes (firstSubmesh,
                                   *    submeshCount, flags ignored). Both buffers are AddRef'd and Released once copied. */
} RtSkinMeshDesc;                 /* 112 */
#define RT_SKM_RIGID   0x1u       /* no weights: every vertex follows palette entry 0 of its part (bindpose ignored)     */
#define RT_SKM_D3D11   0x2u       /* read the mesh from the D3D11 buffers in d3d11 / submeshes (needs RT_SKM_RIGID)    */

typedef struct RtSkinPart {
    int32_t  mesh;                /*  0 RtSkinAddMesh handle                                                              */
    int32_t  paletteOffset;       /*  4 mesh bone k -> palette[paletteOffset + k] (rigid: palette[paletteOffset])         */
    int32_t  boneCount;           /*  8 palette entries of this part (>= the mesh's boneCount; rigid: 1)                  */
    uint32_t flags;               /* 12 RT_SKPART_*                                                                       */
    float    r, g, b;             /* 16 linear mean albedo 0..1 (the GI hit colour)                                       */
    float    reserved;            /* 28 0                                                                                 */
} RtSkinPart;                     /* 32 */
#define RT_SKPART_FLIP_WINDING 0x1u   /* the renderer's localToWorld has a negative determinant (Unity flips its culling): reverse */

/* RtSkinSetSlot flags */
#define RT_SKS_MASK_MASK       0x000000FFu  /* instance mask while shown (0 = RT_MASK_CHARACTER)                           */
#define RT_SKS_WEIGHTS_SHIFT   8u           /* bits 8..11: bone weights per vertex = QualitySettings.skinWeights (1, 2, 4;
                                               0 or anything else = 4); the strongest N weights renormalised, as Unity      */
#define RT_SKS_KEEP_OLD        0x00001000u  /* keep showing the previous composition (frozen at its last pose) until this one
                                               is built (same character: LOD or gear change). Without it the previous one is
                                               hidden at the next FRAME_BEGIN (a different character: no stale hits)      */
#define RT_SKS_DEBUG_REBUILD   0x00002000u  /* test only: rebuild the BLAS on every pose instead of refitting               */

/* RtSkinSetSlot(slot, row, NULL, -1, NULL, 0, 0): the slot's state, one of: */
enum RtSkinSlotState {
    RT_SKIN_SLOT_EMPTY = 0,       /* nothing shown, nothing pending                                                       */
    RT_SKIN_SLOT_PENDING = 1,     /* the newest composition waits for meshes / its build; nothing shown                    */
    RT_SKIN_SLOT_SHOWN = 2,       /* the newest composition is in the TLAS                                                 */
    RT_SKIN_SLOT_SHOWN_OLD = 3,   /* an older composition is shown (RT_SKS_KEEP_OLD) while the newest one waits             */
    RT_SKIN_SLOT_FAILED = 4       /* the newest composition was refused (reason in the log); nothing shown                 */
};

typedef struct RtSkinPose {
    int32_t  slot;                /*  0                                                                                   */
    int32_t  generation;          /*  4 the RtSkinSetSlot return value this pose belongs to (other generations: ignored)    */
    int32_t  firstMatrix;         /*  8 index of the composition's palette entry 0 in mats3x4                               */
    int32_t  matrixCount;         /* 12 >= the composition's palette size                                                  */
    float    rootToWorld[12];     /* 16 rows 0..2 of the row transform (row-major, as RtInstanceDesc.transform)            */
    uint32_t flags;               /* 64 RT_SKP_*                                                                           */
    uint32_t reserved[3];         /* 68 0                                                                                  */
} RtSkinPose;                     /* 80 */
#define RT_SKP_FREEZE_OK      0x1u          /* may freeze while its matrices stay unchanged (corpses)                       */
#define RT_SKP_MASK_SHIFT     8u            /* bits 8..15: instance mask for this frame on (0 = the composition's mask)      */

/* [M] Copy a mesh into the cache. Returns its handle (>= 0) or -22 bad arguments, -1 no memory / cache full, -2 the
 * feature is not available (no device). CPU arrays are copied before the call returns. */
RT_API int32_t RtSkinAddMesh(const RtSkinMeshDesc* d);
/* [M] Drop a mesh handle. Its memory is freed once no composition uses it. Returns 0 or -22. */
RT_API int32_t RtSkinReleaseMesh(int32_t mesh);
/* [M] Set slot `slot`'s composition: `row` = the global instance index of the RT_INST_SKIN_SLOT row with meshIndex = slot
 * (RtSceneAddInstances' return value + i); parts[n] (n 1..RT_SKIN_MAX_PARTS); palette[nPal] = pose matrix index per entry
 * (< RT_SKIN_MAX_PALETTE, or RT_SKIN_PALETTE_DROP); flags RT_SKS_*. Applied at a later FRAME_BEGIN. Returns the composition's
 * generation (> 0) or -22 bad arguments. n = 0: clear the slot (hidden from the next FRAME_BEGIN; returns 0).
 * n = -1 (parts / palette NULL): query only, returns RtSkinSlotState. Slots are cleared by RtSceneBegin and RELEASE_SCENE. */
RT_API int32_t RtSkinSetSlot(int32_t slot, int32_t row, const RtSkinPart* parts, int32_t n, const uint16_t* palette,
                             int32_t nPal, uint32_t flags);
/* [M] This frame's poses into ring[ringSlot & 3] (call in OnPreRender next to RtSubmitFrame, same slot); read at that
 * slot's FRAME_BEGIN (with RT_FF_DYNAMIC). mats3x4 = float[12] x nMats. Replaces what was staged for this ring slot.
 * Returns the number of poses accepted or -22. */
RT_API int32_t RtSkinSubmitPose(int32_t ringSlot, const RtSkinPose* poses, int32_t n, const float* mats3x4, int32_t nMats);

/* ==== 1.3 (additive inside RT_ABI_VERSION 3) ======================================================================
 * Every 1.3 value, struct and export is declared here. A feature gives its values meaning, defines its exports (and lists
 * them in EXPORTS.txt) and adds its word to the RtInit "features:" line; a DLL built without the feature has none of them.
 * The host uses a value or export only when the word is in the RtInit line. No existing struct layout or value changes.
 * Dropped 1.3 items (their performance targets were not met): the GI bounce budget and far solid leaves. Their numbers stay reserved
 * and unused: ray.z bits 16..24, UAVs u28 / u29, pass id 11, debug view 34, words "gi-budget" / "gi-far-leaves". */

/* ---- feature words (RtInit log "features:" line, in front of ", folder"; C# matches whole words) ---- */
#define RT_FEATURE_SUN_SHAFTS        "sun-shafts"
#define RT_FEATURE_EMISSIVE_SURFACES "emissive-surfaces"
#define RT_FEATURE_SCOPE_VIEW        "scope-view"
#define RT_FEATURE_FSR_UPSCALE       "fsr-upscale"

/* ---- sun shafts (feature "sun-shafts") ------------------------------------------------------------------------------
 * With lights.w bit 29 set, exactly one sun-shaft row follows the lamp-shaft rows (index RtShaftFirst() + RtShaftCount(),
 * Lights.hlsli: lamps | hints | exact | stochastic | area records | lamp shafts | sun). Its RtLightDesc fields:
 *   pos = (sigma_in, sigma_out, ZeroLevel), range = march range m, color = C_sun (raw gamma) x fade, typeFlags =
 *   RT_LIGHTF_SUNSHAFT (type byte 0), dir = unit vector toward the sun, cosOuter = Henyey-Greenstein g, cosInner =
 *   GlobalDensity, sizeA = HeightFalloff, sizeB = I_cam, tangentOct = 0 (reserved), boxX = map half extent m, boxY = D_top m,
 *   hardness = soft cap, cookie = RT_SUNSHAFT_COOKIE.
 * reserved0.z bits 8..15 = the sun-shaft word: bits 8..9 map size code (0 = 1024, 1 = 2048, 2 = 512, 3 = reserved), bits
 * 10..11 refresh code (every 1, 2, 4, 8 frames), bits 12..15 steps code (steps = 8 + 4 x code). The host ORs the word in
 * after everything else that fills reserved0.z. The sun's in-scatter is added into RT_SHARED_SHAFTS (rgb = lamps + sun,
 * a = 1) and timed inside RT_STAGE_TRACE_SHAFTS (no stage of its own). An older DLL ignores the bit, the word and the row. */
#define RT_LIGHTF_SUNSHAFT         0x10000000u   /* typeFlags bit 28: the one sun-shaft row                                */
#define RT_LIGHTS_W_SUNSHAFT       0x20000000u   /* lights.w bit 29: a sun-shaft row follows the lamp-shaft rows            */
#define RT_FEATURE_SHAFTS_MERGE    "shafts-merge"
#define RT_LIGHTS_W_SHAFT_MERGE    0x40000000u   /* lights.w bit 30: the host copied the game's volume buffer into
                                                    RT_SHARED_SHAFTS_GAME; list C merges it with this frame's shafts       */
#define RT_SUNSHAFT_WORD_MASK      0x0000FF00u   /* reserved0.z bits 8..15                                                 */
#define RT_SUNSHAFT_MAP_SHIFT      8u            /* bits 8..9: map size code                                               */
#define RT_SUNSHAFT_REFRESH_SHIFT  10u           /* bits 10..11: refresh every 1 << code frames                            */
#define RT_SUNSHAFT_STEPS_SHIFT    12u           /* bits 12..15: march steps = 8 + 4 x code                                */
#define RT_SUNSHAFT_COOKIE         0x53554E31u   /* "SUN1": the sun row's stable id                                        */
#define RT_DEBUG_SUNSHAFTS         30u           /* debug view: the sun part of the shafts texture x 8 (half res, nearest)  */
#define RT_DEBUG_SUNSHAFT_VIS      31u           /* debug view: shaft visibility fraction along the ray (grey)             */

/* ---- glowing surfaces as lights (feature "emissive-surfaces") -------------------------------------------------------
 * RT_LIGHTF_EMIT_ADD rows sit in the exact light-shadow block (reserved0.w, after the lamps' own rows, RT_DIRECT_MAX in total) and
 * ADD glow light: pos = rect centre, dir = front normal, tangentOct = RtPackSnorm16x2(RtOctEncodeSigned(tangent)), sizeA /
 * sizeB = half extents, color = linear radiance x strength, range = cut-off R, boxX = shadow-ray end bias m, boxY = fade
 * weight w, cookie = stable emitter id (0x40000000 | index). Glow bounce rows are ordinary lamp rows.
 * RtSceneSetEmission: before BUILD_SCENE = the initial table; later = pending updates applied at the next FRAME_BEGIN (inside
 * RT_STAGE_SCENE_UPDATE). Returns 0 or an RtStatus (negative); rows with an out-of-range materialRow are counted and ignored. */
#define RT_LIGHTF_EMIT_ADD         0x04000000u   /* typeFlags bit 26: an exact-block row that adds glow light               */
#define RT_LIGHTF_EMIT_4           0x08000000u   /* typeFlags bit 27: with EMIT_ADD, 4 fixed shadow points                  */
#define RT_EMIS_NO_GI              0x1u          /* RtEmissionDesc.flags: covered - reflections only                        */
#define RT_EMIS_ROW                0x2u          /* row-backed (an EMIT_ADD row lights it) - reflections only               */
#define RT_EMIS_GI                 0x4u          /* count at GI hits (v2)                                                    */
#define RT_DEBUG_GLOW_ADDED        32u           /* debug view: glow light added x 4                                        */
#define RT_DEBUG_EMISSION          33u           /* debug view: emission seen by rays (L_e at the primary surface's material) */
typedef struct RtEmissionDesc {
    int32_t  materialRow;         /*  0 global material index (RtSceneAddMaterials order)                                 */
    float    r, g, b;             /*  4 linear radiance (0 = none)                                                          */
    uint32_t flags;               /* 16 RT_EMIS_*                                                                           */
    uint32_t reserved[3];         /* 20 0                                                                                   */
} RtEmissionDesc;                 /* 32 */
RT_API int32_t RtSceneSetEmission(const RtEmissionDesc* rows, int32_t count);   /* [M] Scene.cpp */

/* ---- scope view (feature "scope-view") ------------------------------------------------------------------------------
 * A second camera (the game's optic camera) traced with its own resources and denoiser history. The view-less exports keep
 * meaning view 0. RtFrameParams (944) is reused unchanged for view 1: native masks DYNAMIC, REFL, RR_DEBUG and RR_VALIDATION,
 * RT_FF_LIGHTS means "read the main slot's lamp rows" (gpu.lights.z = the main slot's base row, lights.x clamped to 8),
 * gpu.dyn.w = the GI resolution scale, and native forces to 0: reserved0.y/z/w, lights.w, knobs.w bits 12..31 and ray.z
 * bits 16..31. RELEASE_SCENE and SHUTDOWN release every view. RtQueryStats does not include view 1.
 * Render events 0x7410..0x7413, data = (void*)(intptr_t)((view << 8) | slot) (view 1 only; a view-0 value is ignored);
 * 0x7414..0x741F are reserved for later view events. */
#define RT_VIEW_MAIN               0
#define RT_VIEW_SCOPE              1
#define RT_VIEW_COUNT              2
#define RT_EVENT_VIEW_PREWARM      0x7410   /* data = view: create / re-create / release (size 0) as stored by RtViewPrewarm  */
#define RT_EVENT_VIEW_BEGIN        0x7411   /* the view camera's BeforeLighting: inputs in, lists A + B                       */
#define RT_EVENT_VIEW_SUN_WAIT     0x7412   /* the sun light's AfterScreenspaceMask while the view camera culls               */
#define RT_EVENT_VIEW_END          0x7413   /* the view camera's AfterLighting: colour in, list C, wait, colour out           */
typedef struct RtViewStats {
    uint32_t structSize;          /*   0 in: sizeof(RtViewStats) = 168                                                     */
    int32_t  status;              /*   4 RT_STATUS_* of this view (>= 10: the view is off; the main view is unaffected)    */
    uint32_t framesRendered;      /*   8 VIEW_END events completed                                                         */
    uint32_t width, height;       /*  12 view render size (0 = not prepared)                                               */
    uint32_t giWidth, giHeight;   /*  20 GI trace / denoise size                                                           */
    uint32_t generation;          /*  28 shared-set generation of this view                                                */
    float    gpuMs[RT_STAGE_COUNT];    /*  32 RtStage indices; stages the view does not run = -1                           */
    float    gpuMsAvg[RT_STAGE_COUNT]; /*  96                                                                              */
    float    rrMB, texturesMB;    /* 160                                                                                   */
} RtViewStats;                    /* 168 */
RT_API int32_t RtViewPrewarm(int32_t view, int32_t width, int32_t height, uint32_t frameFlags); /* [M] store; VIEW_PREWARM applies; 0x0 = release */
RT_API int32_t RtViewSubmit(int32_t view, int32_t slot, const RtFrameParams* p);               /* [M] into the view's ring[slot]   */
RT_API void*   RtViewGetSharedTexture(int32_t view, int32_t which, int32_t* generation);       /* [M] ID3D11Texture2D* (RtShared 0..6)
                                                                                                * or NULL (8 = shafts: NULL for view 1) */
RT_API int32_t RtViewGetStats(int32_t view, RtViewStats* out);                                 /* [M]                              */

/* ---- own FSR 4 upscaling path (feature "fsr-upscale") ------------------------------------------------------------
 * Events 0x7420..0x7423 are routed outside the RT Healthy() gate; 0x7424..0x742F are reserved for later FSR events.
 * Returns: 0, or RT_STATUS_BAD_PARAMS (22) for a structSize mismatch / slot out of range. */
#define RT_EVENT_FSR_INIT          0x7420   /* data = any ID3D11Resource* of Unity. Idempotent; in RT sessions it only loads ffx + providers */
#define RT_EVENT_FSR_PREWARM       0x7421   /* data = null: context + textures for the size stored by RtFsrPrewarm            */
#define RT_EVENT_FSR_DISPATCH      0x7422   /* data = (void*)slot: one upscale                                                */
#define RT_EVENT_FSR_RELEASE       0x7423   /* data = null: context + textures freed (Compare, FSR off, guard)                */
#define RT_FSR_DEV_AUTO            0u       /* RtFsrConfig.deviceMode: the build's default                                    */
#define RT_FSR_DEV_SHARED          1u       /* ToastRT's device when present, else own                                         */
#define RT_FSR_DEV_OWN             2u       /* always an own device                                                           */
#define RT_FSRC_DEBUG_CHECKING     0x1u     /* RtFsrConfig.cfgFlags                                                           */
#define RT_FSRC_VERBOSE            0x2u
#define RT_FSRC_PREFER_31          0x4u     /* create with the 3.1.x provider                                                 */
#define RT_FSRC_TEST_FAILOVER      0x80000000u /* test only: treat the shared device as lost once                             */
#define RT_FSRC_TEST_REMOVE_DEVICE 0x40000000u /* test only (ABI 5): at the next FSR dispatch, remove the device FSR runs on
                                               * once (ID3D12Device5::RemoveDevice): a real loss for the DRED report + failover */
/* RtFsrFrameParams.flags / RtFsrPrewarm fsrFlags: one flags word, built by C# (RtNative.Fsrf*) and read here.
 * Bits 0..9 are AMD's own FFX_UPSCALE_ENABLE_* values (ffx_upscale.h, FidelityFX SDK 2.4.0); only the four below are accepted
 * (RT_FSRF_AMD_MASK) and passed unchanged into ffxCreateContextDescUpscale.flags. AMD's DEBUG_CHECKING comes from the config
 * flag RT_FSRC_DEBUG_CHECKING, not from this word. Bits 10..23 are reserved (1.4: reactive / transparency inputs from RT data);
 * our own per-frame bits sit in the top byte. Bits outside RT_FSRF_AMD_MASK | RT_FSRF_OWN_MASK are ignored. */
#define RT_FSRF_HDR                (1u << 0)   /* = FFX_UPSCALE_ENABLE_HIGH_DYNAMIC_RANGE                                         */
#define RT_FSRF_DEPTH_INVERTED     (1u << 3)   /* = FFX_UPSCALE_ENABLE_DEPTH_INVERTED                                             */
#define RT_FSRF_DEPTH_INFINITE     (1u << 4)   /* = FFX_UPSCALE_ENABLE_DEPTH_INFINITE                                             */
#define RT_FSRF_AUTO_EXPOSURE      (1u << 5)   /* = FFX_UPSCALE_ENABLE_AUTO_EXPOSURE                                              */
#define RT_FSRF_DYNAMIC_RES        (1u << 6)   /* = FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION (1.4 "fsr-dynres")                       */
#define RT_FSRF_DEBUG_VIS          (1u << 9)   /* = FFX_UPSCALE_ENABLE_DEBUG_VISUALIZATION (1.4 "fsr-debug-view")                  */
#define RT_FSRF_AMD_MASK           (RT_FSRF_HDR | RT_FSRF_DEPTH_INVERTED | RT_FSRF_DEPTH_INFINITE | RT_FSRF_AUTO_EXPOSURE | RT_FSRF_DYNAMIC_RES | RT_FSRF_DEBUG_VIS)   /* 0x279 since 1.4 (was 0x39; Fsr.cpp asserts it) */
/* 1.4: the mask with DYNAMIC_RES and DEBUG_VIS. Since 1.4 RT_FSRF_AMD_MASK includes both bits, so the two names have the same
 * value (0x279); Fsr.cpp's static_asserts check it against AMD's values. Before 1.4 the two bits were ignored like any other
 * unknown bit. */
#define RT_FSRF_AMD_MASK_14        (RT_FSRF_AMD_MASK | RT_FSRF_DYNAMIC_RES | RT_FSRF_DEBUG_VIS)
#define RT_FSRF_RESERVED_MASK      0x00FFFC00u /* bits 10..23 reserved (1.4)                                                      */
#define RT_FSRF_RESET              (1u << 24)  /* history reset this frame (camera cut)                                           */
#define RT_FSRF_OPTIC              (1u << 25)  /* an optic is on screen: the lower reactive cutoff                                */
#define RT_FSRF_REACTIVE           (1u << 26)  /* colorOpaqueOnly / colorPreUpscale set: generate the reactive mask             */
#define RT_FSRF_PREFER_FSR4        (1u << 27)  /* the newest 4.x provider (else 3.x)                                              */
#define RT_FSRF_DRAW_DEBUG         (1u << 28)  /* 1.4 "fsr-debug-view": this dispatch draws AMD's debug view (FFX_UPSCALE_FLAG_DRAW_DEBUG_VIEW;
                                                * needs a context created with RT_FSRF_DEBUG_VIS)                                 */
#define RT_FSRF_CTX_SCOPE          (1u << 29)  /* 1.4 "fsr-scope": RtFsrPrewarm / RtFsrSubmit go to FSR context 1 (the scope camera)
                                                * and its events 0x7424..0x7426; bits 30..31 free                                  */
#define RT_FSRF_OWN_MASK           0xFF000000u
/* RtFsrStats.status, grouped by where the failure happens (C# mirrors them as RtNative.FsrStatus*; RtNative.FsrStatusNotInit = NOT_READY).
 * 0 and 1 render; DEVICE_LOST keeps calling (native fails over to an own device); any other code stops FSR 4 for the session. */
#define RT_FSR_STATUS_OK            0
#define RT_FSR_STATUS_NOT_READY     1       /* FSR_INIT has not run (or not finished) yet                                     */
#define RT_FSR_STATUS_LOADER        10      /* start-up: loader or upscaler DLL missing / not loadable                        */
#define RT_FSR_STATUS_ENTRY_POINTS  11      /* start-up: the loader lacks the ffx entry points                                */
#define RT_FSR_STATUS_NO_VERSIONS   12      /* start-up: the loader lists no upscale provider                                 */
#define RT_FSR_STATUS_DEVICE        20      /* device: D3D12 device / queue could not be created                              */
#define RT_FSR_STATUS_INTEROP       21      /* device: D3D11 <-> D3D12 sharing (textures, fence) failed                       */
#define RT_FSR_STATUS_DEVICE_LOST   22      /* device, recovering: keep calling, native fails over to an own device           */
#define RT_FSR_STATUS_CONTEXT       30      /* per frame: context creation failed                                             */
#define RT_FSR_STATUS_DISPATCH      31      /* per frame: dispatch failed (also: failovers used up)                           */
#define RT_FSR_STATUS_CRASHED       32      /* per frame: an exception was caught in an FSR event                             */
#define RT_FSR_STATUS_BAD_PARAMS    33      /* per frame: refused frame parameters                                            */
typedef struct RtFsrConfig {
    uint32_t structSize;          /*  0 = 48                                                                               */
    uint32_t deviceMode;          /*  4 RT_FSR_DEV_*                                                                       */
    const wchar_t* ffxDir;        /*  8 folder with amd_fidelityfx_loader_dx12.dll + upscaler (copied on the call)          */
    uint64_t providerId;          /* 16 0 = newest (or 3.1.x with RT_FSRC_PREFER_31); else an id from RtFsrGetProviders     */
    uint32_t cfgFlags;            /* 24 RT_FSRC_*                                                                          */
    uint32_t reserved0;           /* 28 0                                                                                  */
    uint64_t reserved[2];         /* 32 0                                                                                  */
} RtFsrConfig;                    /* 48 */
typedef struct RtFsrFrameParams {  /* names and order = AMD's ffxDispatchDescUpscale (ffx_upscale.h), as plain fields             */
    uint32_t structSize, slot;    /*   0, 4                                                                                */
    void*    color;               /*   8 ID3D11Texture2D* (C#'s owned RTs)                                                 */
    void*    depth;               /*  16                                                                                   */
    void*    motionVectors;       /*  24                                                                                   */
    void*    colorOpaqueOnly;     /*  32 NULL without RT_FSRF_REACTIVE (AMD GenerateReactiveMask colorOpaqueOnly)          */
    void*    colorPreUpscale;     /*  40 NULL without RT_FSRF_REACTIVE (AMD GenerateReactiveMask colorPreUpscale)          */
    void*    output;              /*  48 the game's destination                                                            */
    float    jitterOffsetX, jitterOffsetY;            /*  56, 60 pixels, set by C#                                         */
    float    motionVectorScaleX, motionVectorScaleY;  /*  64, 68 set by C#                                                 */
    int32_t  renderWidth, renderHeight, upscaleWidth, upscaleHeight;   /*  72..84                                          */
    float    sharpness;           /*  88 0 = no additional sharpening                                                      */
    float    frameTimeDelta;      /*  92 milliseconds                                                                      */
    float    cameraNear, cameraFar, cameraFovAngleVertical;            /*  96..104 (radians)                               */
    uint32_t flags;               /* 108 RT_FSRF_*                                                                         */
} RtFsrFrameParams;               /* 112 */
typedef struct RtFsrStats {
    uint32_t structSize, status;  /*   0, 4 status: RT_FSR_STATUS_*                                                        */
    uint32_t deviceInUse, failovers;   /*   8, 12 deviceInUse: 0 none, 1 shared, 2 own                                     */
    uint32_t contextsCreated, isFsr4;  /*  16, 20                                                                          */
    int32_t  renderWidth, renderHeight, upscaleWidth, upscaleHeight;   /*  24..36                                          */
    uint64_t providerId;          /*  40                                                                                   */
    char     provider[48];        /*  48 e.g. "4.1.2"                                                                      */
    float    gpuMsDispatch, gpuMsSpan, gpuMsCopyIn, cpuMsEvent;     /*  96..108 0.25 s means; -1 = none                    */
    float    vramContextMB, vramTexturesMB, lastCreateMs;   /* 112..120                                                    */
    uint32_t optionalInputs;      /* 124 1.4: low 32 bits of AMD's GET_RESOURCE_REQUIREMENTS optional_resources of the live
                                   *     context (0 = none / not queried; was reserved1, always 0)                         */
    char     lastError[96];       /* 128                                                                                   */
} RtFsrStats;                     /* 224 */
RT_API int32_t RtFsrConfigure(const RtFsrConfig* cfg);                 /* [M] any time; device mode + provider apply at the next PREWARM */
RT_API int32_t RtFsrPrewarm(int32_t renderWidth, int32_t renderHeight, int32_t upscaleWidth, int32_t upscaleHeight, uint32_t fsrFlags);  /* [M] store; RT_EVENT_FSR_PREWARM applies */
RT_API int32_t RtFsrSubmit(const RtFsrFrameParams* p);                 /* [M] into ring slot p->slot (0..3); RT_EVENT_FSR_DISPATCH reads it */
RT_API void    RtFsrGetStats(RtFsrStats* out);                         /* [M] any thread; cheap copy */
RT_API int32_t RtFsrGetProviders(uint64_t* ids, char* names64, int32_t cap);   /* [M] count; names64 = cap x 64 bytes; valid after FSR INIT */

/* ==== 1.4 (additive inside RT_ABI_VERSION 5) ========================================================================
 * Every 1.4 value, struct and export is declared here. A feature gives its values meaning, defines its exports (and lists
 * them in EXPORTS.txt) and adds its word to the RtInit "features:" line. A DLL without the word
 * has none of them and the host uses none of them (C# checks RtHost.HasNativeFeature). No existing struct layout changes. The
 * numbers stay fixed even if a feature is dropped (no renumbering). Exports 52..55 (51 before 1.4). */

/* ---- feature words (RtInit log "features:" line, in front of ", folder"; C# matches whole words) ---- */
#define RT_FEATURE_FRAME_EXT        "frame-ext"         /* RtSubmitFrameExt, cb b0 944..1023                                   */
#define RT_FEATURE_CLOUD_SHADOWS    "cloud-shadows"     /* RtSetCloudCookie, RT_SHARED_CLOUD, RT_EVENT_CLOUD_PREWARM, t25      */
#define RT_FEATURE_STENCIL_MASK     "stencil-mask"      /* RT_FF_STENCIL, RT_SHARED_STENCIL, t26, RT_EXT_STENCIL_FP_MOTION      */
#define RT_FEATURE_MATERIAL_SPEC    "material-spec"     /* RtSceneSetMaterialSpec, t24, RT_EXT_SPEC_TABLE                      */
#define RT_FEATURE_SHADOW_ONLY_ROWS "shadow-only-rows"  /* RT_MAT_SHADOW_ONLY                                                  */
#define RT_FEATURE_SKIN_MOTION      "skin-motion"       /* RT_FF_SKIN_MOTION, RT_SHARED_SKIN_MOTION, t27 / u30, pass 12        */
#define RT_FEATURE_FSR_DYNRES       "fsr-dynres"        /* RT_FSRF_DYNAMIC_RES                                                 */
#define RT_FEATURE_FSR_DEBUG_VIEW   "fsr-debug-view"    /* RT_FSRF_DEBUG_VIS + RT_FSRF_DRAW_DEBUG                              */
#define RT_FEATURE_FSR_SCOPE        "fsr-scope"         /* RT_FSRF_CTX_SCOPE, events 0x7424..0x7426, RtFsrGetStatsEx           */
#define RT_FEATURE_SUN_HISTORY_RESET "sun-history-reset" /* RT_EXT_SUN_HISTORY_RESET resets RR context B only                  */
#define RT_FEATURE_FSR_GAME_INPUT   "fsr-game-input"    /* the game's colour buffer as FSR input                               */
#define RT_FEATURE_REFL_ROUGH     "refl-rough"      /* RT_EXT_REFL_DFG / _SO / _FOG and extFlags.z / .w                      */
#define RT_FEATURE_LIGHTING_LOOK    "lighting-look"     /* RT_CF_LOOK / RT_CF_LOOK_FLOOR, RT_EXT_LOOK_GUARD                       */
#define RT_FEATURE_SUN_PBR          "sun-pbr"           /* RtFrameExtSunPbr, RT_EXT_SUNPBR*, RT_SHARED_SUN_MASK, RT_FF_SUN_MASK */

/* ---- frame flags (RtFrameParams.flags and RtPrewarm frameFlags; neither is a (ctx) bit). The textures behind them are
 * created at PREWARM only when the bit is in the RtPrewarm flags, and released by a PREWARM without it. ---- */
#define RT_FF_STENCIL        0x2000u   /* RT_SHARED_STENCIL exists and C# wrote it this frame (at BeforeLighting)         */
#define RT_FF_SKIN_MOTION    0x4000u   /* RT_SHARED_SKIN_MOTION exists; the skin motion pass runs this frame               */

/* ---- RtPrewarm frameFlags only (1.4): the RR resolution scale of the frames to come.
 * Bit 31 set = bits 16..25 hold the RtFrameConstants.dyn.w the host will send, in thousandths (0 = dyn.w 0 = full resolution /
 * debug-rr-scale.txt). PREWARM then builds the frame resources and context A at the scale that dyn.w gives (no re-creation at
 * the first FRAME_BEGIN). Native removes bits 16..25 and 31 before it stores the flags (no RT_FF_* bit lives there). Without
 * bit 31: as before (the newest FRAME_BEGIN's scale, else the file). An older 1.4 DLL ignores these bits. ---- */
#define RT_PREWARM_DN_GIVEN  0x80000000u                 /* bits 16..25 are valid                                      */
#define RT_PREWARM_DN_SHIFT  16
#define RT_PREWARM_DN_MASK   (0x3FFu << RT_PREWARM_DN_SHIFT)  /* dyn.w x 1000, 0..1000                               */
/* RtPrewarm frameFlags bit 30 (1.4): "staged". The host pauses ray
 * tracing and issues RT_EVENT_PREWARM again every frame until RtGetSharedGeneration changes, so native may build a size change
 * over several render events. Only a size change is staged; native removes the bit before it stores the flags. A DLL older than
 * this bit ignores it and builds in one event. */
#define RT_PREWARM_STAGED    0x40000000u

/* ---- shared textures (RtGetSharedTexture; same generation as the render-size set; NULL from a DLL without the word, and
 * NULL for view 1 from RtViewGetSharedTexture) ---- */
#define RT_SHARED_CLOUD         10   /* "cloud-shadows": R8_UNORM N x N (N = RtSetCloudCookie size <= RT_CLOUD_MAX); C# copies
                                      * the sun's cookie into it (sampled wrap + bilinear as t25)                          */
#define RT_SHARED_SKIN_MOTION   11   /* "skin-motion": R16G16_FLOAT render size; native writes the characters' UV motion
                                      * (current - previous, Unity's sign), C# merges it into the FSR / FG motion          */
#define RT_SHARED_STENCIL       12   /* "stencil-mask": R8_UNORM render size: 0 none, 0.5 character, 1 hands (C# writes it
                                      * at BeforeLighting from the game's stencil)                                          */

/* ---- render events ---- */
#define RT_EVENT_CLOUD_PREWARM      0x740B   /* data = null: creates / re-creates RT_SHARED_CLOUD at the size stored by
                                              * RtSetCloudCookie. 0x740C..0x740F stay free.                                 */
#define RT_EVENT_FSR_PREWARM_SCOPE  0x7424   /* as RT_EVENT_FSR_PREWARM / DISPATCH / RELEASE, for FSR context 1 (scope);       */
#define RT_EVENT_FSR_DISPATCH_SCOPE 0x7425   /*       data as for context 0. Routed outside the RT Healthy() gate.            */
#define RT_EVENT_FSR_RELEASE_SCOPE  0x7426   /*       0x7427..0x742F stay reserved.                                            */
#define RT_FSR_CTX_MAIN             0        /* RtFsrGetStatsEx ctx                                                          */
#define RT_FSR_CTX_SCOPE            1

/* ---- frame extension block (feature "frame-ext"; native fills cb b0 bytes 944..1007 from it, 1008..1023 = 0) ----------
 * kCbStride is 1024: the bytes after gSpecOcc (928..943) are free for it. Bindings.hlsli: gCloud, gCloudU, gCloudV, gExtFlags
 * (944..1007), gExtReserved (1008..1023, 0).
 * View 1 (scope): native copies the gCloud* rows and the CLOUD bits of extFlags.x only; everything else is 0 there.
 * A slot without an ext block this frame (or a DLL without the word) = all zero = every 1.4 feature off. */
#define RT_EXT_CLOUD_SUN_AT_HIT   0x01u   /* cloud cookie on the sun-at-hit term (HitShade.hlsli, trace_gi.hlsl)               */
#define RT_EXT_CLOUD_SHAFTS       0x02u   /* cloud cookie on the sun-shaft march (SunShafts.hlsli)                              */
#define RT_EXT_SPEC_TABLE         0x04u   /* reflection hits add specular from the t24 table (strength extFlags.y)               */
#define RT_EXT_STENCIL_FP_MOTION  0x08u   /* CSPrepare takes the first-person "hands" pixels from t26 (else the depth rule)      */
#define RT_EXT_SKIN_MOTION        0x10u   /* the skin motion pass (pass 12) writes u30 / RT_SHARED_SKIN_MOTION                   */
#define RT_EXT_LOOK_GUARD         0x400u  /* 1.5: t26 holds this frame's character / hands mask; the look bound keeps
                                         * the Game band there. Native clears it without RT_FF_STENCIL (as STENCIL_FP_MOTION)    */
#define RT_EXT_USED_MASK          0x41Fu  /* 1.5 (was 0x1F); 0x80..0x200 reflection bits; bits 11..31 free                       */
#define RT_EXT_SUN_HISTORY_RESET  0x20u   /* "sun-history-reset": this frame resets only the sun-shadow
                                         * denoiser history (RR context B), the GI / reflection history stays; main view only     */
#define RT_EXT_VIEW1_MASK         (RT_EXT_CLOUD_SUN_AT_HIT | RT_EXT_CLOUD_SHAFTS)
/* Reflection bits (1.5, feature "refl-rough"; main view only: view 1 has no reflection constants):
 *   RT_EXT_REFL_DFG  our reflection weight = split-sum DFG + multiscatter in linear F0 (Refl.hlsli RtReflDfgWeight)
 *   RT_EXT_REFL_SO   specular occlusion in full from perceptual roughness 0.2 down to 0.1 (Refl.hlsli RtSpecOcc)
 *   RT_EXT_REFL_FOG  the game's TOD height fog on reflection hits (trace_refl.hlsl RtReflFogAmount):
 *                    extFlags.z = asuint(TOD_Scattering.GlobalDensity), extFlags.w = f16 HeightFalloff | f16 ZeroLevel << 16.
 *   Native keeps z / w only with RT_EXT_REFL_FOG (z finite, clamped 0..1; w zero when a half is not finite), else 0. */
#define RT_EXT_REFL_DFG           0x80u
#define RT_EXT_REFL_SO            0x100u
#define RT_EXT_REFL_FOG           0x200u
#define RT_EXT_REFL_MASK          (RT_EXT_REFL_DFG | RT_EXT_REFL_SO | RT_EXT_REFL_FOG)
#define RT_FRAME_EXT_CB_OFFSET    944u    /* where native copies the block inside the slot's constant buffer                     */
typedef struct RtFrameExt {
    RtFloat4 cloud;               /*  0 -> cb 944 gCloud: x strength 0..1 (0 = off), y 1 / cookieSize (1/m), zw uv offset          */
    RtFloat4 cloudU;              /* 16 -> cb 960 gCloudU: xyz the cookie's u row (world -> cookie space), w 0                   */
    RtFloat4 cloudV;              /* 32 -> cb 976 gCloudV: xyz the cookie's v row, w 0                                             */
    RtUInt4  extFlags;            /* 48 -> cb 992 gExtFlags: x RT_EXT_*, y asuint(spec strength 0..1), z 0, w 0                    */
                                  /*    with RT_EXT_REFL_FOG z / w = the TOD fog words (see RT_EXT_REFL_FOG)       */
} RtFrameExt;                     /* 64 */
/* [M] Into the ext block of ring slot (0..3), next to RtSubmitFrame of the same slot; read at that slot's FRAME_BEGIN.
 * Returns 0, or -RT_STATUS_BAD_PARAMS (-22) for a slot out of range / NULL. */
RT_API int32_t RtSubmitFrameExt(int32_t slot, const RtFrameExt* ext);              /* 52, Frame.cpp */

/* ==== Sun detail (1.5, feature "sun-pbr"): linear sun re-shade + material sheen (shaders/SunRelight.hlsli) ====
 * RtSubmitFrameExt reads 16 more bytes after the 64-byte block when ext->extFlags.x has RT_EXT_SUNPBR: pass an RtFrameExtSunPbr
 * (cast &x.base). Without the bit nothing more is read (every older caller unchanged). Native copies the tail to cb 1008
 * (gSunPbr) after sanitising it at FRAME_BEGIN (main view only; view 1 reads 0):
 *   sunPbr.x  UNORM8 strengths: bits 0..7 sun re-shade s, 8..15 F0 floor, 16..23 foliage transmission k, 24..31 re-shade specular (0 = off)
 *   sunPbr.yzw asuint(the game's _LightColor rgb) = sun.color x sun.intensity as the deferred sun pass multiplies it (finite, 0..64)
 * Native zeroes the sun re-shade and foliage transmission without this frame's sun mask (RT_SHARED_SUN_MASK and RT_FF_SUN_MASK in the frame's flags), the F0
 * floor and foliage transmission without this frame's character mask (RT_SHARED_STENCIL and RT_FF_STENCIL), all of it without the Sun composite
 * kernels; when no strength is left RT_EXT_SUNPBR / _FD are cleared and the frame runs the 1.4 composite (bit-identical).
 * RT_SHARED_SUN_MASK (13): R8_UNORM render size, created at a PREWARM with RT_FF_SUN_MASK (like 12); C# copies the sun's final
 * screen-space mask (the game's PCF mask x our ray-traced shadow) into it at the end of E2 and sets RT_FF_SUN_MASK that frame.
 * Shader t28 SunMask. Debug view 43 RT_DEBUG_SUNPBR (r darker / g brighter x 4, b foliage transmission x 4). */
#define RT_EXT_SUNPBR             0x800u
#define RT_EXT_SUNPBR_FD          0x1000u /* the re-shade divides the median p0 view rim (fd) out of the albedo                 */
#define RT_EXT_SUNPBR_MASK        (RT_EXT_SUNPBR | RT_EXT_SUNPBR_FD)
#define RT_SHARED_SUN_MASK        13
#define RT_FF_SUN_MASK            0x8000u /* RtPrewarm: create RT_SHARED_SUN_MASK; frame: C# copied this frame's mask into it  */
#define RT_DEBUG_SUNPBR           43u
typedef struct RtFrameExtSunPbr {
    RtFrameExt base;              /*  0 the 1.4 block (extFlags.x has RT_EXT_SUNPBR)                                             */
    RtUInt4    sunPbr;            /* 64 -> cb 1008 gSunPbr                                                                         */
} RtFrameExtSunPbr;               /* 80 */

/* ---- cloud shadows (feature "cloud-shadows") ---- */
#define RT_CLOUD_FMT_R8   1u      /* RtSetCloudCookie format: R8_UNORM                                                    */
#define RT_CLOUD_MAX      1024    /* largest cookie side                                                                  */
/* [M] Stores the cookie size / format; RT_EVENT_CLOUD_PREWARM then creates RT_SHARED_CLOUD (size x size). size 0 = release.
 * Returns 0, or -RT_STATUS_BAD_PARAMS (-22) for a size outside 0..RT_CLOUD_MAX or an unknown format. */
RT_API int32_t RtSetCloudCookie(int32_t size, uint32_t format);                    /* 54, Frame.cpp */

/* ---- material spec table (feature "material-spec"; t24 MaterialSpec, StructuredBuffer<float4>: rgb F0 linear, a smoothness).
 * Same rules as RtSceneSetEmission: before BUILD_SCENE = the initial table; later = pending updates applied at the next
 * main-view FRAME_BEGIN (inside RT_STAGE_SCENE_UPDATE). Returns 0 or an RtStatus (negative); rows with an out-of-range
 * materialRow are counted and ignored. ---- */
typedef struct RtMaterialSpecDesc {
    int32_t  materialRow;         /*  0 global material index (RtSceneAddMaterials order)                                 */
    float    f0r, f0g, f0b;       /*  4 specular F0, linear                                                                 */
    float    smoothness;          /* 16 0..1                                                                                */
    uint32_t flags;               /* 20 0 (reserved)                                                                        */
    uint32_t reserved[2];         /* 24 0                                                                                   */
} RtMaterialSpecDesc;             /* 32 */
RT_API int32_t RtSceneSetMaterialSpec(const RtMaterialSpecDesc* rows, int32_t count);   /* 53, Scene.cpp */

/* ---- shadow-only rows (feature "shadow-only-rows"): RtMaterialDesc.flags bit 1. Native writes Materials[row].a = -1; sun and
 * light-shadow rays keep the row, GI / AO / reflection / lamp rays ignore it (non-opaque geometry for those rows only). ---- */
#define RT_MAT_SHADOW_ONLY   0x00000002u

/* ---- FSR context 1 (feature "fsr-scope") ---- */
/* [M] any thread; cheap copy. ctx RT_FSR_CTX_MAIN = RtFsrGetStats; RT_FSR_CTX_SCOPE = the scope context. out->structSize must be
 * sizeof(RtFsrStats). Returns 0, or -RT_STATUS_BAD_PARAMS (-22) for an unknown ctx / structSize. */
RT_API int32_t RtFsrGetStatsEx(int32_t ctx, RtFsrStats* out);                      /* 55, Fsr.cpp */

/* ---- debug views (mode.y): 34 stays "(not used in this build)" ---- */
#define RT_DEBUG_CLOUD        35u   /* the cloud cookie at the primary surface                                            */
#define RT_DEBUG_HIT_SPEC     36u   /* Spec.hlsli RtDebugHitSpec, drawn by the composite: hit F0 / smoothness             */
#define RT_DEBUG_STENCIL      37u   /* the stencil mask (t26)                                                              */
#define RT_DEBUG_SKIN_MOTION  38u   /* SkinMotion.hlsli RtDebugSkinMotion, drawn by the composite: skin motion x 10       */
#define RT_DEBUG_VIEW_COUNT_14 39u  /* C# RtConfig.DebugViewCount from 1.4                                                 */

/* ---- registers and passes (shaders; 1.4 raises RT_ROOTSIG and kSrvCount 24 -> 28, kUavCount 29 -> 31; gaps = null views):
 *   t24 MaterialSpec, t25 CloudCookie Texture2D<float> wrap + bilinear, t26 StencilMask Texture2D<float>,
 *   t27 SkinPrevPos ByteAddressBuffer; u29 stays reserved and unused; u30 SkinMotionOut RG16F render size.
 *   Pass id 12 = RT_PASS_SKIN_MOTION (13+ free). No new RtStage and no query pair; native timeline marks 230..239 are
 *   reserved for the skin motion pass. Not used in 1.4 (stay free): lights.w bit 31, ray.z bits 25..31, mode.x bits 16..19 / 21..31,
 *   typeFlags bits 29..31, RtStage 17th entry. */

/* ==== The D3D11 pass (1.5), native/D3D11Pass.cpp ======================================================================
 * Our own D3D11 work on UNITY's D3D11 device inside a Unity plug-in render event (no D3D12, no fence, no copy), with the
 * immediate context's state saved and restored exactly. Independent of ray tracing: no RtInit needed, not gated by
 * RtGetStatus, its own SEH guard (a crash stops only this pass). Feature word "d3d11-pass" (exports 57-59 present; 56 = RtDebugPostTimes).
 * Two plug points ("passes"): 0 = the camera slot (Harmony prefix on PrismEffects.OnRenderImage -> Graphics.ExecuteCommandBuffer),
 * 1 = the G-buffer fix-up slot (FPS camera BeforeLighting). Ops 0 / 1 below are simple built-in operations.
 * Render events go through THEIR OWN callback (RtD3D11PassGetEventFunc), not RtGetRenderEventFunc. data = (void*)slot.
 * Kill switch: flags without RT_D3D11P_ENABLE = the event returns at once (nothing touched); a file "d3d11pass-off.txt" in the
 * RtInit plugin folder = off for the session; any refusal, D3D error, SEH or (VERIFY) state difference = off for the session
 * (status KILLED, reason in RtD3D11PassStats.text; C# then keeps the game's path). */
#define RT_EVENT_D3D11P_CAM      0x7430   /* data = (void*)slot: pass 0 (camera slot)                                      */
#define RT_EVENT_D3D11P_FIXUP    0x7431   /* data = (void*)slot: pass 1 (G-buffer fix-up slot)                             */
#define RT_EVENT_D3D11P_RELEASE  0x7432   /* data = null: drop views, shaders, states, queries (resize, raid end). 0x7433..0x743F reserved */
#define RT_D3D11P_PASS_CAM       0
#define RT_D3D11P_PASS_FIXUP     1
#define RT_D3D11P_ENABLE         0x01u    /* do the work (0 = skip: the kill switch from C#)                               */
#define RT_D3D11P_DRAW           0x02u    /* full-screen triangle into an RTV of texDst (else: compute into a UAV of texDst) */
#define RT_D3D11P_VERIFY         0x04u    /* snapshot the whole context state before and after and compare (debug; ~+30 us)  */
#define RT_D3D11P_SWAP_STATE     0x08u    /* save/restore through ID3D11DeviceContext1::SwapDeviceContextState (else Get/Set) */
#define RT_D3D11P_NO_TIMING      0x10u    /* no D3D11 timestamp queries                                                     */
#define RT_D3D11P_STATUS_IDLE    0        /* never ran                                                                      */
#define RT_D3D11P_STATUS_OK      1
#define RT_D3D11P_STATUS_KILLED  2        /* off for the session (refusal, D3D error, exception, state difference)          */
#define RT_D3D11P_STATUS_OFF_FILE 3       /* d3d11pass-off.txt                                                              */
#define RT_FEATURE_D3D11_PASS    "d3d11-pass"
typedef struct RtD3D11PassParams {
    uint32_t structSize;             /* sizeof(RtD3D11PassParams) = 72                                                    */
    uint32_t flags;                  /* RT_D3D11P_*                                                                       */
    void*    texSrc;                 /* ID3D11Texture2D* (GetNativeTexturePtr): SRV-bindable, 1 sample, 1 slice            */
    void*    texDst;                 /* ID3D11Texture2D*: UAV-bindable (compute) or RTV-bindable (DRAW); != texSrc        */
    int32_t  rect[4];                /* x, y, width, height in texels (the same in src and dst); width or height 0 = all of dst */
    float    knobs[4];               /* ops 0 / 1: knobs[0] = k                                                           */
    uint32_t op;                     /* 0 = dst.rgb = saturate(src.rgb * k), a = 1; 1 = dst = (src.rgb, src.a * k)         */
    uint32_t reserved[3];
} RtD3D11PassParams;                 /* 72 */
typedef struct RtD3D11PassStats {
    uint32_t structSize;             /* sizeof(RtD3D11PassStats) = 232                                                    */
    int32_t  status;                 /* RT_D3D11P_STATUS_*                                                                */
    uint32_t runs[2];                /* events that did their work, per pass                                              */
    uint32_t skipped[2];             /* events that found the pass off (flags) or no params for the slot                  */
    uint32_t verifyRuns, verifyMismatches;
    float    gpuMs[2], gpuMsAvg[2];  /* D3D11 timestamps around the work (not the save/restore); -1 = none yet             */
    float    cpuUs[2], cpuUsAvg[2];  /* render-thread microseconds of the whole event body                                 */
    float    guardUs[2];             /* of which state save + restore (last event)                                         */
    char     text[160];              /* why it is off / the last refusal; "" while healthy                                 */
} RtD3D11PassStats;                  /* 232 */
RT_API void*   RtD3D11PassGetEventFunc(void);                                   /* 57 [M] UnityRenderingEventAndData        */
RT_API int32_t RtD3D11PassSubmit(int32_t pass, int32_t slot, const RtD3D11PassParams* p);  /* 58 [M] copy into the ring; 0, or
                                     -RT_STATUS_BAD_PARAMS (structSize / pass); returns the status (> 0) once KILLED / OFF_FILE */
RT_API int32_t RtD3D11PassGetStats(RtD3D11PassStats* out);                       /* 59 [M] 0 or -RT_STATUS_BAD_PARAMS        */
/* ==== end D3D11 pass ================================================================================================= */

/* ==== The camera stage (1.5), native/Camera.cpp =======================================================================
 * Our own camera stage in the Prism slot: it replaces PrismEffects' HDR->LDR step (and, in C#, UltimateBloom,
 * BloomAndFlares and CC_Vintage) on the raid FPS camera. Runs on the D3D11 pass executor (D3D11Pass.cpp): C# submits
 * RtD3D11PassParams with op = RT_D3D11P_OP_CAMERA for pass 0 plus RtCameraParams for the same slot, then issues
 * RT_EVENT_D3D11P_CAM through RtD3D11PassGetEventFunc. All work is in linear light (buffer decoded with 2.2):
 *   Exposure  64-bin log2 histogram (1/4 res, centre-weighted), log mean between two percentiles, target ev clamped to
 *             [evMin, evMax], adaptation ev += (target - ev)(1 - exp(-dt / tau)) (tau by direction: frame-rate independent)
 *   Glow      energy-conserving lens glow: 6-level pyramid (1/2 .. 1/64), out = lerp(in, glow, k) (no threshold, no add)
 *   WB        3x3 matrix (linear RGB) from C#
 *   Vignette  cos(field angle)^p from tan(half fov) x / y
 *   Tone      hue-preserving: the curve acts on max(R, G, B), RGB scaled, path to white at the top (since 1.5: in the
 *             toe on luminance instead, toeNorm; dark saturated colours then keep the grey curve's luminance). Colour "game": the
 *             game's own Filmic shape (Prism toneValues / secondaryToneValues) + the game's LUT (CC_Vintage texture, its
 *             CC_LookupFilter indexing, amount); "neutral": a monotone cubic through (stops from targetLin, display code)
 *             points, no LUT (calib moves only the exposure, not the curve)
 *   Dither    triangular blue-noise dither of ditherLsb LSB before the 8-bit store
 * Exposure state lives on the GPU (no CPU readback in the frame); RtCameraGetStats reads it a few frames late. Feature
 * word "camera-stage" (exports 60-61). Kill switch = the executor's (status KILLED / OFF_FILE: C# keeps the game's path). */
#define RT_D3D11P_OP_CAMERA       2u      /* RtD3D11PassParams.op for pass 0: the camera stage (0 / 1 = the D3D11 pass stand-ins) */
#define RT_CAM_FIXED_EV           0x01u   /* exposure = evFixed (no metering decision; the histogram still runs for the stats)   */
#define RT_CAM_HOLD               0x02u   /* keep the current exposure (manual pin)                                              */
#define RT_CAM_RESET              0x04u   /* exposure jumps to its target this frame (new raid, teleport)                       */
#define RT_CAM_SYNC_STATS         0x10u   /* debug only: read the GPU state back inside the event (blocking)                    */
#define RT_CAM_DEBUG_ENERGY       0x20u   /* debug only: sum linear luminance before / after the glow (twin final kernel)       */
#define RT_CAM_COLOUR_NEUTRAL     0u
#define RT_CAM_COLOUR_GAME        1u
#define RT_CAM_NEUTRAL_MAX        12      /* control points of the neutral curve                                                */
#define RT_FEATURE_CAMERA_STAGE   "camera-stage"
typedef struct RtCameraParams {
    uint32_t structSize;             /* sizeof(RtCameraParams) = 288                                                       */
    uint32_t flags;                  /* RT_CAM_*                                                                            */
    void*    texLut;                 /* ID3D11Texture2D*: game LUT strip, 512x512 = 64^3 as 8x8 tiles (CC_LookupFilter); null = none */
    float    dt;                     /* seconds since the previous camera frame (C# clamps; 0 = no adaptation step)         */
    uint32_t frameIndex;             /* dither sequence                                                                     */
    uint32_t colour;                 /* RT_CAM_COLOUR_*                                                                     */
    float    lutAmount;              /* "game": LUT blend (CC_Vintage.amount); ignored for "neutral"                        */
    float    targetLin;              /* the metered key is exposed to targetLin x calib (linear buffer units; game: grey^2.2) */
    float    calib;                  /* metering calibration (log-mean meter against the game's arithmetic mean)            */
    float    evMin, evMax;           /* log2 exposure limits                                                                */
    float    tauBright, tauDark;     /* adaptation time constants (s): exposure going down (scene brighter) / going up      */
    float    pctLo, pctHi;           /* metering percentiles (0.40 / 0.95)                                                  */
    float    centreSigma, centreFloor; /* centre weight exp(-r^2 / 2 sigma^2), r in frame heights; weight floor at the edges */
    float    evFixed;                /* RT_CAM_FIXED_EV                                                                     */
    float    glow;                   /* lens glow share k (0 = off: the pyramid is skipped)                                 */
    float    wb[12];                 /* 3x3 white balance, rows in [0..2], [4..6], [8..10] (3, 7, 11 ignored); identity = off */
    float    sat;                    /* saturation around luminance before the curve (1 = unchanged)                        */
    float    whiteStart;             /* display level of the norm where the path to white starts (>= 1 = off)               */
    float    vigTanX, vigTanY;       /* tan(half field of view) horizontal / vertical                                       */
    float    vigPow;                 /* cos(field angle)^vigPow (0 = off)                                                   */
    float    ditherLsb;              /* dither amplitude in 8-bit LSB (1 = triangular +-1; 0 = off)                         */
    float    game[6];                /* the game's Filmic: toneValues xyz (A, B, C), secondaryToneValues xyz (toe, D, unused) */
    float    neutral[2 * RT_CAM_NEUTRAL_MAX];  /* (stops from the key, display code) pairs, stops ascending                */
    uint32_t neutralCount;           /* 2..RT_CAM_NEUTRAL_MAX                                                               */
    float    toeNorm[2];             /* (was reserved[0..1]): stops of LUMINANCE from targetLin where the curve's */
                                     /* norm slides from luminance (<= [0]) to max(R, G, B) (>= [1]), smoothstep; [1] <= [0] = off  */
    uint32_t reserved;               /* (was reserved[2])                                                                   */
} RtCameraParams;                    /* 288 */
typedef struct RtCameraStats {
    uint32_t structSize;             /* sizeof(RtCameraStats) = 128                                                         */
    int32_t  lutState;               /* 0 no LUT, 1 in use, -1 refused (size / format; the stage runs without it)           */
    uint32_t frames;                 /* camera events recorded                                                              */
    uint32_t statsFrame;             /* the event (count of frames) the values below were read back from; 0 = none yet     */
    float    ev, evTarget;           /* log2 exposure applied / its target                                                  */
    float    keyLog2;                /* metered key, log2 linear luminance                                                  */
    float    pLoLog2, pHiLog2;       /* the two percentiles, log2 luminance                                                 */
    float    weight;                 /* histogram weight total (samples x centre weight)                                    */
    float    gpuMs[4];               /* meter (histogram + adaptation), glow, final, whole stage (last read); -1 none       */
    float    gpuMsAvg[4];            /* running means                                                                       */
    double   energyIn, energyOut;    /* RT_CAM_DEBUG_ENERGY (+ SYNC): sums of linear luminance before / after the glow     */
    uint32_t width, height;          /* frame size of the last event                                                        */
    char     text[32];               /* "" or the last notice (LUT refused, ...)                                            */
} RtCameraStats;                     /* 128 */
RT_API int32_t RtCameraSubmit(int32_t slot, const RtCameraParams* p);   /* 60 [M] copy into the ring; 0, -RT_STATUS_BAD_PARAMS
                                     (structSize / counts), or the executor status (> 0) once KILLED / OFF_FILE              */
RT_API int32_t RtCameraGetStats(RtCameraStats* out);                    /* 61 [M] 0 or -RT_STATUS_BAD_PARAMS               */
/* ==== end camera stage =============================================================================================== */
/* ==== The G-buffer fix-up (1.5), native/Fixup.cpp ======================================================================
 * Runs on the D3D11 pass executor (D3D11Pass.cpp: state save/restore, kill switch, timing): pass RT_D3D11P_PASS_FIXUP with
 * RtD3D11PassParams.op = RT_D3D11P_OP_FIXUP, texSrc = a copy of GBuffer1, texDst = our "fixed" GBuffer1 (RGBA8; UAV for compute,
 * RTV with RT_D3D11P_DRAW), rect = the region (0 = all). The rest of the inputs come from RtFixupSubmit for the same slot.
 * C# (RtFixup.cs, E1 = FPS camera BeforeLighting): CopyTexture GBuffer1 -> copy; event RT_EVENT_D3D11P_FIXUP; CopyTexture
 * fixed -> BuiltinRenderTextureType.GBuffer1, before the game's lights and our own G-buffer copies.
 * Every pixel the features leave alone is written back bit-exact; on any refusal inside the pass the copy is passed through
 * unchanged (then the pass is KILLED for the session as every D3D11 pass refusal is). Feature word "gbuffer-fixup".
 * Specular AA (RT_FIXUP_SPECAA): kernel roughness from the screen-space variance of the GBuffer2 normals over the 4 neighbours on
 * the same plane (Tokuyoshi & Kaplanyan 2019 / Kaplanyan et al. 2016), alpha'^2 = alpha^2 + min(2 sigma^2 k var, kappa), written
 * as smoothness 1 - sqrt(alpha'); F0 x max((alpha / alpha')^e, floor) keeps the gamma branch's highlight energy.
 * Horizon fade (RT_FIXUP_HORIZON): F0 x saturate(1 + k R.Ng)^2 where the mirror direction of the shading normal goes below the
 * depth-derived geometric normal (Jimenez et al. 2016), only where normals vary (normal-mapped detail). Later features in the same pass: F0 floor, wetting (reserved). */
#define RT_D3D11P_OP_FIXUP       3u       /* RtD3D11PassParams.op on pass 1: the G-buffer fix-up (0 / 1 = D3D11 pass stand-ins, 2 = camera) */
#define RT_FIXUP_SPECAA          0x01u    /* specular anti-aliasing (smoothness + F0 energy)                              */
#define RT_FIXUP_HORIZON         0x02u    /* reflection horizon fade (F0)                                                 */
#define RT_FIXUP_F0_FLOOR        0x04u    /* reserved: dielectric F0 floor in the G-buffer (f0[])                          */
#define RT_FIXUP_WET             0x08u    /* reserved: porosity wetting (wet[], texAux)                                    */
#define RT_FIXUP_IMPLEMENTED     0x03u    /* the bits this DLL acts on; other bits are ignored                             */
#define RT_FEATURE_FIXUP         "gbuffer-fixup"
typedef struct RtFixupParams {
    uint32_t structSize;             /* sizeof(RtFixupParams) = 256                                                       */
    uint32_t features;               /* RT_FIXUP_*; 0 = copy through                                                      */
    void*    texGb2;                 /* ID3D11Texture2D*: copy of GBuffer2 (world normal x 0.5 + 0.5, R10G10B10A2)          */
    void*    texDepth;               /* ID3D11Texture2D*: raw device depth, R32 float (reversed Z: 0 = far / sky)           */
    void*    texAux[3];              /* reserved (wetting: GB0 copy, fixed GB0, weather depth map); NULL                   */
    float    clipToView[16];         /* row-major: inverse of the jittered GPU projection (GL.GetGPUProjectionMatrix(proj, true)) */
    float    worldToView[12];        /* row-major rows 0..2 of the world-to-view matrix (only the rotation is used)          */
    float    specAA[4];              /* x strength k (variance scale, 1 = paper), y kappa (max kernel roughness^2, 0.18),
                                        z energy exponent e (0.75), w F0 factor floor (0.25)                               */
    float    horizon[4];             /* x horizon fade k (1.3), y plane tolerance (sin of the largest tap angle off the plane, 0.25),
                                        z normal-difference noise floor (|dn|^2, 1.5e-5: 10-bit normals), w step ratio (2;
                                        a tap further than ratio x the other side's step is another surface; <= 0 off)        */
    float    f0[4];                  /* reserved: F0 floor                                                                 */
    float    wet[4];                 /* reserved: wetting                                                                  */
    float    guard[4];               /* x min cos between a shading normal and the depth plane's normal (0.5; <= -1 off),
                                        for the pixel (else left alone) and each tap (else not counted); yzw 0              */
    uint32_t reserved[4];
} RtFixupParams;                     /* 256 */
RT_API int32_t RtFixupSubmit(int32_t slot, const RtFixupParams* p);   /* 62 [M] copy into the ring (slot & 3); 0 or -RT_STATUS_BAD_PARAMS */
/* ==== end G-buffer fix-up ============================================================================================ */

#ifdef __cplusplus
} /* extern "C" */
static_assert(sizeof(RtFrameConstants) == 880, "RtFrameConstants v2");
static_assert(offsetof(RtFrameConstants, sun) == 736 && offsetof(RtFrameConstants, lights) == 752 &&
              offsetof(RtFrameConstants, lamp) == 768 && offsetof(RtFrameConstants, masks) == 784 &&
              offsetof(RtFrameConstants, ray) == 800 && offsetof(RtFrameConstants, foliage) == 816 &&
              offsetof(RtFrameConstants, dyn) == 832 && offsetof(RtFrameConstants, reserved0) == 848 &&
              offsetof(RtFrameConstants, reserved1) == 864, "RtFrameConstants offsets must match cbuffer RtFrame in Bindings.hlsli");
static_assert(sizeof(RtFrameParams) == 944 && offsetof(RtFrameParams, texIndoor) == 56 && offsetof(RtFrameParams, gpu) == 64, "RtFrameParams layout");
static_assert(sizeof(RtLightDesc) == 80 && sizeof(RtInstanceUpdate) == 64, "light and instance-update struct sizes");
static_assert(offsetof(RtLightDesc, boxX) == 64 && offsetof(RtLightDesc, cookie) == 76, "RtLightDesc tail layout");
static_assert(offsetof(RtLightDesc, typeFlags) == 28 && offsetof(RtLightDesc, dir) == 32 && offsetof(RtLightDesc, tangentOct) == 60, "RtLightDesc layout");
static_assert(offsetof(RtInstanceUpdate, instance) == 48 && offsetof(RtInstanceUpdate, flags) == 56, "RtInstanceUpdate layout");
static_assert(RT_SHARED_INDOOR == 6 && RT_SHARED_COUNT == 7 && RT_STAGE_SCENE_UPDATE == 11, "shared texture and stage enums");
static_assert(RT_STAGE_TRACE_REFL == 12 && RT_STAGE_RR_REFL == 13 && RT_STAGE_DIRECT == 14 && RT_STAGE_COUNT_USED == 16 && RT_STAGE_TRACE_SHAFTS == 15, "stage enums");
static_assert(sizeof(RtReflParams) == 64 && offsetof(RtReflParams, refl) == 16 && offsetof(RtReflParams, knobs) == 48, "RtReflParams layout");
static_assert(sizeof(RtMeshDesc) == 48 && sizeof(RtSubmeshDesc) == 16, "mesh layout");
static_assert(sizeof(RtMaterialDesc) == 16 && sizeof(RtInstanceDesc) == 64, "instance layout");
static_assert(sizeof(RtStats) == 200, "RtStats layout");
static_assert(sizeof(RtTimelineStatus) == 32, "RtTimelineStatus layout");
static_assert(sizeof(RtPostTimes) == 168 && offsetof(RtPostTimes, sumMs) == 24 && offsetof(RtPostTimes, count) == 120, "RtPostTimes layout");
static_assert(sizeof(RtCaptureStatus) == 64 && offsetof(RtCaptureStatus, mbPerFrame) == 36 && offsetof(RtCaptureStatus, gpuMsMean) == 56, "RtCaptureStatus layout");
/* skinned characters */
static_assert(sizeof(RtSkinMeshDesc) == 112 && offsetof(RtSkinMeshDesc, positions) == 16 && offsetof(RtSkinMeshDesc, boneCount) == 48 &&
              offsetof(RtSkinMeshDesc, submeshes) == 56 && offsetof(RtSkinMeshDesc, d3d11) == 64, "RtSkinMeshDesc layout");
static_assert(sizeof(RtSkinPart) == 32 && offsetof(RtSkinPart, r) == 16, "RtSkinPart layout");
static_assert(sizeof(RtSkinPose) == 80 && offsetof(RtSkinPose, rootToWorld) == 16 && offsetof(RtSkinPose, flags) == 64, "RtSkinPose layout");
static_assert((RT_LIGHTF_SKIP_LOCAL & 0xFFu) == 0 && RT_INST_SKIN_SLOT != RT_INST_CULL_BACK, "skin flag values");
/* 1.3 */
static_assert(sizeof(RtEmissionDesc) == 32 && offsetof(RtEmissionDesc, flags) == 16, "RtEmissionDesc layout");
static_assert(sizeof(RtViewStats) == 168 && offsetof(RtViewStats, gpuMs) == 32 && offsetof(RtViewStats, gpuMsAvg) == 96 &&
              offsetof(RtViewStats, rrMB) == 160, "RtViewStats layout");
static_assert(sizeof(RtFsrConfig) == 48 && offsetof(RtFsrConfig, ffxDir) == 8 && offsetof(RtFsrConfig, providerId) == 16 &&
              offsetof(RtFsrConfig, cfgFlags) == 24 && offsetof(RtFsrConfig, reserved) == 32, "RtFsrConfig layout");
static_assert(sizeof(RtFsrFrameParams) == 112 && offsetof(RtFsrFrameParams, slot) == 4 && offsetof(RtFsrFrameParams, color) == 8 &&
              offsetof(RtFsrFrameParams, depth) == 16 && offsetof(RtFsrFrameParams, motionVectors) == 24 && offsetof(RtFsrFrameParams, colorOpaqueOnly) == 32 &&
              offsetof(RtFsrFrameParams, colorPreUpscale) == 40 && offsetof(RtFsrFrameParams, output) == 48 && offsetof(RtFsrFrameParams, jitterOffsetX) == 56 &&
              offsetof(RtFsrFrameParams, jitterOffsetY) == 60 && offsetof(RtFsrFrameParams, motionVectorScaleX) == 64 && offsetof(RtFsrFrameParams, motionVectorScaleY) == 68 &&
              offsetof(RtFsrFrameParams, renderWidth) == 72 && offsetof(RtFsrFrameParams, renderHeight) == 76 && offsetof(RtFsrFrameParams, upscaleWidth) == 80 &&
              offsetof(RtFsrFrameParams, upscaleHeight) == 84 && offsetof(RtFsrFrameParams, sharpness) == 88 && offsetof(RtFsrFrameParams, frameTimeDelta) == 92 &&
              offsetof(RtFsrFrameParams, cameraNear) == 96 && offsetof(RtFsrFrameParams, cameraFar) == 100 && offsetof(RtFsrFrameParams, cameraFovAngleVertical) == 104 &&
              offsetof(RtFsrFrameParams, flags) == 108, "RtFsrFrameParams layout (AMD ffxDispatchDescUpscale order)");
/* flags word: AMD bits, our top byte and the 1.4 reserve are disjoint; status codes keep their groups */
static_assert(RT_FSRF_AMD_MASK == 0x279u /* since 1.4 (was 0x39)         */ && (RT_FSRF_AMD_MASK & (RT_FSRF_OWN_MASK | RT_FSRF_RESERVED_MASK)) == 0 &&
              (RT_FSRF_OWN_MASK & RT_FSRF_RESERVED_MASK) == 0 &&
              ((RT_FSRF_RESET | RT_FSRF_OPTIC | RT_FSRF_REACTIVE | RT_FSRF_PREFER_FSR4) & ~RT_FSRF_OWN_MASK) == 0, "RT_FSRF_* layout");
static_assert(RT_FSR_STATUS_NOT_READY == 1 && RT_FSR_STATUS_LOADER == 10 && RT_FSR_STATUS_NO_VERSIONS == 12 && RT_FSR_STATUS_DEVICE == 20 &&
              RT_FSR_STATUS_DEVICE_LOST == 22 && RT_FSR_STATUS_CONTEXT == 30 && RT_FSR_STATUS_BAD_PARAMS == 33, "RT_FSR_STATUS_* values");
static_assert(sizeof(RtFsrStats) == 224 && offsetof(RtFsrStats, renderWidth) == 24 && offsetof(RtFsrStats, providerId) == 40 &&
              offsetof(RtFsrStats, provider) == 48 && offsetof(RtFsrStats, gpuMsDispatch) == 96 && offsetof(RtFsrStats, vramContextMB) == 112 &&
              offsetof(RtFsrStats, lastError) == 128, "RtFsrStats layout");
/* 1.3 typeFlags bits 26..28 and lights.w bit 29 are free of every shipped value (ToastRT.h, Lights.hlsli RT_LIGHTF_LINEAR 0x800) */
static_assert(((RT_LIGHTF_EMIT_ADD | RT_LIGHTF_EMIT_4 | RT_LIGHTF_SUNSHAFT) & (0x0300FFFFu | RT_LIGHTF_AREA_EXT | RT_LIGHTF_SKIP_LOCAL)) == 0 &&
              (RT_LIGHTF_EMIT_ADD & RT_LIGHTF_EMIT_4) == 0 && (RT_LIGHTF_EMIT_4 & RT_LIGHTF_SUNSHAFT) == 0, "1.3 row flags");
static_assert((RT_LIGHTS_W_SUNSHAFT & (RT_LIGHTS_W_MANY_CB | 0x0FFFFFFFu)) == 0 && (RT_SUNSHAFT_WORD_MASK & (RT_HINT_MODE_MASK | 0xFFFF0000u)) == 0, "1.3 packed bits");
static_assert((RT_CF_VIEW_SCOPE & 0xFFFFu) == 0 && RT_INIT_FSR_ONLY == 0x8u, "1.3 mode / init bits");
static_assert(RT_SHARED_SHAFTS_GAME == 9 && (RT_LIGHTS_W_SHAFT_MERGE & (RT_LIGHTS_W_SUNSHAFT | RT_LIGHTS_W_MANY_CB | 0x0FFFFFFFu)) == 0, "shafts-merge values");
/* 1.4                      */
static_assert(sizeof(RtFrameExt) == 64 && offsetof(RtFrameExt, cloud) == 0 && offsetof(RtFrameExt, cloudU) == 16 &&
              offsetof(RtFrameExt, cloudV) == 32 && offsetof(RtFrameExt, extFlags) == 48, "RtFrameExt layout (cb 944..1007)");
static_assert(RT_FRAME_EXT_CB_OFFSET == sizeof(RtFrameConstants) + 64u && RT_FRAME_EXT_CB_OFFSET + sizeof(RtFrameExt) + 16u == 1024u,
              "RtFrameExt sits after the reflection block (880 + 64) and ends 16 reserved bytes before kCbStride 1024");
static_assert(sizeof(RtMaterialSpecDesc) == 32 && offsetof(RtMaterialSpecDesc, f0r) == 4 && offsetof(RtMaterialSpecDesc, smoothness) == 16 &&
              offsetof(RtMaterialSpecDesc, flags) == 20, "RtMaterialSpecDesc layout");
static_assert(sizeof(RtFsrStats) == 224 && offsetof(RtFsrStats, lastCreateMs) == 120 && offsetof(RtFsrStats, optionalInputs) == 124 &&
              offsetof(RtFsrStats, lastError) == 128, "RtFsrStats 1.4 field optionalInputs (was reserved1)");
static_assert(((RT_FF_STENCIL | RT_FF_SKIN_MOTION) & 0x1FFFu) == 0 && (RT_FF_STENCIL & RT_FF_SKIN_MOTION) == 0, "1.4 RT_FF bits are free");
static_assert(((RT_PREWARM_DN_GIVEN | RT_PREWARM_DN_MASK) & (0x7FFFu | RT_FF_STENCIL | RT_FF_SKIN_MOTION)) == 0, "RtPrewarm scale bits are free of the RT_FF_* bits");
static_assert((RT_PREWARM_STAGED & (RT_PREWARM_DN_GIVEN | RT_PREWARM_DN_MASK | 0x7FFFu | RT_FF_STENCIL | RT_FF_SKIN_MOTION)) == 0, "RtPrewarm staged bit is free");
static_assert(RT_SHARED_CLOUD == 10 && RT_SHARED_SKIN_MOTION == 11 && RT_SHARED_STENCIL == 12 && RT_SHARED_CLOUD > RT_SHARED_SHAFTS_GAME, "1.4 shared textures");
static_assert(RT_EVENT_CLOUD_PREWARM == RT_EVENT_AREA_APPLY + 1 && RT_EVENT_FSR_PREWARM_SCOPE == RT_EVENT_FSR_RELEASE + 1 &&
              RT_EVENT_FSR_RELEASE_SCOPE == 0x7426, "1.4 render events");
static_assert(RT_FSRF_DYNAMIC_RES == 0x40u && RT_FSRF_DEBUG_VIS == 0x200u && RT_FSRF_AMD_MASK_14 == 0x279u &&
              (RT_FSRF_AMD_MASK_14 & (RT_FSRF_OWN_MASK | RT_FSRF_RESERVED_MASK)) == 0 &&
              ((RT_FSRF_DRAW_DEBUG | RT_FSRF_CTX_SCOPE) & ~RT_FSRF_OWN_MASK) == 0 &&
              ((RT_FSRF_DRAW_DEBUG | RT_FSRF_CTX_SCOPE) & (RT_FSRF_RESET | RT_FSRF_OPTIC | RT_FSRF_REACTIVE | RT_FSRF_PREFER_FSR4)) == 0 &&
              (RT_FSRF_DRAW_DEBUG & RT_FSRF_CTX_SCOPE) == 0, "1.4 RT_FSRF_* bits");
static_assert((RT_EXT_CLOUD_SUN_AT_HIT | RT_EXT_CLOUD_SHAFTS | RT_EXT_SPEC_TABLE | RT_EXT_STENCIL_FP_MOTION | RT_EXT_SKIN_MOTION
               | RT_EXT_LOOK_GUARD  ) == RT_EXT_USED_MASK &&
              (RT_EXT_VIEW1_MASK & ~RT_EXT_USED_MASK) == 0, "RT_EXT_* bits");
static_assert((RT_MAT_SHADOW_ONLY & (RT_MAT_GLASS | RT_MAT_OPACITY_MASK)) == 0, "RT_MAT_SHADOW_ONLY is free");
static_assert((RT_EXT_SUN_HISTORY_RESET & (RT_EXT_USED_MASK | RT_EXT_VIEW1_MASK)) == 0, "RT_EXT_SUN_HISTORY_RESET is free");   /* 1.4              */
static_assert((RT_EXT_REFL_MASK & (RT_EXT_USED_MASK | RT_EXT_SUN_HISTORY_RESET | 0x40u | RT_EXT_VIEW1_MASK)) == 0, "RT_EXT_REFL_* are free (0x40 = native RT_EXT_SHADOW_ONLY)");
static_assert(RT_DEBUG_CLOUD == 35u && RT_DEBUG_SKIN_MOTION == 38u && RT_DEBUG_VIEW_COUNT_14 == 39u && RT_DEBUG_EMISSION == 33u, "1.4 debug views");
static_assert(sizeof(RtD3D11PassParams) == 72 && offsetof(RtD3D11PassParams, texSrc) == 8 && offsetof(RtD3D11PassParams, rect) == 24 &&
              offsetof(RtD3D11PassParams, knobs) == 40 && offsetof(RtD3D11PassParams, op) == 56, "RtD3D11PassParams layout");
static_assert(sizeof(RtD3D11PassStats) == 232 && offsetof(RtD3D11PassStats, gpuMs) == 32 && offsetof(RtD3D11PassStats, text) == 72,
              "RtD3D11PassStats layout");
static_assert(RT_EVENT_D3D11P_CAM == 0x7430 && RT_EVENT_D3D11P_RELEASE == 0x7432 && RT_EVENT_D3D11P_CAM > RT_EVENT_FSR_RELEASE_SCOPE + 9,
              "D3D11 pass events after the FSR reserve 0x7427..0x742F");
static_assert(sizeof(RtCameraParams) == 288 && offsetof(RtCameraParams, texLut) == 8 && offsetof(RtCameraParams, targetLin) == 32 &&
              offsetof(RtCameraParams, wb) == 80 && offsetof(RtCameraParams, sat) == 128 && offsetof(RtCameraParams, game) == 152 &&
              offsetof(RtCameraParams, neutral) == 176 && offsetof(RtCameraParams, neutralCount) == 272, "RtCameraParams layout");
static_assert(offsetof(RtCameraParams, toeNorm) == 276 && offsetof(RtCameraParams, reserved) == 284, "RtCameraParams toeNorm");
static_assert(sizeof(RtCameraStats) == 128 && offsetof(RtCameraStats, gpuMs) == 40 && offsetof(RtCameraStats, energyIn) == 72 &&
              offsetof(RtCameraStats, width) == 88 && offsetof(RtCameraStats, text) == 96, "RtCameraStats layout");
static_assert(RT_D3D11P_OP_CAMERA > 1u, "op 0 / 1 are the test stand-ins");
static_assert(sizeof(RtFixupParams) == 256 && offsetof(RtFixupParams, texGb2) == 8 && offsetof(RtFixupParams, clipToView) == 48 &&
              offsetof(RtFixupParams, worldToView) == 112 && offsetof(RtFixupParams, specAA) == 160 && offsetof(RtFixupParams, guard) == 224 && offsetof(RtFixupParams, reserved) == 240,
              "RtFixupParams layout");
static_assert(sizeof(RtFrameExtSunPbr) == 80 && offsetof(RtFrameExtSunPbr, sunPbr) == 64 &&
              RT_FRAME_EXT_CB_OFFSET + sizeof(RtFrameExtSunPbr) == 1024u, "RtFrameExtSunPbr ends at kCbStride (cb 1008 = gSunPbr)");
static_assert((RT_EXT_SUNPBR_MASK & (RT_EXT_USED_MASK | RT_EXT_SUN_HISTORY_RESET | 0x40u | RT_EXT_VIEW1_MASK | RT_EXT_REFL_MASK)) == 0 &&
              (RT_FF_SUN_MASK & (0x7FFFu | RT_PREWARM_DN_GIVEN | RT_PREWARM_DN_MASK | RT_PREWARM_STAGED)) == 0 &&
              RT_SHARED_SUN_MASK == RT_SHARED_STENCIL + 1 && RT_DEBUG_SUNPBR == 43u, "sun-pbr values are free");
#endif

/* ================================================================================================================
 * C# P/Invoke declarations matching this header (the SPT-Redstone plugin's RtNative.cs). The plugin builds without
 * AllowUnsafeBlocks: everything below is blittable without unsafe (Matrix4x4 / Vector4 are blittable, field order m00 m10 ...).
 * RtHost loads the DLL by full path (kernel32 LoadLibraryW) BEFORE the first call, so DllImport("ToastRT") binds to it.
 * ----------------------------------------------------------------------------------------------------------------
using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace ToastRT
{
    [StructLayout(LayoutKind.Sequential)] internal struct RtUInt4 { public uint x, y, z, w; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RtFrameConstants                     // 880 bytes
    {
        public Matrix4x4 worldToView, viewToWorld, viewToClip, clipToViewJittered, worldToClip, prevWorldToClip, prevWorldToView;
        public Vector4 cameraPos, cameraDelta, sunDir, sunColor;
        public Vector4 shAr, shAg, shAb, shBr, shBg, shBb, shC;   // sh[7]
        public RtUInt4 size, mode, knobs;
        public Vector4 jitter, trace, gi, gi2, sun;
        public RtUInt4 lights; public Vector4 lamp; public RtUInt4 masks, ray; public Vector4 foliage, dyn; public RtUInt4 reserved0; public Vector4 reserved1;   // 752..879
    }

    [StructLayout(LayoutKind.Explicit, Size = 944)]
    internal struct RtFrameParams
    {
        [FieldOffset(0)]  public uint structSize;          // = 944
        [FieldOffset(4)]  public uint flags;               // RT_FF_*
        [FieldOffset(8)]  public uint width;
        [FieldOffset(12)] public uint height;
        [FieldOffset(16)] public IntPtr texDepth;
        [FieldOffset(24)] public IntPtr texGBuffer0;
        [FieldOffset(32)] public IntPtr texGBuffer1;
        [FieldOffset(40)] public IntPtr texGBuffer2;
        [FieldOffset(48)] public IntPtr texColor;
        [FieldOffset(56)] public IntPtr texIndoor;
        [FieldOffset(64)] public RtFrameConstants gpu;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RtMeshDesc                           // 48
    {
        public IntPtr vertexBuffer, indexBuffer;
        public int vertexCount, vertexStride, positionOffset, positionFormat, indexFormat, firstSubmesh, submeshCount;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)] internal struct RtSubmeshDesc { public int indexStart, indexCount, baseVertex; public uint flags; }  // 16
    [StructLayout(LayoutKind.Sequential)] internal struct RtMaterialDesc { public float r, g, b; public uint flags; }                          // 16

    [StructLayout(LayoutKind.Sequential)]
    internal struct RtInstanceDesc                       // 64
    {
        public float t00, t01, t02, t03, t10, t11, t12, t13, t20, t21, t22, t23;   // localToWorld rows 0..2
        public int meshIndex, firstMaterial;
        public uint mask, flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RtStats                              // 200
    {
        public uint structSize; public int status; public uint framesRendered, lastFrameIndex;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public float[] gpuMs;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public float[] gpuMsAvg;
        public float renderThreadMs, sceneBuildMs;
        public uint sceneInstances, sceneBlas, sceneTriangles, sceneSkipped;
        public float vramUsedMB, vramBudgetMB, sceneMB, rrMB, texturesMB, peakBuildMB;
        public uint width, height;
    }   // NOTE: not blittable (arrays): call RtQueryStats at most 4x/s (overlay), never per frame.

    [StructLayout(LayoutKind.Sequential)] internal struct RtLightDesc { public float px, py, pz, range, r, g, b; public uint typeFlags;
        public float dx, dy, dz, cosOuter, cosInner, sizeA, sizeB; public uint tangentOct; public float boxX, boxY, hardness; public uint cookie; }   // 80
    [StructLayout(LayoutKind.Sequential)] internal struct RtInstanceUpdate { public float t00, t01, t02, t03, t10, t11, t12, t13, t20, t21, t22, t23;
        public int instance; public uint mask, flags, reserved; }                                                              // 64

    internal static class RtNative
    {
        private const string Dll = "ToastRT";
        public const int AbiVersion = 5;
        public const int EventInit = 0x7401, EventBuildScene = 0x7402, EventPrewarm = 0x7403, EventFrameBegin = 0x7404,
                         EventSunWait = 0x7405, EventFrameEnd = 0x7406, EventReleaseScene = 0x7407, EventShutdown = 0x7408;
        public const int StatusOk = 0, StatusNotInit = 1, StatusSceneFailed = 2, StatusFatalFirst = 10;
        public const uint FfReset = 0x1, FfSun = 0x2, FfGi = 0x4, FfCheckerboard = 0x8, FfRrDebug = 0x10, FfRrValidation = 0x20,
                          FfNoDenoiser = 0x40, FfSunActive = 0x80, FfNoSelfCheck = 0x100,
                          FfLights = 0x200, FfDynamic = 0x400, FfIndoor = 0x800,
                          FfRefl = 0x1000;
        public const uint CfLamps = 0x100, CfLampsOnly = 0x200, CfIndoor = 0x400, CfFpMotion = 0x1000, CfRefl = 0x8000;
        public const uint MaskReserved = 0x4, MaskGlass = 0x4, MaskFoliage = 0x8, MaskCharacter = 0x10, MaskDoor = 0x20, MaskLocal = 0x40, MaskFx = 0x80;
        public const uint RfSun = 1, RfGi = 2, RfAo = 4, RfSunHit = 8, RfLamp = 0x10;
        public const uint LightPoint = 0, LightSpot = 1, LightRect = 2, LightTube = 3, LightfShadow = 0x100, LightfDynamic = 0x200;
        public const int MatOpacityShift = 8; public const uint MatOpacityMask = 0xFF00, UpdTransform = 1, UpdMask = 2;
        public const int SharedIndoor = 6, MaxLights = 256, MaxDynUpdates = 1024, StageSceneUpdate = 11, StageTraceRefl = 12, StageRrRefl = 13, StageCountUsed = 14;
        public const uint CfCheckerboard = 0x1, CfSun = 0x2, CfGi = 0x4, CfNoDenoiser = 0x8, CfSunAtHit = 0x10, CfMvFlipY = 0x20, CfDepthSign = 0x40, CfShGamma = 0x80;
        public const uint InitPreferAgility = 0x1, InitDred = 0x2, InitVerbose = 0x4;
        public const int SharedDepth = 0, SharedGBuffer0 = 1, SharedGBuffer1 = 2, SharedGBuffer2 = 3, SharedColor = 4, SharedSunApply = 5;
        public const int SceneNone = 0, ScenePending = 1, SceneBuilding = 2, SceneReady = 3, SceneFailed = -1;
        public const uint MaskWorld = 0x1, MaskFixture = 0x2, InstCullBack = 0x1, SubAlphaTested = 0x1;
        public const uint SubGlass = 0x2, MatGlass = 0x1, GlassKindsMask = 0xFF; public const int GlassTShift = 16;

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtGetAbiVersion();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        public static extern int RtInit(string pluginDir, string agilityDir, uint initFlags);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr RtGetRenderEventFunc();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSubmitFrame(int slot, ref RtFrameParams p);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtGetStatus();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtGetStatusText(byte[] buf, int cap);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void RtQueryStats(ref RtStats s);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtNextLogLine(byte[] buf, int cap);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void RtSetLogDetail(int on);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtPrewarm(int width, int height, uint frameFlags);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr RtGetSharedTexture(int which);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtGetSharedGeneration();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSetAreaLut([In] ushort[] data, uint bytes);   // feature "area-lut"
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSetShaftCookie([In] byte[] data, uint width, uint height, uint format);   // feature "shaft-cookie"
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSceneBegin();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSceneAddMeshes([In] RtMeshDesc[] m, int count);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSceneAddSubmeshes([In] RtSubmeshDesc[] s, int count);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int RtSceneAddCpuMesh([In] float[] positions, int vertexCount, [In] uint[] indices, int indexCount);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSceneAddMaterials([In] RtMaterialDesc[] m, int count);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSceneAddInstances([In] RtInstanceDesc[] i, int count);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSceneCommit();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtGetSceneState();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtConfigureDenoiser(int key, float value);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtGetProviderName(byte[] buf, int cap);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSubmitLights(int slot, [In] RtLightDesc[] lights, int count);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSceneUpdateInstances([In] RtInstanceUpdate[] u, int count);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSubmitReflection(int slot, ref RtReflParams p);
        // ---- debug: frame capture + replay (format: see Capture.cpp) ----
        public const uint CapSetIn = 0x1, CapSetRr = 0x2, CapSetRt = 0x4, CapSetOut = 0x8, CapSetAll = 0xF, CapNoGiParts = 0x100;
        public const int CaptureIdle = 0, CaptureAllocating = 1, CaptureArmed = 2, CaptureRecording = 3, CaptureWriting = 4,
                         CaptureDone = 5, CaptureFailed = 6, CaptureCancelled = 7;
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        public static extern int RtDebugCaptureArm(string dir, int frames, int cropX, int cropY, int cropW, int cropH, uint flags,
                                                   [MarshalAs(UnmanagedType.LPUTF8Str)] string metaJson);   // .NET 4.x: pass a byte[] (UTF-8, NUL-ended) instead
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtDebugCaptureStatus(ref RtCaptureStatus s);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtDebugCaptureCancel();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtDebugCaptureFrameInfo(int slot, uint unityFrame, float timeS, float dtS);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtDebugGetText(int what, byte[] buf, int cap);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtDebugCaptureGameTexture(int which, IntPtr tex11);
        // ---- debug: GPU timeline recorder (format: see Timeline.cpp): RT_EVENT_TL_MARK = 0x7409 ----
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        public static extern int RtDebugTimelineArm(string path, int frames, byte[] metaJsonUtf8);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtDebugTimelineStatus(ref RtTimelineStatus s);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtDebugTimelineCancel();
    }
    [StructLayout(LayoutKind.Sequential)] internal struct RtTimelineStatus { public uint structSize; public int state, error;   // 32
        public uint framesRequested, framesRecorded, events, eventsLost, reserved; }
    [StructLayout(LayoutKind.Sequential)] internal struct RtReflParams { public uint structSize, flags; public IntPtr texCube;   // 64
        public Vector4 refl, game; public RtUInt4 knobs; }
    [StructLayout(LayoutKind.Sequential)] internal struct RtCaptureStatus { public uint structSize; public int state, error;   // 64
        public uint framesRequested, framesChosen, framesRecorded, framesComplete, width, height;
        public float mbPerFrame, mbTotal, mbWritten, cpuMsMax, cpuMsMean, gpuMsMean; public uint reserved; }
    // ---- skinned characters (feature "skinned-characters"; call only when the RtInit line announces it) ----
    [StructLayout(LayoutKind.Sequential)] internal struct RtSkinMeshDesc { public uint structSize, flags; public int vertexCount, indexCount;   // 112
        public IntPtr positions, indices, boneWeights, bindposes; public int boneCount, submeshCount; public IntPtr submeshes; public RtMeshDesc d3d11; }
    [StructLayout(LayoutKind.Sequential)] internal struct RtSkinPart { public int mesh, paletteOffset, boneCount; public uint flags;   // 32
        public float r, g, b, reserved; }
    [StructLayout(LayoutKind.Sequential)] internal struct RtSkinPose { public int slot, generation, firstMatrix, matrixCount;   // 80
        public float t00, t01, t02, t03, t10, t11, t12, t13, t20, t21, t22, t23; public uint flags, reserved0, reserved1, reserved2; }
    //  [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSkinAddMesh(ref RtSkinMeshDesc d);   // pointers: pinned arrays (GCHandle)
    //  [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSkinReleaseMesh(int mesh);
    //  [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSkinSetSlot(int slot, int row, [In] RtSkinPart[] parts, int n,
    //      [In] ushort[] palette, int nPal, uint flags);
    //  [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSkinSubmitPose(int ringSlot, [In] RtSkinPose[] poses, int n,
    //      [In] float[] mats3x4, int nMats);
}
 * ================================================================================================================ */

#endif /* TOAST_RT_H */
