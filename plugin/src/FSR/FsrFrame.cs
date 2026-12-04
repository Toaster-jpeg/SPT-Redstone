// FSR 4 frame path of SPT-Redstone (main thread). FsrRenderHook hands over each frame the game would upscale with its own FSR 3;
// Upscale gathers the inputs, fills one ring slot of ToastRT.dll (FsrBackend.Submit) and queues the native render event, then the
// game skips its FSR 3 for that frame. Returning false at any point leaves the frame to the game.
//
// Per frame:
//   1. status of the previous native dispatch -> FsrRules.OnStatus (render / keep calling / stop for the session)
//   2. inputs at render size, copied into textures this class owns (the game's source may be a pooled temporary):
//        colour  = source (its own format), depth = ResolvedDepth (RFloat), motion = MotionVectors (RGHalf)
//      Post-process path (a command buffer is given): the copies are recorded into that buffer, so they run with this frame.
//      Immediate path (no buffer): colour is copied now; depth and motion come from a capture buffer on this camera at
//      BeforeImageEffects, because an optic's scope camera overwrites the global depth / motion textures with its own view.
//   3. reactive captures (Reactive mask on, and the running upscaler uses it: FSR 3.1 only, FSR 4 ignores it): opaque-only colour
//      at BeforeForwardAlpha and colour after transparents at AfterForwardAlpha, the same two captures the game's own FSR 3 makes;
//      the native side turns them into the reactive mask. While FSR 4 runs, the captures, their textures and the REACTIVE bit
//      are left out (FsrRules.ReactiveWanted), so native also skips its copies and the generate-reactive pass.
//   4. camera values and the flags word (FsrFrameMath), RtFsrSubmit, the render event, frame generation inputs.
// Native texture pointers are fetched only when a texture is created, when the destination object changes, or after a frame
// whose status was not 0 (GetNativeTexturePtr waits for the render thread when Unity renders multithreaded).
//
// 1.4 (each part only with its feature word in the loaded ToastRT.dll and its setting, FsrSettings *On helpers):
//   game colour input ("fsr-game-input", Use the game's colour buffer): on the post-process path the game hands its own
//     persistent SSAAPropagator._inputTexture as `source`; its pointer goes to native directly and our colour copy is skipped
//     (-1 render-size copy). Any other source (immediate path, a pooled temporary) keeps the copy.
//   reactive inputs: also left out when the live provider says it does not read them (FsrBackend.ReactiveConsumed, AMD's
//     GET_RESOURCE_REQUIREMENTS answer in RtFsrStats.optionalInputs; unknown = today's rule).
//   motion: the owned motion texture gets the game's motion, then characters' motion from ray tracing (SkinMotion.Apply), then
//     the scope picture motion over the lens (LensMotion); FSR and frame generation read the same texture.
//   context bits (ContextBits14): DYNAMIC_RES ("fsr-dynres", Dynamic resolution context: one context for every render
//     size up to the prewarmed one; the owned textures keep following the frame's size, native moves them into its max-size
//     textures) and DEBUG_VIS ("fsr-debug-view": set from the first press of the FSR debug view key until the context is
//     released: one re-creation, logged); RT_FSRF_DRAW_DEBUG on every frame while the key is held.
using System;
using System.Diagnostics;
using HarmonyLib;
using Redstone.FG;
using ToastRT;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace Redstone.Fsr
{
    internal static class FsrFrame
    {
        // ------------------------------------------------------------------ state read by other files
        internal static bool StereoActive;                       // a stereo (VR) camera was seen: FSR 4 stays off for the session (NoteCamera)
        internal static bool Stopped { get; private set; }       // a hard native error: the game's upscaling until ReleaseContext
        internal static int LastUpscaleFrame { get; private set; } = -1;   // Time.frameCount of the last frame handed to FSR 4
        internal static int CurRenderW, CurRenderH, CurOutW, CurOutH;
        internal static string ProviderName;                     // e.g. "4.1.2", from the live context
        internal static bool ProviderIsFsr4, ProviderKnown;
        private static bool? _lastProviderFsr4;                  // the last live context's provider; kept over a context release
        /// The provider is (or, between contexts, was) FSR 4: true / false, or null while not known (reactive inputs are kept then).
        internal static bool? ProviderFsr4Hint => ProviderKnown ? ProviderIsFsr4 : _lastProviderFsr4;
        private static bool _reactiveSkipLogged;
        internal static float MainThreadMsAvg;
        internal static bool RequestHistoryReset;                // set by FsrRenderHook; the next frame carries RESET
        internal static uint LastContextFlags;                   // flags of the last frame without the per-frame bits
        internal static bool DebugViewHeld;                      // the FSR debug view key is held (Status.Update reads it each frame)
        internal static bool DebugViewShown { get; private set; } // the last frame drew AMD's debug view
        internal static bool GameColourUsed { get; private set; } // the last frame passed the game's colour texture (no copy)
        private static bool _debugVisCtx;                        // DEBUG_VIS stays in the context word until ReleaseContext
        private static bool _skinOnSeen, _skinSeenOnce;          // "Character motion from ray tracing" as last applied to the FSR device
        private static bool _debugMissingLogged;

        // Real time FSR 4 has rendered with status 0 without a break (FsrGuard clears the start guard from it).
        internal static float GoodSeconds =>
            RenderedRecently(RenderingWindow) && _healthySince >= 0f ? Time.realtimeSinceStartup - _healthySince : 0f;

        // ------------------------------------------------------------------ choices
        private const int RenderingWindow = 30;         // frames: "FSR 4 is rendering" (same window as Status and FsrBackend)
        private const int IdleDetachFrames = 100;       // within the 30..300 range that works; ~1.5 s at 60 fps frees the blits soon
        private const int ProviderMinFrames = 10;       // the native stats need a few frames to name a new context's provider
        private const float SizeLogInterval = 2f;       // seconds; a resolution sweep logs at most one line per 2 s
        // real-time intervals (not frame counts: those change with the frame rate, and frame generation doubles the presented rate)
        private const double DebugEverySeconds = 3.0;   // at most one diagnostic line per 3 s (log budget: 20 lines a minute)
        private const int DebugLinesPerEnable = 6;      // enough to see a pattern, short enough not to flood the log
        private const double AvgBucketSeconds = 0.25;   // main-thread average: 16 buckets of 250 ms (= native AccPublish period)
        private const int AvgBuckets = 16;              //   = a 4.0 s sliding window, the span of the native averages

        // ------------------------------------------------------------------ owned render textures
        private sealed class Owned
        {
            internal readonly string Name;
            internal RenderTexture Tex;
            internal IntPtr Ptr;
            internal Owned(string name) { Name = name; }

            /// Makes the texture match (w, h, format). True when it was (re)created, so recorded buffers must be rebuilt.
            internal bool Fit(int w, int h, RenderTextureFormat format)
            {
                if (Tex != null && Tex.IsCreated() && Tex.width == w && Tex.height == h && Tex.format == format) return false;
                Free();
                // no depth buffer, no mips, linear read/write, point filtering, single sample
                var rt = new RenderTexture(w, h, 0, format, RenderTextureReadWrite.Linear);
                rt.name = "SPT-Redstone FSR " + Name;
                rt.useMipMap = rt.autoGenerateMips = false;
                rt.antiAliasing = 1;
                rt.filterMode = FilterMode.Point; rt.wrapMode = TextureWrapMode.Clamp;
                if (!rt.Create()) Plugin.Log.LogWarning("[fsr] " + rt.name + " " + w + "x" + h + " " + format + " could not be created");
                Tex = rt;
                Ptr = rt.GetNativeTexturePtr();
                return true;
            }

            internal void Refetch() { if (Tex != null) Ptr = Tex.GetNativeTexturePtr(); }

            internal void Free()
            {
                if (Tex != null)
                {
                    try { Tex.Release(); UnityEngine.Object.Destroy(Tex); } catch (Exception) { }
                }
                Tex = null;
                Ptr = IntPtr.Zero;
            }
        }

        private static readonly Owned _color = new Owned("colour"), _depth = new Owned("depth"), _motion = new Owned("motion");
        private static readonly Owned _opaque = new Owned("opaque capture"), _afterAlpha = new Owned("after-transparent capture");

        private static RenderTexture _dest;              // the game's output texture of the last frame (compared by reference)
        private static IntPtr _outputTex;

        // ------------------------------------------------------------------ camera command buffers
        // Immediate path: depth + motion of this camera, at BeforeImageEffects.
        private static CommandBuffer _dmBuf;
        private static Camera _depthMotionCam;
        private static RenderTexture _dmDepthFor, _dmMotionFor;
        // Reactive captures.
        private static CommandBuffer _opaqueBuf, _afterBuf;
        private static Camera _capCam;
        private static RenderTexture _opaqueFor, _afterFor, _afterSrcFor;
        private static bool _afterSrcWasNull;

        private static readonly RenderTargetIdentifier IdDepth = new RenderTargetIdentifier(BuiltinRenderTextureType.ResolvedDepth);
        private static readonly RenderTargetIdentifier IdMotion = new RenderTargetIdentifier(BuiltinRenderTextureType.MotionVectors);
        private static readonly RenderTargetIdentifier IdCameraTarget = new RenderTargetIdentifier(BuiltinRenderTextureType.CameraTarget);
        private static readonly int GlobalDepthId = Shader.PropertyToID("_CameraDepthTexture");
        private static readonly int GlobalMotionId = Shader.PropertyToID("_CameraMotionVectorsTexture");

        // ------------------------------------------------------------------ bookkeeping
        private static int _recovering;                  // FsrRules.OnStatus counter (DEVICE_LOST frames in a row)
        private static int _framesSinceRelease, _lastCountedFrame = -1;
        private static float _healthySince = -1f;
        private static string _providerLabel;            // "FSR4 4.1.2" / "FSR 3.1.6", for the resolution line
        private static int _loggedRw, _loggedRh, _loggedOw, _loggedOh;
        private static float _nextSizeLog;
        private static bool _warnedForeignDepth;
        private static bool _debugOn;
        private static int _debugLines, _exceptionLogs;
        private static long _nextDebugTick;
        // sliding main-thread window: per-bucket sum and count, the open bucket's end, the next log time
        private static readonly double[] _avgSum = new double[AvgBuckets + 1];   // 16 closed buckets + the open one
        private static readonly int[] _avgCount = new int[AvgBuckets + 1];
        private static int _avgBucket;
        private static long _avgBucketEnd, _nextAvgLogTick;
        private static readonly Stopwatch _clock = new Stopwatch();
        private static RtFsrFrameParams _params;

        private static bool RenderedRecently(int frames) => LastUpscaleFrame >= 0 && Time.frameCount - LastUpscaleFrame < frames;

        /// The 1.4 context bits of the next frame / prewarm (FsrBackend.Prewarm adds them too).
        internal static uint ContextBits14() =>
            FsrFrameMath.ContextBits14(FsrBackend.HasDynres && FsrSettings.DynamicResContextOn, FsrBackend.HasDebugView && _debugVisCtx);

        // the game's colour texture: SSAAPropagator._inputTexture of the camera, its pointer fetched once per object
        private static AccessTools.FieldRef<SSAAPropagator, RenderTexture> _inputRef;
        private static bool _inputRefTried;
        private static Camera _propCam;
        private static SSAAPropagator _prop;
        private static RenderTexture _gameSrc;
        private static IntPtr _gameSrcPtr;
        private static bool _gameColourLogged;

        // ------------------------------------------------------------------ the frame
        /// Hands one frame to FSR 4. True = submitted (the game must skip its own FSR 3); false = the game renders it.
        /// cb = the game's post-process command buffer, or null when the game runs this frame's upscaling at once.
        internal static bool Upscale(Camera cam, RenderTexture source, RenderTexture destination, CommandBuffer cb,
                                     bool opticOnScreen, RenderTexture afterTransparent, Renderer lens)
        {
            if (cam == null || source == null || destination == null || Stopped || !FsrBackend.Ready) return false;
            _clock.Restart();
            bool done = false;
            try
            {
                done = Frame(cam, source, destination, cb, opticOnScreen, afterTransparent, lens);
            }
            catch (Exception e)
            {
                done = false;
                if (_exceptionLogs++ < 3) Plugin.Log.LogError("[fsr] frame skipped (the game's upscaling renders it): " + e);
            }
            _clock.Stop();
            TrackMainThreadTime((float)_clock.Elapsed.TotalMilliseconds);
            return done;
        }

        private static bool Frame(Camera cam, RenderTexture source, RenderTexture destination, CommandBuffer cb,
                                  bool opticOnScreen, RenderTexture afterTransparent, Renderer lens)
        {
            int frame = Time.frameCount;
            if (frame != _lastCountedFrame) { _lastCountedFrame = frame; _framesSinceRelease++; }

            // 1. the previous dispatch's status (asynchronous: it belongs to the frame before)
            int status = FsrBackend.ReadStatus();
            NoteHealth(status);
            if (FsrRules.OnStatus(status, ref _recovering) == FsrRules.Act.Stop)
            {
                StopSession();
                string err = FsrBackend.LastError;
                Plugin.Log.LogWarning("[fsr] native status " + status + (string.IsNullOrEmpty(err) ? "" : " (" + err + ")") +
                                      ": FSR 4 stops, the game's own upscaling is used for this session");
                Availability.RuntimeFailed(status);
                return false;
            }
            bool refetch = status != RtNative.FsrStatusOk;

            // 2. inputs
            const DepthTextureMode needed = DepthTextureMode.Depth | DepthTextureMode.MotionVectors;
            if ((cam.depthTextureMode & needed) != needed) cam.depthTextureMode |= needed;

            int rw = source.width, rh = source.height, ow = destination.width, oh = destination.height;
            bool recorded = cb != null;
            FsrBackend.FeaturesSeen();
            bool skinOn = FsrSettings.CharacterMotionRtOn;
            if (!_skinSeenOnce) { _skinSeenOnce = true; _skinOnSeen = skinOn; }   // FsrBackend.Start configured the device with it
            else if (skinOn != _skinOnSeen)
            {
                // the FSR device follows the setting (FsrBackend.DeviceModeNow): configure, then a prewarm of the live size, which
                // native runs before this frame's dispatch and which moves the context to the new device (one ~85 ms pause, logged)
                _skinOnSeen = skinOn;
                FsrBackend.DeviceFollowsSkinMotion(skinOn);
            }
            NotePropagator(cam);
            IntPtr gameColour = recorded ? GameColour(source, refetch) : IntPtr.Zero;
            if (gameColour == IntPtr.Zero) _color.Fit(rw, rh, source.format);
            else _color.Free();   // its video memory back while the game's texture is used directly (re-made on demand)
            _depth.Fit(rw, rh, RenderTextureFormat.RFloat);
            _motion.Fit(rw, rh, RenderTextureFormat.RGHalf);

            bool reactiveOn = FsrRules.ReactiveWanted(FsrSettings.AutoReactive.Value, ProviderFsr4Hint) && FsrBackend.ReactiveConsumed != false;
            if (!reactiveOn && FsrSettings.AutoReactive.Value && !_reactiveSkipLogged)
            {
                _reactiveSkipLogged = true;
                Plugin.Log.LogInfo("[fsr] reactive mask skipped: " + (FsrBackend.ReactiveConsumed == false
                    ? "the running upscaler does not read it (AMD's resource requirements)" : "FSR 4 does not use it"));
            }
            if (reactiveOn)
            {
                _opaque.Fit(rw, rh, source.format);
                _afterAlpha.Fit(rw, rh, source.format);
            }

            if (refetch)
            {
                _color.Refetch(); _depth.Refetch(); _motion.Refetch(); _opaque.Refetch(); _afterAlpha.Refetch();
            }
            if (refetch || !ReferenceEquals(destination, _dest))
            {
                _dest = destination;
                _outputTex = destination.GetNativeTexturePtr();
            }
            IntPtr colourPtr = gameColour != IntPtr.Zero ? gameColour : _color.Ptr;
            if (colourPtr == IntPtr.Zero || _depth.Ptr == IntPtr.Zero || _motion.Ptr == IntPtr.Zero || _outputTex == IntPtr.Zero)
                return false;

            if (recorded)
            {
                if (gameColour == IntPtr.Zero)
                {
                    bool plainCopy = source.antiAliasing <= 1 && source.graphicsFormat == _color.Tex.graphicsFormat;
                    if (plainCopy) cb.CopyTexture(source, _color.Tex); else cb.Blit(source, _color.Tex);
                }
                cb.Blit(IdDepth, _depth.Tex);
                cb.Blit(IdMotion, _motion.Tex);
                if (FsrSettings.CharacterMotionRtOn) SkinMotion.Apply(cb, new RenderTargetIdentifier(_motion.Tex), rw, rh);
                LensMotion.Record(cb, cam, lens, _motion.Tex, rw, rh, frame, _prop);
                if (!(_depthMotionCam is null)) DetachDepthMotion();   // the immediate path's buffer, only if it was ever attached
            }
            else
            {
                bool plainCopy = source.antiAliasing <= 1 && source.graphicsFormat == _color.Tex.graphicsFormat;
                Texture globalDepth = Shader.GetGlobalTexture(GlobalDepthId), globalMotion = Shader.GetGlobalTexture(GlobalMotionId);
                if (globalDepth == null || globalMotion == null) return false;
                if (!_warnedForeignDepth && (globalDepth.width != rw || globalDepth.height != rh))
                {
                    _warnedForeignDepth = true;
                    Plugin.Log.LogWarning("[fsr] the global depth texture is " + globalDepth.width + "x" + globalDepth.height + ", not the render size " +
                                          rw + "x" + rh + ": another camera wrote it; depth and motion are captured from this camera instead");
                }
                if (plainCopy) Graphics.CopyTexture(source, _color.Tex); else Graphics.Blit(source, _color.Tex);
                if (AttachDepthMotion(cam))
                {
                    // the capture event of this frame has passed: this one frame takes the globals
                    Graphics.Blit(globalDepth, _depth.Tex);
                    Graphics.Blit(globalMotion, _motion.Tex);
                }
            }

            // 3. reactive captures
            IntPtr opaqueOnlyTex = IntPtr.Zero, preUpscaleTex = IntPtr.Zero;
            if (reactiveOn)
            {
                AttachCaptures(cam, afterTransparent);
                opaqueOnlyTex = _opaque.Ptr;
                preUpscaleTex = _afterAlpha.Ptr;
            }
            else
            {
                DetachCaptures();
                _opaque.Free(); _afterAlpha.Free();   // their video memory back while the upscaler does not use them (re-made on demand)
            }

            // 4. camera values, flags, submit
            Vector2 taaOffset = TemporalAntialiasing.jitterPixelSpace;   // pixels
            float jx = FsrFrameMath.Jitter(taaOffset.x, 1f, false);   // the game's convention: scale 1, no flip
            float jy = FsrFrameMath.Jitter(taaOffset.y, 1f, false);
            float mvx = FsrFrameMath.MotionScale(rw), mvy = FsrFrameMath.MotionScale(rh);
            float near = cam.nearClipPlane, far = cam.farClipPlane;
            float fovRad = FsrFrameMath.VerticalFov(cam.projectionMatrix.m11);
            float frameMs = FsrFrameMath.FrameTimeMs(Time.deltaTime);
            float sharp = Sharpness(FsrSettings.Sharpness.Value, rw, ow);
            bool reset = RequestHistoryReset;
            RequestHistoryReset = false;
            bool optic = reactiveOn && opticOnScreen;
            NoteDebugView();
            uint flags = FsrFrameMath.Flags(FsrFrameMath.IsHdr((int)source.format), FsrSettings.InfiniteDepth.Value,
                                            FsrSettings.UpscalerChoice == UpscalerVersion.Fsr4WithFallback,
                                            opaqueOnlyTex != IntPtr.Zero, optic, reset) | ContextBits14();
            DebugViewShown = _debugVisCtx && DebugViewHeld && FsrBackend.HasDebugView;
            if (DebugViewShown) flags |= RtNative.FsrfDrawDebug;
            LastContextFlags = flags & ~(FsrRules.PerFrameFlags | RtNative.FsrfDrawDebug);
            GameColourUsed = gameColour != IntPtr.Zero;

            int slot = FsrFrameMath.RingSlot(frame);
            _params.slot = (uint)slot;
            _params.color = colourPtr; _params.depth = _depth.Ptr; _params.motionVectors = _motion.Ptr; _params.output = _outputTex;
            _params.colorOpaqueOnly = opaqueOnlyTex; _params.colorPreUpscale = preUpscaleTex;
            _params.renderWidth = rw; _params.renderHeight = rh; _params.upscaleWidth = ow; _params.upscaleHeight = oh;
            _params.jitterOffsetX = jx; _params.jitterOffsetY = jy; _params.motionVectorScaleX = mvx; _params.motionVectorScaleY = mvy;
            _params.cameraNear = near; _params.cameraFar = far; _params.cameraFovAngleVertical = fovRad; _params.frameTimeDelta = frameMs;
            _params.sharpness = sharp; _params.flags = flags;
            int rc = FsrBackend.Submit(ref _params);
            if (rc != 0)
            {
                StopSession();
                Plugin.Log.LogWarning("[fsr] RtFsrSubmit refused the frame (returned " + rc + "): the game's own upscaling is used for this session");
                Availability.RuntimeFailed(RtNative.FsrStatusBadParams);
                return false;
            }

            bool marks = RtTimeline.On;
            if (marks) RtTimeline.MarkFsr(cb, true);
            FsrBackend.Issue(cb, slot);
            if (marks) RtTimeline.MarkFsr(cb, false);
            try
            {
                FgModule.Submit(cam, _depth.Ptr, _motion.Ptr, rw, rh, jx, jy, mvx, mvy, near, far, fovRad, frameMs,
                                FsrSettings.InfiniteDepth.Value, reset, opticOnScreen, cb);
            }
            catch (Exception e) { FgModule.Disable("submit failed: " + e.Message); }
            // the game's FSR 3 also leaves its buffer targeting the destination; later post-process passes expect that
            if (recorded) cb.SetRenderTarget(destination);

            // 5. after the hand-over
            LastUpscaleFrame = frame;
            CurRenderW = rw; CurRenderH = rh; CurOutW = ow; CurOutH = oh;
            Plugin.Prewarm.Observe(rw, rh, ow, oh);
            LogSizeChange(rw, rh, ow, oh);
            if (FsrSettings.DebugLog.Value) DebugLine(cam, frame, rw, rh, ow, oh, jx, jy, taaOffset, recorded, opticOnScreen, afterTransparent, flags);
            else _debugOn = false;
            return true;
        }

        // ------------------------------------------------------------------ 1.4 helpers
        // ratio-aware sharpness (FsrRules.EffectiveSharpnessAt(setting, output / render)); render width 0 = the 1.3 rule.
        private static float Sharpness(float setting, int rw, int ow) =>
            rw > 0 ? FsrRules.EffectiveSharpnessAt(setting, ow / (float)rw)
                   : FsrRules.EffectiveSharpness(setting, ow > 0 && RatioLogic.IsFullResolution(rw / (float)ow));

        /// The camera's SSAAPropagator (fetched once per camera): the game's colour texture and the thermal flag live there.
        private static void NotePropagator(Camera cam)
        {
            if (ReferenceEquals(cam, _propCam)) return;
            _propCam = cam;
            _prop = cam != null ? cam.GetComponent<SSAAPropagator>() : null;
            _gameSrc = null; _gameSrcPtr = IntPtr.Zero;
        }

        /// The game's own persistent colour texture as FSR input, or Zero (then our copy is used). Only the post-process path's
        /// SSAAPropagator._inputTexture qualifies (render size, single sample, not pooled); its pointer is fetched once per object.
        private static IntPtr GameColour(RenderTexture source, bool refetch)
        {
            if (!FsrBackend.HasGameInput || !FsrSettings.GameColourBufferOn || _prop == null || source.antiAliasing > 1 || !source.IsCreated())
                return IntPtr.Zero;
            if (!_inputRefTried)
            {
                _inputRefTried = true;
                try { _inputRef = AccessTools.FieldRefAccess<SSAAPropagator, RenderTexture>("_inputTexture"); }
                catch (Exception e) { _inputRef = null; Plugin.Log.LogWarning("[fsr] the game's colour texture is not reachable (" + e.Message + "): our copy is used"); }
            }
            if (_inputRef == null) return IntPtr.Zero;
            RenderTexture game;
            try { game = _inputRef(_prop); } catch (Exception) { return IntPtr.Zero; }
            if (game == null || !ReferenceEquals(game, source)) return IntPtr.Zero;
            if (refetch || !ReferenceEquals(source, _gameSrc) || _gameSrcPtr == IntPtr.Zero)
            {
                _gameSrc = source;
                _gameSrcPtr = source.GetNativeTexturePtr();   // once per texture object (the game re-creates it on a size change)
            }
            if (!_gameColourLogged && _gameSrcPtr != IntPtr.Zero)
            {
                _gameColourLogged = true;
                Plugin.Log.LogInfo("[fsr] colour input: the game's own texture (" + source.width + "x" + source.height + " " + source.format + "), no copy");
            }
            return _gameSrcPtr;
        }

        /// The FSR debug view key. The first press puts DEBUG_VIS into the context word (one re-creation, logged) until the
        /// context is released; the view is drawn while the key is held.
        private static void NoteDebugView()
        {
            if (!DebugViewHeld || _debugVisCtx) return;
            if (!FsrBackend.HasDebugView)
            {
                if (!_debugMissingLogged) { _debugMissingLogged = true; Plugin.Log.LogInfo("[fsr] FSR debug view key: this ToastRT.dll has no \"fsr-debug-view\""); }
                return;
            }
            _debugVisCtx = true;
            Plugin.Log.LogInfo("[fsr] FSR debug view: the context is re-created once with AMD's debug visualisation (+~10 MB, one pause of ~85 ms); " +
                               "it is drawn while the key is held");
        }

        // ------------------------------------------------------------------ health and provider
        private static void NoteHealth(int status)
        {
            if (status != RtNative.FsrStatusOk) { _healthySince = -1f; return; }
            if (_healthySince < 0f || !RenderedRecently(RenderingWindow)) _healthySince = Time.realtimeSinceStartup;
        }

        /// Reads the live context's provider from the native stats (Status calls it 4 times per second).
        internal static void RefreshProvider()
        {
            if (!FsrBackend.Ready || Stopped || _framesSinceRelease < ProviderMinFrames || !RenderedRecently(RenderingWindow)) return;
            string name = FsrBackend.Provider;
            if (string.IsNullOrEmpty(name) || name == "none") return;
            bool fsr4 = FsrBackend.IsFsr4;
            if (ProviderKnown && name == ProviderName && fsr4 == ProviderIsFsr4) return;
            ProviderName = name;
            ProviderIsFsr4 = fsr4;
            ProviderKnown = true;
            _lastProviderFsr4 = fsr4;
            _providerLabel = (fsr4 ? "FSR4 " : "FSR ") + name;
            Plugin.Log.LogInfo("[fsr] provider: " + _providerLabel + (fsr4 ? "" : " (FSR 4 is not running on this card or was switched off)"));
            Status.Fsr4StateChanged();
        }

        private static void LogSizeChange(int rw, int rh, int ow, int oh)
        {
            if (rw == _loggedRw && rh == _loggedRh && ow == _loggedOw && oh == _loggedOh) return;
            float now = Time.realtimeSinceStartup;
            if (now < _nextSizeLog) return;   // logged on a later frame if the size stays changed
            _nextSizeLog = now + SizeLogInterval;
            _loggedRw = rw; _loggedRh = rh; _loggedOw = ow; _loggedOh = oh;
            Plugin.Log.LogInfo("[fsr] active: " + (_providerLabel ?? "FSR (provider not reported yet)") + ", " + rw + "x" + rh + " -> " + ow + "x" + oh);
            Status.Fsr4StateChanged();
        }

        // ------------------------------------------------------------------ VR
        /// A camera the game hands to its FSR 3 pass, or the main camera at a raid / hideout start: a stereo camera means VR, and FSR 4
        /// stays off for the rest of the session (Unity's Camera.stereoEnabled; the game's own upscaling is used).
        internal static void NoteCamera(Camera cam)
        {
            if (StereoActive || cam == null) return;
            bool stereo;
            try { stereo = cam.stereoEnabled; } catch (Exception) { return; }
            if (!stereo) return;
            StereoActive = true;
            Plugin.Log.LogInfo("[vr] stereo camera '" + cam.name + "': " + FsrRules.VrReason);
            Status.Fsr4StateChanged();
        }

        // ------------------------------------------------------------------ diagnostics (Detailed FSR log)
        private static void DebugLine(Camera cam, int frame, int rw, int rh, int ow, int oh, float jx, float jy, Vector2 unityJitter, bool recorded,
                                      bool optic, RenderTexture afterTransparent, uint flags)
        {
            if (!_debugOn) { _debugOn = true; _debugLines = 0; }
            long now = Stopwatch.GetTimestamp();
            if (now < _nextDebugTick || _debugLines >= DebugLinesPerEnable) return;
            _nextDebugTick = now + (long)(DebugEverySeconds * Stopwatch.Frequency);
            _debugLines++;
            Plugin.Log.LogInfo("[fsr] debug frame " + frame + ": " + rw + "x" + rh + " -> " + ow + "x" + oh +
                               ", jitter sent (" + jx.ToString("F4") + ", " + jy.ToString("F4") + "), game jitter (" +
                               unityJitter.x.ToString("F4") + ", " + unityJitter.y.ToString("F4") + "), jitter spread " + JitterSpread(cam) + ", " +
                               (recorded ? "recorded in the post-process buffer" : "immediate") + ", optic " + (optic ? "yes" : "no") +
                               (LensMotion.DrawnThisFrame ? ", lens motion (" + LensMotion.LastMvPxX.ToString("F2") + ", " + LensMotion.LastMvPxY.ToString("F2") + ") px"
                                                          : optic ? ", lens motion off (" + LensMotion.WhyNot + ")" : "") +
                               ", colour " + (GameColourUsed ? "the game's texture" : "our copy") + ", flags 0x" + flags.ToString("x8") +
                               ", optional inputs 0x" + FsrBackend.OptionalInputs.ToString("x") +
                               ", after-transparent source " + (afterTransparent != null ? afterTransparent.name : "camera target"));
        }

        // The live TAA jitter spread of this camera's post-process layer (the game's default is 0.75: offsets within +-0.375 px)
        private static Camera _spreadCam;
        private static PostProcessLayer _spreadLayer;
        private static string JitterSpread(Camera cam)
        {
            try
            {
                if (!ReferenceEquals(cam, _spreadCam)) { _spreadCam = cam; _spreadLayer = cam != null ? cam.GetComponent<PostProcessLayer>() : null; }
                if (_spreadLayer == null || _spreadLayer.temporalAntialiasing == null) return "?";
                return _spreadLayer.temporalAntialiasing.jitterSpread.ToString("F3");
            }
            catch (Exception) { return "?"; }
        }

        /// Main-thread cost of the frame path: mean over the last 4.0 s of real time (16 x 250 ms buckets), refreshed every 250 ms.
        private static void TrackMainThreadTime(float ms)
        {
            long now = Stopwatch.GetTimestamp(), bucketTicks = (long)(AvgBucketSeconds * Stopwatch.Frequency);
            if (_avgBucketEnd == 0) _avgBucketEnd = now + bucketTicks;
            if (now >= _avgBucketEnd)
            {
                // close the open bucket (and any skipped ones), publish the window mean
                long steps = Math.Min(AvgBuckets + 1, (now - _avgBucketEnd) / bucketTicks + 1);
                for (long i = 0; i < steps; i++) { _avgBucket = (_avgBucket + 1) % (AvgBuckets + 1); _avgSum[_avgBucket] = 0; _avgCount[_avgBucket] = 0; }
                _avgBucketEnd += ((now - _avgBucketEnd) / bucketTicks + 1) * bucketTicks;
                double sum = 0; int n = 0;
                for (int i = 0; i <= AvgBuckets; i++) if (i != _avgBucket) { sum += _avgSum[i]; n += _avgCount[i]; }
                if (n > 0) MainThreadMsAvg = (float)(sum / n);
            }
            _avgSum[_avgBucket] += ms; _avgCount[_avgBucket]++;
            if (MainThreadMsAvg == 0f) MainThreadMsAvg = ms;   // before the first bucket closes
            if (FsrSettings.DebugLog.Value && now >= _nextAvgLogTick)
            {
                if (_nextAvgLogTick != 0)
                    Plugin.Log.LogInfo("[fsr] main-thread time of the frame path: " + MainThreadMsAvg.ToString("F3") + " ms on average (last 4 s)");
                _nextAvgLogTick = now + AvgBuckets * bucketTicks;
            }
        }

        // ------------------------------------------------------------------ camera command buffers
        /// Immediate path: the depth / motion capture on this camera. True when it was (re)recorded this call.
        private static bool AttachDepthMotion(Camera cam)
        {
            bool camChanged = !ReferenceEquals(cam, _depthMotionCam);
            if (!camChanged && ReferenceEquals(_dmDepthFor, _depth.Tex) && ReferenceEquals(_dmMotionFor, _motion.Tex)) return false;
            if (_dmBuf == null) _dmBuf = new CommandBuffer { name = "SPT-Redstone FSR depth and motion" };   // no '+': the game sorts buffers by the part after it
            if (camChanged) DetachDepthMotion();
            _dmBuf.Clear();
            _dmBuf.Blit(IdDepth, _depth.Tex);
            _dmBuf.Blit(IdMotion, _motion.Tex);
            _dmDepthFor = _depth.Tex; _dmMotionFor = _motion.Tex;
            if (_depthMotionCam is null)
            {
                cam.AddCommandBuffer(CameraEvent.BeforeImageEffects, _dmBuf);
                _depthMotionCam = cam;
            }
            return true;
        }

        private static void DetachDepthMotion()
        {
            if (_depthMotionCam is null) return;
            if (_depthMotionCam != null && _dmBuf != null)
            {
                try { _depthMotionCam.RemoveCommandBuffer(CameraEvent.BeforeImageEffects, _dmBuf); } catch (Exception) { }
            }
            _depthMotionCam = null;
            _dmDepthFor = _dmMotionFor = null;
        }

        /// The two reactive captures on this camera; each buffer is re-recorded only when its inputs changed.
        private static void AttachCaptures(Camera cam, RenderTexture afterSource)
        {
            if (!ReferenceEquals(cam, _capCam)) DetachCaptures();
            if (_opaqueBuf == null)
            {
                _opaqueBuf = new CommandBuffer { name = "SPT-Redstone FSR opaque capture" };
                _afterBuf = new CommandBuffer { name = "SPT-Redstone FSR after-transparent capture" };
            }
            if (!ReferenceEquals(_opaqueFor, _opaque.Tex))
            {
                _opaqueBuf.Clear();
                _opaqueBuf.Blit(IdCameraTarget, _opaque.Tex);
                _opaqueFor = _opaque.Tex;
            }
            bool srcNull = afterSource == null;
            if (!ReferenceEquals(_afterFor, _afterAlpha.Tex) || srcNull != _afterSrcWasNull || (!srcNull && !ReferenceEquals(afterSource, _afterSrcFor)))
            {
                _afterBuf.Clear();
                if (srcNull) _afterBuf.Blit(IdCameraTarget, _afterAlpha.Tex);
                else _afterBuf.Blit(afterSource, _afterAlpha.Tex);
                _afterFor = _afterAlpha.Tex;
                _afterSrcFor = srcNull ? null : afterSource;
                _afterSrcWasNull = srcNull;
            }
            if (_capCam is null)
            {
                cam.AddCommandBuffer(CameraEvent.BeforeForwardAlpha, _opaqueBuf);
                cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _afterBuf);
                _capCam = cam;
            }
        }

        private static void DetachCaptures()
        {
            if (_capCam is null) return;
            if (_capCam != null)
            {
                try
                {
                    _capCam.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha, _opaqueBuf);
                    _capCam.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _afterBuf);
                }
                catch (Exception) { }
            }
            _capCam = null;
            _opaqueFor = _afterFor = _afterSrcFor = null;   // a new camera records both buffers again
        }

        private static void DetachAll()
        {
            DetachDepthMotion();
            DetachCaptures();
        }

        private static void StopSession()
        {
            Stopped = true;
            DetachAll();
        }

        // ------------------------------------------------------------------ called by other files
        /// Frees the native context (Enable off, Upscaler changed, the EnableFSR3 guard) and lets FSR 4 try again.
        /// The provider may change (Upscaler or FSR device setting changed): forget the last one (reactive inputs come back until known).
        internal static void ForgetProvider() { _lastProviderFsr4 = null; }

        internal static void ReleaseContext()
        {
            Stopped = false;
            _recovering = 0;
            _framesSinceRelease = 0;
            ProviderKnown = false;
            ProviderName = null;
            _providerLabel = null;
            DetachAll();
            _dest = null;
            _outputTex = IntPtr.Zero;
            _gameSrc = null; _gameSrcPtr = IntPtr.Zero;
            _debugVisCtx = false;
            LensMotion.Reset();
            try { FsrBackend.Release(); } catch (Exception) { }
            Plugin.Prewarm.Force("FSR context released");
        }

        /// Every frame: once FSR 4 has not rendered for a while (menus, a stop, Compare), the camera blits are removed.
        internal static void IdleCheck()
        {
            if (_depthMotionCam is null && _capCam is null) return;
            if (RenderedRecently(IdleDetachFrames)) return;
            DetachAll();
        }
    }
}
