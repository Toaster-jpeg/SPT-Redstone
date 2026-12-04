// 1.4 (C# side): FSR 4 on the scope camera, setting "FSR: 3. Advanced > FSR 4 in scopes" (on by default since 1.4).
// Game facts: one shared optic camera per raid (tag "OpticCamera", 1024² target,
// no SSAA); its PostProcessLayer runs PPv2 TAA WITH the resolve pass (only the main layer's resolve is disabled) inside its
// "Post-processing" command buffer at BeforeImageEffects; the jitter statics are shared with the main camera and configured for
// this camera right before the resolve (PostProcessLayer.Render: ConfigureJitteredProjectionMatrix, then TemporalAntialiasing.Render).
// Hook: a prefix on TemporalAntialiasing.Render(context) for the optic camera only. While this feature is on it records, into the
// same command buffer at the same point, our FSR 4 dispatch at Native AA instead of the TAA resolve, and skips the original:
//   colour = context.source, depth / motion = the optic camera's own ResolvedDepth / MotionVectors (copied into owned 1024² RTs),
//   RtFsrSubmit(slot, flags | RT_FSRF_CTX_SCOPE) + RT_EVENT_FSR_DISPATCH_SCOPE (FSR context 1), output (owned RT) -> context.destination.
// The effect is "DisableTAAResolvePass(true) on the optic layer + our dispatch at its BeforeImageEffects", without touching
// the game's flag: with the resolve disabled PPv2 would not call Render, and Render's prefix is the one point inside that buffer
// with the TAA source / destination already set up (PostProcessLayer.Render keeps using context.destination afterwards).
// Native side (Fsr.cpp): context 1, events 0x7424..0x7426, export 55; C# entry points: FsrBackend.*Scope (see Ctx1 below). Without the "fsr-scope" feature word nothing here
// runs (the game's scope TAA). Prewarm: 1024² -> 1024² Native AA, once per raid while the setting is on; released when it goes off
// or the raid ends (+90 MB only while on). A failing scope context stops this feature for the session (the game's TAA again).
// 1.4: frames whose lens is off the screen (ToastRT.RtScopeLens, shared with the scope's ray tracing) are left
// to the game's TAA (no copies, no dispatch); the record is an RtHitch section ("fsr.scope") and Frames counts the taken frames.
using System;
using HarmonyLib;
using ToastRT;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace Redstone.Fsr
{
    internal static class ScopeFsr
    {
        internal const int PrewarmSize = 1024;   // OpticCameraManager.OpticFinalResolution (default)
        internal static int LastFrame { get; private set; } = -1;     // Time.frameCount of the last scope frame FSR 4 took
        internal static float GpuMs;                                  // context 1 dispatch ms (native stats, 4x/s)
        internal static string StopReason;                            // non-null = off for this session
        internal static int Frames;                                   // scope frames FSR 4 took (RtHitch's [stats] GPU means)

        private static bool _prewarmed;
        private static float _nextPoll;
        private static int _logs;
        private static RtFsrFrameParams _params;
        private static TemporalAntialiasing _taaTaken;   // the optic TAA whose resolve we replaced (its history is reset when we stop)

        private static readonly Rt _color = new Rt("scope colour"), _depth = new Rt("scope depth"), _motion = new Rt("scope motion"),
                                   _out = new Rt("scope output");
        private static readonly RenderTargetIdentifier IdDepth = new RenderTargetIdentifier(BuiltinRenderTextureType.ResolvedDepth);
        private static readonly RenderTargetIdentifier IdMotion = new RenderTargetIdentifier(BuiltinRenderTextureType.MotionVectors);

        /// The native side can do it (feature word, FSR 4 ready and allowed), independent of the setting and of the optic.
        internal static bool NativeReady => StopReason == null && Availability.Fsr4MayRun && Ctx1.Supported;

        // ---- FSR context 1 calls, all in one place: FsrBackend's scope API (ScopeSupported / PrewarmScope / SubmitScope /
        //      IssueScope / ReleaseScope / ScopeStatus / ScopeDispatchMs; flags | RT_FSRF_CTX_SCOPE, events 0x7424..0x7426,
        //      data = slot, stats of export 55).
        private static class Ctx1
        {
            internal static bool Supported => FsrBackend.ScopeSupported;
            internal static bool Prewarm(int rw, int rh, int ow, int oh, uint flags) => FsrBackend.PrewarmScope(rw, rh, ow, oh, flags);
            internal static int Submit(ref RtFsrFrameParams p) => FsrBackend.SubmitScope(ref p);
            internal static void Issue(CommandBuffer cb, int slot) => FsrBackend.IssueScope(cb, slot);
            internal static void Release() => FsrBackend.ReleaseScope();
            internal static int Status => FsrBackend.ScopeStatus;
            internal static float DispatchMs => FsrBackend.ScopeDispatchMs;
        }

        /// FSR 4 takes the scope picture this frame: setting on, native ready, the main view is on FSR 4 (not Compare).
        internal static bool Wanted => FsrSettings.ScopeFsr4On && NativeReady && RatioSteps.Fsr4Rendering(2);

        // ------------------------------------------------------------------ the hook
        /// Prefix on TemporalAntialiasing.Render(PostProcessRenderContext context). True = PPv2's own resolve runs.
        internal static bool RenderPrefix(TemporalAntialiasing __instance, PostProcessRenderContext context)
        {
            try
            {
                Camera cam = context != null ? context.camera : null;
                if (cam == null || !cam.CompareTag("OpticCamera")) return true;
                // Also not while the lens is off the screen (RtScopeLens; the game's TAA takes the unseen frames,
                // FSR 4 restarts with a reset when the lens comes back near the screen)
                if (!Wanted || !RtScopeLens.OnScreen()) { GiveBack(); return true; }
                long h = RtHitch.Begin();   // [stats] plugin means
                bool taken = Record(__instance, context, cam);
                RtHitch.End(h, "fsr.scope");
                if (!taken) { GiveBack(); return true; }
                Frames++;
                return false;
            }
            catch (Exception e)
            {
                Stop("scope frame failed: " + e.GetType().Name + ": " + e.Message);
                return true;
            }
        }

        private static bool Record(TemporalAntialiasing taa, PostProcessRenderContext ctx, Camera cam)
        {
            CommandBuffer cb = ctx.command;
            int w = ctx.width, h = ctx.height;
            if (cb == null || w <= 0 || h <= 0 || ctx.stereoActive) return false;
            int frame = Time.frameCount;

            // the previous scope dispatch's status (asynchronous): a hard error stops this feature
            int st = Ctx1.Status;
            if (FsrRules.Stops(st) && st != RtNative.FsrStatusDeviceLost && LastFrame >= 0)
            {
                Stop("native scope status " + st + " (" + FsrRules.StatusText(st) + ")");
                return false;
            }

            const DepthTextureMode needed = DepthTextureMode.Depth | DepthTextureMode.MotionVectors;
            if ((cam.depthTextureMode & needed) != needed) cam.depthTextureMode |= needed;

            RenderTextureFormat fmt = ctx.sourceFormat;
            bool refetch = st != RtNative.FsrStatusOk && st != RtNative.FsrStatusNotInit;
            _color.Fit(w, h, fmt, false); _depth.Fit(w, h, RenderTextureFormat.RFloat, false);
            _motion.Fit(w, h, RenderTextureFormat.RGHalf, false); _out.Fit(w, h, fmt, true);
            if (refetch) { _color.Refetch(); _depth.Refetch(); _motion.Refetch(); _out.Refetch(); }
            if (_color.Ptr == IntPtr.Zero || _depth.Ptr == IntPtr.Zero || _motion.Ptr == IntPtr.Zero || _out.Ptr == IntPtr.Zero) return false;

            cb.BeginSample("SPT-Redstone FSR 4 scope");
            cb.Blit(ctx.source, _color.Tex);
            cb.Blit(IdDepth, _depth.Tex);
            cb.Blit(IdMotion, _motion.Tex);

            // TemporalAntialiasing.jitterPixelSpace was set for THIS camera by ConfigureJitteredProjectionMatrix just before Render
            Vector2 j = TemporalAntialiasing.jitterPixelSpace;
            bool reset = LastFrame < 0 || frame - LastFrame > 1;    // scope (re)opened or another sight: no usable history
            uint flags = FsrFrameMath.Flags(FsrFrameMath.IsHdr((int)fmt), FsrSettings.InfiniteDepth.Value,
                                            FsrSettings.UpscalerChoice == UpscalerVersion.Fsr4WithFallback, false, false, reset);
            int slot = FsrFrameMath.RingSlot(frame);
            _params.slot = (uint)slot;
            _params.color = _color.Ptr; _params.depth = _depth.Ptr; _params.motionVectors = _motion.Ptr; _params.output = _out.Ptr;
            _params.colorOpaqueOnly = IntPtr.Zero; _params.colorPreUpscale = IntPtr.Zero;
            _params.renderWidth = w; _params.renderHeight = h; _params.upscaleWidth = w; _params.upscaleHeight = h;
            _params.jitterOffsetX = FsrFrameMath.Jitter(j.x, 1f, false); _params.jitterOffsetY = FsrFrameMath.Jitter(j.y, 1f, false);
            _params.motionVectorScaleX = FsrFrameMath.MotionScale(w); _params.motionVectorScaleY = FsrFrameMath.MotionScale(h);
            _params.cameraNear = cam.nearClipPlane; _params.cameraFar = cam.farClipPlane;
            _params.cameraFovAngleVertical = FsrFrameMath.VerticalFov(cam.projectionMatrix.m11);
            _params.frameTimeDelta = FsrFrameMath.FrameTimeMs(Time.deltaTime);
            _params.sharpness = FsrRules.EffectiveSharpnessAt(FsrSettings.Sharpness.Value, 1f);   // Native AA: no sharpening by default
            _params.flags = flags;
            int rc = Ctx1.Submit(ref _params);   // sets RT_FSRF_CTX_SCOPE and the size
            if (rc != 0)
            {
                cb.EndSample("SPT-Redstone FSR 4 scope");
                Stop("RtFsrSubmit refused the scope frame (" + rc + ")");
                return false;   // the copies already recorded are harmless; PPv2's resolve renders this frame
            }
            Ctx1.Issue(cb, slot);
            cb.Blit(_out.Tex, ctx.destination);
            cb.EndSample("SPT-Redstone FSR 4 scope");

            if (LastFrame < 0 && _logs++ < 5)
                Plugin.Log.LogInfo("[fsr] FSR 4 in scopes: active (" + w + "x" + h + " Native AA, context 1) instead of the game's scope TAA");
            LastFrame = frame;
            _taaTaken = taa;
            return true;
        }

        /// We stopped taking the scope frames: PPv2's TAA history is from before, so it starts fresh (once).
        private static void GiveBack()
        {
            if (ReferenceEquals(_taaTaken, null)) return;
            TemporalAntialiasing t = _taaTaken;
            _taaTaken = null;
            LastFrame = -1;
            try { AccessTools.Method(typeof(TemporalAntialiasing), "ResetHistory")?.Invoke(t, null); } catch (Exception) { }
        }

        private static void Stop(string why)
        {
            if (StopReason != null) return;
            StopReason = why;
            GiveBack();
            Plugin.Log.LogWarning("[fsr] FSR 4 in scopes stopped for this session: " + why + "; the game's scope anti-aliasing is used");
            Release("stopped");
        }

        // ------------------------------------------------------------------ prewarm / release / stats (Plugin.Update)
        /// 4 times per second: prewarm context 1 in a raid while the setting is on; release it when off or out of the raid.
        internal static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextPoll) return;
            _nextPoll = now + 0.25f;
            try
            {
                bool want = FsrSettings.ScopeFsr4On && NativeReady && Modes.CurrentKind() == SceneKind.Raid;
                if (want && !_prewarmed) Prewarm();
                else if (!want && (_prewarmed || _color.Tex != null)) Release(FsrSettings.ScopeFsr4On ? "not in a raid" : "setting off");
                if (!want && !ReferenceEquals(_taaTaken, null) && !FsrSettings.ScopeFsr4On) GiveBack();
                GpuMs = _prewarmed && LastFrame >= 0 && Time.frameCount - LastFrame < 30 && Ctx1.Status == RtNative.FsrStatusOk ? Ctx1.DispatchMs : 0f;
            }
            catch (Exception e) { Stop("scope prewarm failed: " + e.GetType().Name + ": " + e.Message); }
        }

        private static void Prewarm()
        {
            uint flags = FsrFrameMath.Flags(true, FsrSettings.InfiniteDepth.Value, FsrSettings.UpscalerChoice == UpscalerVersion.Fsr4WithFallback,
                                            false, false, false);
            _prewarmed = true;   // asked once; a refusal is not retried every poll
            if (!Ctx1.Prewarm(PrewarmSize, PrewarmSize, PrewarmSize, PrewarmSize, flags)) return;
            Plugin.Log.LogInfo("[fsr] FSR 4 in scopes: context 1 prewarmed (" + PrewarmSize + "x" + PrewarmSize + " Native AA)");
        }

        internal static void Release(string why)
        {
            if (!_prewarmed && _color.Tex == null) return;   // also frees textures left after a refused prewarm
            _prewarmed = false;
            GpuMs = 0f;
            try { Ctx1.Release(); } catch (Exception) { }
            _color.Free(); _depth.Free(); _motion.Free(); _out.Free();
            Plugin.Log.LogInfo("[fsr] FSR 4 in scopes: context 1 released (" + why + ")");
        }

        /// Setting changed in F12: on = prewarmed at the next poll; off = the game's scope TAA from the next frame, memory freed.
        internal static void SettingChanged()
        {
            _nextPoll = 0f;
            if (!FsrSettings.ScopeFsr4On) { GiveBack(); Release("setting off"); }
        }

        // ------------------------------------------------------------------ owned render textures (no depth, no mips, point, clamp)
        private sealed class Rt
        {
            private readonly string _name;
            internal RenderTexture Tex;
            internal IntPtr Ptr;
            internal Rt(string name) { _name = name; }

            internal void Fit(int w, int h, RenderTextureFormat f, bool randomWrite)
            {
                if (Tex != null && Tex.IsCreated() && Tex.width == w && Tex.height == h && Tex.format == f) return;
                Free();
                var rt = new RenderTexture(w, h, 0, f, RenderTextureReadWrite.Linear) { name = "SPT-Redstone FSR " + _name };
                rt.useMipMap = rt.autoGenerateMips = false;
                rt.antiAliasing = 1;
                rt.enableRandomWrite = randomWrite;
                rt.filterMode = FilterMode.Point; rt.wrapMode = TextureWrapMode.Clamp;
                if (!rt.Create()) Plugin.Log.LogWarning("[fsr] " + rt.name + " " + w + "x" + h + " " + f + " could not be created");
                Tex = rt;
                Ptr = rt.GetNativeTexturePtr();
            }

            internal void Refetch() { if (Tex != null) Ptr = Tex.GetNativeTexturePtr(); }

            internal void Free()
            {
                if (Tex != null) { try { Tex.Release(); UnityEngine.Object.Destroy(Tex); } catch (Exception) { } }
                Tex = null;
                Ptr = IntPtr.Zero;
            }
        }
    }
}
