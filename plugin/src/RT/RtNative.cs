// P/Invoke declarations for ToastRT.dll. Structs, constants and entry points mirror the C header native/include/ToastRT.h,
// which is the contract: change the header first, then update this file to match. LayoutError() checks the struct layouts.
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
        // Offsets 752..864: lights, lamp, masks, ray, foliage, dyn, reserved0, reserved1
        public RtUInt4 lights; public Vector4 lamp; public RtUInt4 masks, ray; public Vector4 foliage, dyn; public RtUInt4 reserved0; public Vector4 reserved1;   // 880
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
        [FieldOffset(56)] public IntPtr texIndoor;         // ID3D11Texture2D* (ARGBHalf render texture) or NULL (indoor mask copied into RT_SHARED_INDOOR, or RT_FF_INDOOR off)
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

    [StructLayout(LayoutKind.Sequential)] internal struct RtLightDesc { public float px, py, pz, range, r, g, b; public uint typeFlags;
        public float dx, dy, dz, cosOuter, cosInner, sizeA, sizeB; public uint tangentOct;
        public float boxX, boxY, hardness; public uint cookie; }   // 80; color = gamma-space colour x intensity x fade x scale (not .linear); cookie = stable light id (0 = none)
    [StructLayout(LayoutKind.Sequential)] internal struct RtInstanceUpdate { public float t00, t01, t02, t03, t10, t11, t12, t13, t20, t21, t22, t23;
        public int instance; public uint mask, flags, reserved; }                                                              // 64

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
    }   // Not blittable (arrays): call RtQueryStats at most 4 times per second (overlay), never per frame.

    // Reflection parameters: one per ring slot, submitted with RtSubmitReflection next to RtSubmitFrame
    [StructLayout(LayoutKind.Sequential)] internal struct RtReflParams { public uint structSize, flags; public IntPtr texCube;   // 64
        public Vector4 refl, game; public RtUInt4 knobs; }

    // ---- skinned characters (feature "skinned-characters"; used only when the RtInit line announces it: RtHost.NativeSkin)
    [StructLayout(LayoutKind.Sequential)] internal struct RtSkinMeshDesc { public uint structSize, flags; public int vertexCount, indexCount;   // 112
        public IntPtr positions, indices, boneWeights, bindposes; public int boneCount, submeshCount; public IntPtr submeshes; public RtMeshDesc d3d11; }
    [StructLayout(LayoutKind.Sequential)] internal struct RtSkinPart { public int mesh, paletteOffset, boneCount; public uint flags;   // 32
        public float r, g, b, reserved; }
    [StructLayout(LayoutKind.Sequential)] internal struct RtSkinPose { public int slot, generation, firstMatrix, matrixCount;   // 80
        public float t00, t01, t02, t03, t10, t11, t12, t13, t20, t21, t22, t23; public uint flags, reserved0, reserved1, reserved2; }

    // ---- 1.3 (ToastRT.h "1.3" section): used only when the RtInit features line has the word ----
    // emissive surfaces ("emissive-surfaces"): RtSceneSetEmission rows
    [StructLayout(LayoutKind.Sequential)] internal struct RtEmissionDesc { public int materialRow; public float r, g, b; public uint flags;   // 32
        public uint reserved0, reserved1, reserved2; }
    // scope view ("scope-view"): RtViewGetStats. Not blittable (arrays): call it at most 4 times per second, like RtQueryStats.
    [StructLayout(LayoutKind.Sequential)]
    internal struct RtViewStats                          // 168
    {
        public uint structSize; public int status; public uint framesRendered, width, height, giWidth, giHeight, generation;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public float[] gpuMs;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public float[] gpuMsAvg;
        public float rrMB, texturesMB;
    }
    // own FSR 4 path ("fsr-upscale")
    [StructLayout(LayoutKind.Sequential)] internal struct RtFsrConfig { public uint structSize, deviceMode; public IntPtr ffxDir;   // 48; ffxDir = wchar_t* (pinned / HGlobal)
        public ulong providerId; public uint cfgFlags, reserved0; public ulong reserved1, reserved2; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct RtFsrFrameParams                     // 112; AMD's ffxDispatchDescUpscale names and order (ToastRT.h)
    {
        public uint structSize, slot;
        public IntPtr color, depth, motionVectors, colorOpaqueOnly, colorPreUpscale, output;
        public float jitterOffsetX, jitterOffsetY, motionVectorScaleX, motionVectorScaleY;
        public int renderWidth, renderHeight, upscaleWidth, upscaleHeight;
        public float sharpness, frameTimeDelta, cameraNear, cameraFar, cameraFovAngleVertical;
        public uint flags;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct RtFsrStats                           // 224; not blittable (arrays)
    {
        public uint structSize, status, deviceInUse, failovers, contextsCreated, isFsr4;
        public int renderWidth, renderHeight, upscaleWidth, upscaleHeight;
        public ulong providerId;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)] public byte[] provider;
        public float gpuMsDispatch, gpuMsSpan, gpuMsCopyIn, cpuMsEvent, vramContextMB, vramTexturesMB, lastCreateMs;
        public uint optionalInputs;                      // 124 (1.4; was reserved1, always 0): AMD's optional_resources, low 32 bits
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 96)] public byte[] lastError;
    }

    // ---- 1.4 (ToastRT.h "1.4" section): used only when the RtInit features line has the word ----
    // frame extension block ("frame-ext"): ToastRT.h RtFrameExt (the C# name differs: RtFrameExt is the static class in RtFrameExt.cs).
    // Native copies it to cb b0 944..1007 (Bindings.hlsli gCloud, gCloudU, gCloudV, gExtFlags).
    [StructLayout(LayoutKind.Sequential)]
    internal struct RtFrameExtParams                     // 64
    {
        public Vector4 cloud;                            //  0 x strength 0..1 (0 = off), y 1 / cookieSize (1/m), zw uv offset
        public Vector4 cloudU, cloudV;                   // 16, 32 xyz the cookie's u / v row, w 0
        public RtUInt4 extFlags;                         // 48 x RtNative.Ext*, y asuint(spec strength 0..1), z 0, w 0
    }
    // "sun-pbr": ToastRT.h RtFrameExtSunPbr = the 64-byte block + 16 bytes (cb 1008 gSunPbr), read by native only
    // when extFlags.x has RtSunPbr.ExtSunPbr (0x800). RtFrameExt.Submit passes this struct on frames with the bit.
    [StructLayout(LayoutKind.Sequential)]
    internal struct RtFrameExtSunPbrParams               // 80
    {
        public RtFrameExtParams ext;                     //  0
        public RtUInt4 sunPbr;                           // 64 x UNORM8 strengths (sun | F0 << 8 | foliage << 16 | refl spec << 24), yzw asuint(_LightColor rgb)
    }
    // material spec table ("material-spec"): RtSceneSetMaterialSpec rows
    [StructLayout(LayoutKind.Sequential)] internal struct RtMaterialSpecDesc { public int materialRow; public float f0r, f0g, f0b, smoothness;   // 32
        public uint flags, reserved0, reserved1; }

    internal static class RtNative
    {
        private const string Dll = "ToastRT";
        public const int AbiVersion = 5;   // RT_ABI_VERSION in ToastRT.h
        public const int EventInit = 0x7401, EventBuildScene = 0x7402, EventPrewarm = 0x7403, EventFrameBegin = 0x7404,
                         EventSunWait = 0x7405, EventFrameEnd = 0x7406, EventReleaseScene = 0x7407, EventShutdown = 0x7408;
        public const int EventAreaApply = 0x740A;   // area-light shadows RT_EVENT_AREA_APPLY (data = slot): the area-shadow apply point (feature "area-shadows")
        public const int StatusOk = 0, StatusNotInit = 1, StatusSceneFailed = 2, StatusFatalFirst = 10;
        public const uint FfReset = 0x1, FfSun = 0x2, FfGi = 0x4, FfCheckerboard = 0x8, FfRrDebug = 0x10, FfRrValidation = 0x20,
                          FfNoDenoiser = 0x40, FfSunActive = 0x80, FfNoSelfCheck = 0x100,
                          FfLights = 0x200, FfDynamic = 0x400, FfIndoor = 0x800,
                          FfRefl = 0x1000;                                          // reflections
        public const uint CfCheckerboard = 0x1, CfSun = 0x2, CfGi = 0x4, CfNoDenoiser = 0x8, CfSunAtHit = 0x10, CfMvFlipY = 0x20, CfDepthSign = 0x40, CfGammaFrame = 0x80;   // RT_CF_SH_GAMMA in the header: the frame is in gamma space
        public const uint CfLamps = 0x100, CfLampsOnly = 0x200, CfIndoor = 0x400, CfFpMotion = 0x1000, CfRefl = 0x8000;
        public const uint CfMatchFrame = 0x0800;   // RT_CF_MATCH_FRAME, frame-relative game-match bound
        public const uint CfLook = 0x00010000, CfLookFloor = 0x00020000;   // RT_CF_LOOK / RT_CF_LOOK_FLOOR (GameMatch.hlsli)
        public const uint InitPreferAgility = 0x1, InitDred = 0x2, InitVerbose = 0x4;
        public const int SharedDepth = 0, SharedGBuffer0 = 1, SharedGBuffer1 = 2, SharedGBuffer2 = 3, SharedColor = 4, SharedSunApply = 5, SharedIndoor = 6, SharedCount = 7,
                         SharedShafts = 8,   // RT_SHARED_SHAFTS: outside the render-size array; NULL from a DLL without "light-shafts"
                         SharedShaftsGame = 9;   // RT_SHARED_SHAFTS_GAME (shafts-merge): the game's volume buffer copied in before FRAME_END
        public const int SceneNone = 0, ScenePending = 1, SceneBuilding = 2, SceneReady = 3, SceneFailed = -1;
        public const uint MaskWorld = 0x1, MaskFixture = 0x2, InstCullBack = 0x1, SubAlphaTested = 0x1;
        public const uint SubGlass = 0x2, MatGlass = 0x1, GlassKindsMask = 0xFF; public const int GlassTShift = 16;
        public const uint MaskReserved = 0x4, MaskGlass = 0x4, MaskFoliage = 0x8, MaskCharacter = 0x10, MaskDoor = 0x20, MaskLocal = 0x40, MaskFx = 0x80, MaskSunless = 0x80;   // aliases: 0x4 = MaskReserved / MaskGlass, 0x80 = MaskFx / MaskSunless
        public const uint RfSun = 0x1, RfGi = 0x2, RfAo = 0x4, RfSunHit = 0x8, RfLamp = 0x10;
        public const uint LightPoint = 0, LightSpot = 1, LightRect = 2, LightTube = 3, LightfShadow = 0x100, LightfDynamic = 0x200, LightfHint = 0x400;
        public const int MatOpacityShift = 8; public const uint MatOpacityMask = 0x0000FF00;
        public const uint UpdTransform = 0x1, UpdMask = 0x2;
        public const int MaxLights = 256, MaxDynUpdates = 1024;
        public const int StageSceneUpdate = 11, StageTraceRefl = 12, StageRrRefl = 13, StageDirect = 14, StageTraceShafts = 15, StageCountUsed = 16;   // RtStage values (index into RtStats.gpuMs)
        // light shafts: RT_LIGHTF_SHAFT, RT_SHAFT_MAX, RT_KNOBS_W_SHAFT_* shifts (knobs.w bits 12..19 rows, 20..21 resolution, 22..23 map size,
        // 24..31 shadow strength x 255), RT_DEBUG_SHAFTS
        public const uint LightfShaft = 0x4000;
        public const int ShaftMax = 16, KnobsWShaftShift = 12, KnobsWShaftResShift = 20, KnobsWShaftMapShift = 22, KnobsWShaftStrShift = 24, DebugShafts = 23;
        public const int FrameParamsSize = 944, FrameConstantsSize = 880;

        // ---- 1.3 constants (ToastRT.h "1.3" section). Each feature adds its DllImports (and the check/RT P/Invoke count) when it
        // merges; glowing surfaces: RtSceneSetEmission below. Dropped (reserved, unused): ray.z bits 16..24, debug view 34.
        public const string FeatureSunShafts = "sun-shafts", FeatureEmissiveSurfaces = "emissive-surfaces", FeatureScopeView = "scope-view",
                            FeatureFsrUpscale = "fsr-upscale";
        // sun shafts: the sun-shaft row (after the lamp-shaft rows), lights.w bit 29, reserved0.z bits 8..15 (map 8..9, refresh 10..11, steps 12..15)
        public const uint LightfSunShaft = 0x10000000, LightsWSunShaft = 0x20000000, SunShaftWordMask = 0x0000FF00, SunShaftCookie = 0x53554E31;
        public const uint LightsWShaftMerge = 0x40000000;   // RT_LIGHTS_W_SHAFT_MERGE (lights.w bit 30, shafts-merge)
        public const string FeatureShaftsMerge = "shafts-merge";
        public const int SunShaftMapShift = 8, SunShaftRefreshShift = 10, SunShaftStepsShift = 12;
        // glowing surfaces: EMIT rows (exact block), RtEmissionDesc.flags
        public const uint LightfEmitAdd = 0x04000000, LightfEmit4 = 0x08000000, EmisNoGi = 0x1, EmisRow = 0x2, EmisGi = 0x4;
        // debug views (RtConfig.DebugViewNames)
        public const int DebugSunShafts = 30, DebugSunShaftVis = 31, DebugGlowAdded = 32, DebugEmission = 33;
        // scope view: views, render events (data = (view << 8) | slot), mode.x bit set by native for view 1
        public const int ViewMain = 0, ViewScope = 1, ViewCount = 2;
        public const int EventViewPrewarm = 0x7410, EventViewBegin = 0x7411, EventViewSunWait = 0x7412, EventViewEnd = 0x7413;
        public const uint CfViewScope = 0x00100000;
        // own FSR 4 path: render events (outside the RT health gate), RtInit flag, device modes, config / frame flags, status codes
        public const int EventFsrInit = 0x7420, EventFsrPrewarm = 0x7421, EventFsrDispatch = 0x7422, EventFsrRelease = 0x7423;
        public const uint InitFsrOnly = 0x8;
        public const uint FsrDevAuto = 0, FsrDevShared = 1, FsrDevOwn = 2;
        public const uint FsrcDebugChecking = 0x1, FsrcVerbose = 0x2, FsrcPrefer31 = 0x4, FsrcTestFailover = 0x80000000, FsrcTestRemoveDevice = 0x40000000;
        // flags word (RT_FSRF_*): the context bits are AMD's own FFX_UPSCALE_ENABLE_* values, our per-frame bits sit in the top byte
        public const uint FsrfHdr = 1u << 0, FsrfDepthInverted = 1u << 3, FsrfDepthInfinite = 1u << 4, FsrfAutoExposure = 1u << 5,
                          FsrfDynamicRes = 1u << 6, FsrfDebugVis = 1u << 9,   // 1.4: AMD's DYNAMIC_RESOLUTION / DEBUG_VISUALIZATION
                          FsrfAmdMask = FsrfHdr | FsrfDepthInverted | FsrfDepthInfinite | FsrfAutoExposure | FsrfDynamicRes | FsrfDebugVis,   // 0x279 since 1.4 (ToastRT.h)
                          FsrfAmdMask14 = FsrfAmdMask,   // = FsrfAmdMask (RT_FSRF_AMD_MASK_14, kept for its readers)
                          FsrfReservedMask = 0x00FFFC00,
                          FsrfReset = 1u << 24, FsrfOptic = 1u << 25, FsrfReactive = 1u << 26, FsrfPreferFsr4 = 1u << 27,
                          FsrfDrawDebug = 1u << 28, FsrfCtxScope = 1u << 29,   // 1.4: draw AMD's debug view; prewarm / submit to FSR context 1
                          FsrfOwnMask = 0xFF000000;
        // status (RT_FSR_STATUS_*), grouped: 0-1 render, 10-12 start-up, 20-22 device (22 = recovering), 30-33 per frame.
        // FsrStatusNotInit is RT_FSR_STATUS_NOT_READY.
        public const int FsrStatusOk = 0, FsrStatusNotInit = 1,
                         FsrStatusLoader = 10, FsrStatusEntryPoints = 11, FsrStatusNoVersions = 12,
                         FsrStatusDevice = 20, FsrStatusInterop = 21, FsrStatusDeviceLost = 22,
                         FsrStatusContext = 30, FsrStatusDispatch = 31, FsrStatusCrashed = 32, FsrStatusBadParams = 33;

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
        // Both take cached arrays (no per-frame allocation; count <= array length).
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSubmitLights(int slot, [In] RtLightDesc[] lights, int count);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSceneUpdateInstances([In] RtInstanceUpdate[] u, int count);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSubmitReflection(int slot, ref RtReflParams p);
        // ---- the game's area-light lookup tables (feature "area-lut"; call only through RtAreaLut, behind RtHost.NativeAreaLut)
        public const string FeatureAreaLut = "area-lut";
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSetAreaLut([In] ushort[] data, uint bytes);
        // ---- the game's default spot cookie (feature "shaft-cookie"; call only through RtShaftCookie, behind RtHost.NativeShaftCookie):
        // RT_SHAFT_COOKIE_FMT_A8 = width x height bytes, row y at y x width, row 0 = v 0; 0 stored (or the same again), -22 bad
        // parameters, -2 different data after one was stored (the first stays)
        public const string FeatureShaftCookie = "shaft-cookie";
        public const uint ShaftCookieFmtA8 = 1;
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSetShaftCookie([In] byte[] data, uint width, uint height, uint format);   // feature "shaft-cookie"

        // ---- skinned characters: call only through RtSkin's gated wrappers (RtHost.NativeSkin)
        public const string FeatureSkinnedCharacters = "skinned-characters";
        public const uint InstSkinSlot = 0x2;                    // RtInstanceDesc.flags: a skin slot row (meshIndex = slot number)
        public const uint LightfSkipLocal = 0x01000000;          // RtLightDesc.typeFlags on a DIRECT row: the shadow ray ignores RT_MASK_LOCAL
        public const int SkinMaxSlots = 48, SkinMaxSlotTris = 65536, SkinMaxSlotGeoms = 16, SkinMaxPalette = 1024, SkinMaxParts = 64,
                         SkinMaxMeshVerts = 262144, SkinFreezeFrames = 60, SkinRebuildFrames = 15;
        public const float SkinRebuildM = 0.25f;
        public const ushort SkinPaletteDrop = 0xFFFF;
        public const uint SkmRigid = 0x1, SkmD3D11 = 0x2;                                    // RtSkinMeshDesc.flags
        public const uint SkpartFlipWinding = 0x1;                                           // RtSkinPart.flags
        public const uint SksMaskMask = 0xFF, SksKeepOld = 0x1000, SksDebugRebuild = 0x2000;  // RtSkinSetSlot flags
        public const int SksWeightsShift = 8;
        public const uint SkpFreezeOk = 0x1; public const int SkpMaskShift = 8;               // RtSkinPose.flags
        public const int SkinSlotEmpty = 0, SkinSlotPending = 1, SkinSlotShown = 2, SkinSlotShownOld = 3, SkinSlotFailed = 4;   // RtSkinSlotState
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSkinAddMesh(ref RtSkinMeshDesc d);   // pointers: pinned arrays
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSkinReleaseMesh(int mesh);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSkinSetSlot(int slot, int row, [In] RtSkinPart[] parts, int n,
                                                                                                             [In] ushort[] palette, int nPal, uint flags);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSkinSubmitPose(int ringSlot, [In] RtSkinPose[] poses, int n,
                                                                                                                [In] float[] mats3x4, int nMats);

        // ---- FSR 4 upscaling (feature "fsr-upscale"): call only through Redstone.Fsr.FsrBackend, behind RtHost.NativeFsrUpscale ----
        // RtFsrGetStats takes a pinned 224-byte buffer (the RtFsrStats layout, structSize set by the caller): it is read every frame,
        // and the struct form (two arrays) would allocate on each call. FsrStatsOffsets gives the field offsets from RtFsrStats.
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtFsrConfigure(ref RtFsrConfig cfg);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtFsrPrewarm(int renderWidth, int renderHeight, int upscaleWidth, int upscaleHeight, uint fsrFlags);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtFsrSubmit(ref RtFsrFrameParams p);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void RtFsrGetStats([In, Out] byte[] stats224);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtFsrGetProviders([Out] ulong[] ids, [Out] byte[] names64, int cap);
        public const int FsrStatsSize = 224, FsrConfigSize = 48, FsrFrameParamsSize = 112, FsrRingSlots = 4, StatusBadParams = 22;
        // ---- end FSR 4 upscaling
        // ---- glowing surfaces (feature "emissive-surfaces", RtGlow): the emission table, one row per material row (RtSceneBegin
        // clears it). Rows sent before RtSceneCommit are the initial table; later rows are applied at the next main-view FRAME_BEGIN.
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtSceneSetEmission([In] RtEmissionDesc[] rows, int count);
        // ---- scope view (feature "scope-view"): call only through RtScope / RtScopeCamera, behind RtHost.NativeScopeView.
        // View 1 = the game's optic camera; render events 0x7410..0x7413 with data = (view << 8) | slot.
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtViewPrewarm(int view, int width, int height, uint frameFlags);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtViewSubmit(int view, int slot, ref RtFrameParams p);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr RtViewGetSharedTexture(int view, int which, out int generation);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtViewGetStats(int view, ref RtViewStats s);   // at most 4 times per second

        // ---- 1.4 (ToastRT.h "1.4" section; ABI stays 5). Numbers stay fixed even if a feature is dropped.
        // Feature words (RtHost.HasNativeFeature(word)): call a 1.4 value or export only when its word is announced.
        public const string FeatureFrameExt = "frame-ext", FeatureCloudShadows = "cloud-shadows", FeatureStencilMask = "stencil-mask",
                            FeatureMaterialSpec = "material-spec", FeatureShadowOnlyRows = "shadow-only-rows", FeatureSkinMotion = "skin-motion",
                            FeatureFsrDynres = "fsr-dynres", FeatureFsrDebugView = "fsr-debug-view", FeatureFsrScope = "fsr-scope",
                            FeatureFsrGameInput = "fsr-game-input",
                            FeatureSunHistoryReset = "sun-history-reset", FeatureGb1Optional = "gb1-optional";   // 1.4 feature words (announced by the DLL)
        public const uint FfStencil = 0x2000, FfSkinMotion = 0x4000;                            // RT_FF_* (frame + prewarm flags)
        public const int SharedCloud = 10, SharedSkinMotion = 11, SharedStencil = 12;          // RtShared (NULL for view 1)
        public const int EventCloudPrewarm = 0x740B;                                            // data = null
        public const int EventFsrPrewarmScope = 0x7424, EventFsrDispatchScope = 0x7425, EventFsrReleaseScope = 0x7426;   // FSR context 1
        public const int FsrCtxMain = 0, FsrCtxScope = 1;                                       // RtFsrGetStatsEx ctx
        public const uint ExtCloudSunAtHit = 0x1, ExtCloudShafts = 0x2, ExtSpecTable = 0x4, ExtStencilFpMotion = 0x8, ExtSkinMotion = 0x10,
                          ExtUsedMask = 0x41F, ExtView1Mask = ExtCloudSunAtHit | ExtCloudShafts;   // RT_EXT_* (gExtFlags.x); 1.5: 0x1F -> 0x41F
        public const uint ExtLookGuard = 0x400;   // RT_EXT_LOOK_GUARD, t26 holds this frame's character mask
        public const string FeatureLightingLook = "lighting-look";
        public const uint ExtSunHistoryReset = 0x20;   // RT_EXT_SUN_HISTORY_RESET: one block only, native resets the sun-shadow history alone
        public const uint MatShadowOnly = 0x2;                                                  // RtMaterialDesc.flags (shadow-only-rows)
        public const uint CloudFmtR8 = 1; public const int CloudMax = 1024;                     // RtSetCloudCookie
        public const int DebugCloud = 35, DebugHitSpec = 36, DebugStencil = 37, DebugSkinMotion = 38, DebugViewCount14 = 39;
        public const int FrameExtSize = 64, MaterialSpecDescSize = 32, FrameExtCbOffset = 944;
        /// Returned by the 1.4 wrappers below when the loaded ToastRT.dll lacks the export (EntryPointNotFoundException, caught once).
        public const int ExportMissing = -404;

        // Exports 52..55. Optional: bound lazily through the wrappers, which catch EntryPointNotFoundException (an older DLL) once and
        // then return ExportMissing without calling again. Call the wrappers, never the *Native methods.
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "RtSubmitFrameExt")]
        private static extern int RtSubmitFrameExtNative(int slot, ref RtFrameExtParams ext);                               // 52 (frame-ext)
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "RtSubmitFrameExt")]
        private static extern int RtSubmitFrameExtSunPbrNative(int slot, ref RtFrameExtSunPbrParams ext);                   // 52 with the sun-pbr tail
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "RtSceneSetMaterialSpec")]
        private static extern int RtSceneSetMaterialSpecNative([In] RtMaterialSpecDesc[] rows, int count);                // 53 (material-spec)
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "RtSetCloudCookie")]
        private static extern int RtSetCloudCookieNative(int size, uint format);                                          // 54 (cloud-shadows)
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "RtFsrGetStatsEx")]
        private static extern int RtFsrGetStatsExNative(int ctx, [In, Out] byte[] stats224);                              // 55 (fsr-scope)

        private static bool _noFrameExt, _noMaterialSpec, _noCloudCookie, _noFsrStatsEx;
        /// What the first missing 1.4 export said (null = none missing so far).
        internal static string Missing14;

        /// [M] Export 52: the ext block of ring slot (0..3), next to RtSubmitFrame. 0, -22, or ExportMissing.
        internal static int SubmitFrameExt(int slot, ref RtFrameExtParams ext)
        {
            if (_noFrameExt) return ExportMissing;
            try { return RtSubmitFrameExtNative(slot, ref ext); }
            catch (EntryPointNotFoundException e) { _noFrameExt = true; Missing14 = Missing14 ?? e.Message; return ExportMissing; }
            catch (DllNotFoundException e) { _noFrameExt = true; Missing14 = Missing14 ?? e.Message; return ExportMissing; }
        }
        /// Export 52 with the 16-byte tail (only with RtSunPbr.ExtSunPbr in ext.extFlags.x; a DLL without "sun-pbr"
        /// never sees the bit: RtFrameExt sends it only with the word).
        internal static int SubmitFrameExtSunPbr(int slot, ref RtFrameExtSunPbrParams ext)
        {
            if (_noFrameExt) return ExportMissing;
            try { return RtSubmitFrameExtSunPbrNative(slot, ref ext); }
            catch (EntryPointNotFoundException e) { _noFrameExt = true; Missing14 = Missing14 ?? e.Message; return ExportMissing; }
            catch (DllNotFoundException e) { _noFrameExt = true; Missing14 = Missing14 ?? e.Message; return ExportMissing; }
        }
        /// [M] Export 53: material spec rows (same rules as RtSceneSetEmission). 0, a negative RtStatus, or ExportMissing.
        internal static int SceneSetMaterialSpec(RtMaterialSpecDesc[] rows, int count)
        {
            if (_noMaterialSpec) return ExportMissing;
            try { return RtSceneSetMaterialSpecNative(rows, count); }
            catch (EntryPointNotFoundException e) { _noMaterialSpec = true; Missing14 = Missing14 ?? e.Message; return ExportMissing; }
            catch (DllNotFoundException e) { _noMaterialSpec = true; Missing14 = Missing14 ?? e.Message; return ExportMissing; }
        }
        /// [M] Export 54: cookie size (0..CloudMax, 0 = release) and format (CloudFmtR8); EventCloudPrewarm creates shared 10.
        internal static int SetCloudCookie(int size, uint format)
        {
            if (_noCloudCookie) return ExportMissing;
            try { return RtSetCloudCookieNative(size, format); }
            catch (EntryPointNotFoundException e) { _noCloudCookie = true; Missing14 = Missing14 ?? e.Message; return ExportMissing; }
            catch (DllNotFoundException e) { _noCloudCookie = true; Missing14 = Missing14 ?? e.Message; return ExportMissing; }
        }
        /// Export 55: the stats of FSR context ctx (FsrCtxMain / FsrCtxScope) into a pinned FsrStatsSize buffer (structSize set by
        /// the caller, as RtFsrGetStats). 0, -22, or ExportMissing.
        internal static int FsrGetStatsEx(int ctx, byte[] stats224)
        {
            if (_noFsrStatsEx) return ExportMissing;
            try { return RtFsrGetStatsExNative(ctx, stats224); }
            catch (EntryPointNotFoundException e) { _noFsrStatsEx = true; Missing14 = Missing14 ?? e.Message; return ExportMissing; }
            catch (DllNotFoundException e) { _noFsrStatsEx = true; Missing14 = Missing14 ?? e.Message; return ExportMissing; }
        }
        // ---- end 1.4

        /// <summary>Layout self-check (Marshal.SizeOf / OffsetOf against the header). Returns null when everything matches,
        /// otherwise a description of what differs. Allocates: call once (RtHost before RtInit, and the offline module test).</summary>
        internal static string LayoutError()
        {
            var sb = new System.Text.StringBuilder();
            void Eq(string what, int got, int want) { if (got != want) sb.Append(what).Append(' ').Append(got).Append(" != ").Append(want).Append("; "); }
            int Off<T>(string f) => (int)Marshal.OffsetOf(typeof(T), f);
            Eq("RtFrameParams", Marshal.SizeOf(typeof(RtFrameParams)), 944);
            Eq("RtEmissionDesc", Marshal.SizeOf(typeof(RtEmissionDesc)), 32);
            Eq("RtEmissionDesc.flags", Off<RtEmissionDesc>("flags"), 16);
            Eq("RtFrameParams.texIndoor", Off<RtFrameParams>("texIndoor"), 56);
            Eq("RtFrameParams.gpu", Off<RtFrameParams>("gpu"), 64);
            Eq("RtFrameConstants", Marshal.SizeOf(typeof(RtFrameConstants)), 880);
            Eq("RtFrameConstants.sun", Off<RtFrameConstants>("sun"), 736);
            Eq("RtFrameConstants.lights", Off<RtFrameConstants>("lights"), 752);
            Eq("RtFrameConstants.lamp", Off<RtFrameConstants>("lamp"), 768);
            Eq("RtFrameConstants.masks", Off<RtFrameConstants>("masks"), 784);
            Eq("RtFrameConstants.ray", Off<RtFrameConstants>("ray"), 800);
            Eq("RtFrameConstants.foliage", Off<RtFrameConstants>("foliage"), 816);
            Eq("RtFrameConstants.dyn", Off<RtFrameConstants>("dyn"), 832);
            Eq("RtFrameConstants.reserved0", Off<RtFrameConstants>("reserved0"), 848);
            Eq("RtFrameConstants.reserved1", Off<RtFrameConstants>("reserved1"), 864);
            Eq("RtLightDesc", Marshal.SizeOf(typeof(RtLightDesc)), 80);
            Eq("RtLightDesc.boxX", Off<RtLightDesc>("boxX"), 64);
            Eq("RtLightDesc.cookie", Off<RtLightDesc>("cookie"), 76);
            Eq("RtLightDesc.typeFlags", Off<RtLightDesc>("typeFlags"), 28);
            Eq("RtLightDesc.tangentOct", Off<RtLightDesc>("tangentOct"), 60);
            Eq("RtInstanceUpdate", Marshal.SizeOf(typeof(RtInstanceUpdate)), 64);
            Eq("RtInstanceUpdate.instance", Off<RtInstanceUpdate>("instance"), 48);
            Eq("RtMeshDesc", Marshal.SizeOf(typeof(RtMeshDesc)), 48);
            Eq("RtSubmeshDesc", Marshal.SizeOf(typeof(RtSubmeshDesc)), 16);
            Eq("RtMaterialDesc", Marshal.SizeOf(typeof(RtMaterialDesc)), 16);
            Eq("RtInstanceDesc", Marshal.SizeOf(typeof(RtInstanceDesc)), 64);
            Eq("RtStats", Marshal.SizeOf(typeof(RtStats)), 200);
            Eq("RtReflParams", Marshal.SizeOf(typeof(RtReflParams)), 64);
            Eq("RtReflParams.refl", Off<RtReflParams>("refl"), 16);
            Eq("RtReflParams.knobs", Off<RtReflParams>("knobs"), 48);
            // skinned characters
            Eq("RtSkinMeshDesc", Marshal.SizeOf(typeof(RtSkinMeshDesc)), 112);
            Eq("RtSkinMeshDesc.positions", Off<RtSkinMeshDesc>("positions"), 16);
            Eq("RtSkinMeshDesc.boneCount", Off<RtSkinMeshDesc>("boneCount"), 48);
            Eq("RtSkinMeshDesc.submeshes", Off<RtSkinMeshDesc>("submeshes"), 56);
            Eq("RtSkinMeshDesc.d3d11", Off<RtSkinMeshDesc>("d3d11"), 64);
            Eq("RtSkinPart", Marshal.SizeOf(typeof(RtSkinPart)), 32);
            Eq("RtSkinPart.r", Off<RtSkinPart>("r"), 16);
            Eq("RtSkinPose", Marshal.SizeOf(typeof(RtSkinPose)), 80);
            Eq("RtSkinPose.t00", Off<RtSkinPose>("t00"), 16);
            Eq("RtSkinPose.flags", Off<RtSkinPose>("flags"), 64);
            // 1.3
            Eq("RtEmissionDesc", Marshal.SizeOf(typeof(RtEmissionDesc)), 32);
            Eq("RtEmissionDesc.flags", Off<RtEmissionDesc>("flags"), 16);
            Eq("RtViewStats", Marshal.SizeOf(typeof(RtViewStats)), 168);
            Eq("RtViewStats.gpuMs", Off<RtViewStats>("gpuMs"), 32);
            Eq("RtViewStats.gpuMsAvg", Off<RtViewStats>("gpuMsAvg"), 96);
            Eq("RtViewStats.rrMB", Off<RtViewStats>("rrMB"), 160);
            Eq("RtFsrConfig", Marshal.SizeOf(typeof(RtFsrConfig)), 48);
            Eq("RtFsrConfig.ffxDir", Off<RtFsrConfig>("ffxDir"), 8);
            Eq("RtFsrConfig.providerId", Off<RtFsrConfig>("providerId"), 16);
            Eq("RtFsrConfig.cfgFlags", Off<RtFsrConfig>("cfgFlags"), 24);
            Eq("RtFsrConfig.reserved1", Off<RtFsrConfig>("reserved1"), 32);
            Eq("RtFsrFrameParams", Marshal.SizeOf(typeof(RtFsrFrameParams)), 112);   // every field: AMD's ffxDispatchDescUpscale order
            Eq("RtFsrFrameParams.color", Off<RtFsrFrameParams>("color"), 8);
            Eq("RtFsrFrameParams.depth", Off<RtFsrFrameParams>("depth"), 16);
            Eq("RtFsrFrameParams.motionVectors", Off<RtFsrFrameParams>("motionVectors"), 24);
            Eq("RtFsrFrameParams.colorPreUpscale", Off<RtFsrFrameParams>("colorPreUpscale"), 40);
            Eq("RtFsrFrameParams.output", Off<RtFsrFrameParams>("output"), 48);
            Eq("RtFsrFrameParams.jitterOffsetX", Off<RtFsrFrameParams>("jitterOffsetX"), 56);
            Eq("RtFsrFrameParams.jitterOffsetY", Off<RtFsrFrameParams>("jitterOffsetY"), 60);
            Eq("RtFsrFrameParams.motionVectorScaleX", Off<RtFsrFrameParams>("motionVectorScaleX"), 64);
            Eq("RtFsrFrameParams.motionVectorScaleY", Off<RtFsrFrameParams>("motionVectorScaleY"), 68);
            Eq("RtFsrFrameParams.renderWidth", Off<RtFsrFrameParams>("renderWidth"), 72);
            Eq("RtFsrFrameParams.renderHeight", Off<RtFsrFrameParams>("renderHeight"), 76);
            Eq("RtFsrFrameParams.upscaleWidth", Off<RtFsrFrameParams>("upscaleWidth"), 80);
            Eq("RtFsrFrameParams.frameTimeDelta", Off<RtFsrFrameParams>("frameTimeDelta"), 92);
            Eq("RtFsrFrameParams.cameraNear", Off<RtFsrFrameParams>("cameraNear"), 96);
            Eq("RtFsrFrameParams.cameraFar", Off<RtFsrFrameParams>("cameraFar"), 100);
            Eq("RtFsrFrameParams.cameraFovAngleVertical", Off<RtFsrFrameParams>("cameraFovAngleVertical"), 104);
            Eq("RtFsrFrameParams.flags", Off<RtFsrFrameParams>("flags"), 108);
            Eq("RtFsrStats", Marshal.SizeOf(typeof(RtFsrStats)), 224);
            Eq("RtFsrStats.renderWidth", Off<RtFsrStats>("renderWidth"), 24);
            Eq("RtFsrStats.providerId", Off<RtFsrStats>("providerId"), 40);
            Eq("RtFsrStats.provider", Off<RtFsrStats>("provider"), 48);
            Eq("RtFsrStats.gpuMsDispatch", Off<RtFsrStats>("gpuMsDispatch"), 96);
            Eq("RtFsrStats.vramContextMB", Off<RtFsrStats>("vramContextMB"), 112);
            Eq("RtFsrStats.lastError", Off<RtFsrStats>("lastError"), 128);
            // FSR 4 upscaling: the offsets the raw stats reader uses (Redstone.Fsr.FsrBackend) and the remaining struct fields
            Eq("RtFsrStats.status", Off<RtFsrStats>("status"), 4);
            Eq("RtFsrStats.deviceInUse", Off<RtFsrStats>("deviceInUse"), 8);
            Eq("RtFsrStats.failovers", Off<RtFsrStats>("failovers"), 12);
            Eq("RtFsrStats.contextsCreated", Off<RtFsrStats>("contextsCreated"), 16);
            Eq("RtFsrStats.isFsr4", Off<RtFsrStats>("isFsr4"), 20);
            Eq("RtFsrStats.gpuMsSpan", Off<RtFsrStats>("gpuMsSpan"), 100);
            Eq("RtFsrStats.gpuMsCopyIn", Off<RtFsrStats>("gpuMsCopyIn"), 104);
            Eq("RtFsrStats.cpuMsEvent", Off<RtFsrStats>("cpuMsEvent"), 108);
            Eq("RtFsrStats.lastCreateMs", Off<RtFsrStats>("lastCreateMs"), 120);
            Eq("RtFsrConfig.deviceMode", Off<RtFsrConfig>("deviceMode"), 4);
            Eq("RtFsrFrameParams.slot", Off<RtFsrFrameParams>("slot"), 4);
            Eq("RtFsrFrameParams.colorOpaqueOnly", Off<RtFsrFrameParams>("colorOpaqueOnly"), 32);
            Eq("RtFsrFrameParams.upscaleHeight", Off<RtFsrFrameParams>("upscaleHeight"), 84);
            Eq("RtFsrFrameParams.sharpness", Off<RtFsrFrameParams>("sharpness"), 88);
            // flags word and status values (ToastRT.h static_asserts): AMD's context bits, our top byte, the status groups
            Eq("FsrfAmdMask", (int)FsrfAmdMask, 0x279);   // 1.4: + DYNAMIC_RES, DEBUG_VIS
            Eq("FsrfOwn & (Amd | Reserved)", (int)(FsrfOwnMask & (FsrfAmdMask | FsrfReservedMask)), 0);
            Eq("FsrfAmd & Reserved", (int)(FsrfAmdMask & FsrfReservedMask), 0);
            Eq("Fsrf per-frame bits outside the top byte", (int)((FsrfReset | FsrfOptic | FsrfReactive | FsrfPreferFsr4) & ~FsrfOwnMask), 0);
            Eq("FsrStatusDeviceLost", FsrStatusDeviceLost, 22);
            Eq("FsrStatusBadParams", FsrStatusBadParams, 33);
            // 1.4 (ToastRT.h static_asserts)
            Eq("RtFsrStats.lastCreateMs", Off<RtFsrStats>("lastCreateMs"), 120);
            Eq("RtFsrStats.optionalInputs", Off<RtFsrStats>("optionalInputs"), 124);
            Eq("RtFrameExtParams", Marshal.SizeOf(typeof(RtFrameExtParams)), FrameExtSize);
            Eq("RtFrameExtParams.cloudU", Off<RtFrameExtParams>("cloudU"), 16);
            Eq("RtFrameExtParams.cloudV", Off<RtFrameExtParams>("cloudV"), 32);
            Eq("RtFrameExtParams.extFlags", Off<RtFrameExtParams>("extFlags"), 48);
            Eq("RtFrameExtSunPbrParams", Marshal.SizeOf(typeof(RtFrameExtSunPbrParams)), 80);
            Eq("RtFrameExtSunPbrParams.sunPbr", Off<RtFrameExtSunPbrParams>("sunPbr"), 64);
            Eq("sun-pbr ext bits free", (int)((RtSunPbr.ExtSunPbr | RtSunPbr.ExtSunPbrFd) & (ExtUsedMask | ExtSunHistoryReset | 0x40 | 0x380)), 0);
            Eq("sun-pbr RT_FF_SUN_MASK free", (int)(RtSunPbr.FfSunMask & (0x7FFF | FfStencil | FfSkinMotion)), 0);
            Eq("RtMaterialSpecDesc", Marshal.SizeOf(typeof(RtMaterialSpecDesc)), MaterialSpecDescSize);
            Eq("RtMaterialSpecDesc.smoothness", Off<RtMaterialSpecDesc>("smoothness"), 16);
            Eq("RtMaterialSpecDesc.flags", Off<RtMaterialSpecDesc>("flags"), 20);
            Eq("FsrfAmdMask14", (int)FsrfAmdMask14, 0x279);   // + DYNAMIC_RES 0x40, DEBUG_VIS 0x200 (AMD values)
            Eq("Fsrf 1.4 own bits outside the top byte", (int)((FsrfDrawDebug | FsrfCtxScope) & ~FsrfOwnMask), 0);
            Eq("Fsrf 1.4 own bits overlap", (int)((FsrfDrawDebug | FsrfCtxScope) & (FsrfReset | FsrfOptic | FsrfReactive | FsrfPreferFsr4)), 0);
            Eq("Ff 1.4 bits overlap", (int)((FfStencil | FfSkinMotion) & 0x1FFF), 0);
            Eq("Ext bits", (int)(ExtCloudSunAtHit | ExtCloudShafts | ExtSpecTable | ExtStencilFpMotion | ExtSkinMotion | ExtLookGuard), (int)ExtUsedMask);   // 1.5: + ExtLookGuard
            Eq("MatShadowOnly & (MatGlass | MatOpacityMask)", (int)(MatShadowOnly & (MatGlass | MatOpacityMask)), 0);
            return sb.Length == 0 ? null : sb.ToString();
        }
    }
}
