// Measuring tools (1.5; no look change, nothing runs unless switched on or a capture runs):
//
// "Post-chain timing" (RT: 5. Debug, default off): GPU time of the game's image chain after our composite, per stage, as
//   window means in every [stats] line (AppendStats, keys post_*) and as marks in GPU timelines. Marks are RT_EVENT_TL_MARK
//   plugin events (ids: Timeline.h TlPostMark): 20 / 21 = command buffers on the FPS camera at AfterForwardAlpha /
//   AfterImageEffects (everything from the end of the transparent pass through the last OnRenderImage effect: PPv2 with FSR 4,
//   the lens redraw, Uber, the whole OnRenderImage chain); 10 / 11 = FSR 4's dispatch (FsrFrame.Upscale via RtTimeline.MarkFsr);
//   22..35 = Harmony prefix / postfix around the OnRenderImage of TOD_Scattering (opaque, before 20), UltimateBloom,
//   PrismEffects, BloomAndFlares, CC_Vintage (the LUT), CC_Sharpen and SSAAImpl (the final copy), FPS camera only. The native
//   timer (ToastRT.dll RtDebugPostTimes, export 56) takes one D3D11 timestamp per mark and keeps cumulative sums; this file
//   differences two reads per [stats] window. While a GPU timeline records, the same marks are installed (named in its meta).
//   Cost while on: about 16 plugin events per frame (main thread: one ExecuteCommandBuffer each, a few us in all), as many
//   D3D11 timestamp queries; off: one bool test per hooked effect per frame (the Harmony patches stay once installed).
//
// Capture fields - while a frame capture runs (RtCapture.Busy), the PrismEffects.OnRenderImageInternal prefix /
//   postfix of the FPS camera copy Prism's real source (the display-size HDR target, after FSR 4) and destination (its LDR
//   output) and its 1x1 adaptation texture into three own textures, registered with RtDebugCaptureGameTexture 1 / 2 / 3 right
//   before the capture is armed (RegisterGameTextures, called from RtCapture.CapNative.Arm): ToastRT.dll copies them at the
//   next FRAME_BEGIN of each captured frame (capture.json post.prism_in / post.prism_out / post.prism_adapt). Sizes / formats
//   come from the last Prism frame seen (the prefix keeps the two references, nothing else, every frame). The textures are
//   unregistered and freed when the capture ends. Code 4 = the game's own _ScopeMask global texture (post.scope_mask).
//
// "Capture: character mask" (default on): the 1.4 stencil mask texture (RT_SHARED_STENCIL, 2 MB) is prewarmed, and
//   drawn only while a capture runs (RtCamera RtStencilMask addenda), so captures get in.stencil (0.5 character, 1 hands)
//   without the test setting; the first-person motion use of the mask stays with "Test: first-person motion from the game
//   hands mask" alone, so images are unchanged.
using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtPost
    {
        internal const string KeyTiming = "Post-chain timing", KeyStencil = "Capture: character mask";
        internal static ConfigEntry<bool> Timing, CaptureStencil;

        // mark ids (ToastRT Timeline.h TlPostMark)
        internal const int MPostBegin = 20, MPostEnd = 21, MTod = 22, MUBloom = 24, MPrism = 26, MBFlares = 28, MLut = 30, MSharpen = 32, MCopy = 34;
        internal const int MCamera = 36;   // our camera stage (PrismHooks) = RtPostTimes stage 9
        internal const int FirstMark = 20, LastMark = 37;
        /// <summary>Names of the marks 20..37 for the timeline meta (index = id - FirstMark).</summary>
        internal static readonly string[] MarkNames =
        {
            "post_begin", "post_end", "tod_begin", "tod_end", "ubloom_begin", "ubloom_end", "prism_begin", "prism_end",
            "bflares_begin", "bflares_end", "lut_begin", "lut_end", "sharpen_begin", "sharpen_end", "copy_begin", "copy_end", "camera_begin", "camera_end"   // + 36 / 37 (camera stage)
        };
        // RtPostTimes stages (ToastRT.h): 0 total, 1 fsr, 2.. the pairs above; 'other' = total minus the stages inside it
        private static readonly string[] StageNames = { "total", "fsr", "tod", "ubloom", "prism", "bflares", "lut", "sharpen", "copy", "camera" };
        private static readonly bool[] InsideTotal = { false, true, false, true, true, true, true, true, true, true };   // TOD_Scattering is an opaque effect (before mark 20); the camera stage is inside the total and NOT inside the prism marks (PrismHooks' prefix runs first: Priority.First), so it counts like the other stages and 'other' is comparable on / off

        /// <summary>Marks are issued this frame (the timer is on, or a GPU timeline records). Read by RtTimeline.On (FSR marks).</summary>
        internal static bool MarksOn;

        private static bool _dead, _patched, _patchedCap, _nativeOn, _noNative;
        private static Harmony _h;
        private static Camera _cam;
        private static GameObject _camGo;
        private static CommandBuffer _cbBegin, _cbEnd;
        private static readonly CommandBuffer[] _cb = new CommandBuffer[LastMark + 1];

        private static ConfigDescription D(string text, int order) =>
            new ConfigDescription(text, null, new Redstone.ConfigurationManagerAttributes { Order = order, IsAdvanced = true });

        /// <summary>RtTimeline.Bind (RtConfig.Bind). Idempotent.</summary>
        internal static void Bind(ConfigFile c)
        {
            Timing = c.Bind(RtConfig.S5, KeyTiming, false, D(
                "For performance reports: measure the GPU time of the game's image effects after the ray tracing (FSR 4, Prism, the " +
                "two blooms, the colour filter, sharpen, final copy) and write the averages into the log's [stats] lines (post_*). " +
                "Costs about 16 GPU timestamps per frame while on.", 892));
            CaptureStencil = c.Bind(RtConfig.S5, KeyStencil, true, D(
                "For bug reports and look tests: frame captures also save the game's character / first-person mask (in.stencil). " +
                "Keeps one small texture (about 2 MB) ready; drawn only while a capture runs. No effect on the picture.", 891));
        }

        // ------------------------------------------------------------------ per frame (RtTimeline.Tick from RtModule.Update)
        internal static void Tick()
        {
            if (_dead) return;
            try { TickInner(); }
            catch (Exception e)
            {
                _dead = true; MarksOn = false;
                try { Uninstall(); SetNative(false); Unregister(); } catch (Exception) { }
                RtModule.Log("[post] post-chain timing / capture textures stopped after an error (RT itself is not affected): " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void TickInner()
        {
            if (_registered && !RtCapture.Busy) Unregister();   // the capture ended (or never started): textures out of the DLL, then freed
            bool up = RtModule.Up && RtHost.Loaded && RtHost.EventFunc != IntPtr.Zero;
            bool timer = up && RtFrame.B(Timing, false);
            Camera cam = up ? RtFrame.FpsCam : null;
            bool marks = cam != null && (timer || RtTimeline.Recording);
            if (timer != _nativeOn) SetNative(timer);
            if (cam != null && !_patchedCap) PatchCapture();   // the Prism capture hook: needed before the first capture is armed
            if (marks && !_patched) Patch();
            if (marks && !ReferenceEquals(cam, _cam)) { Uninstall(); Install(cam); }
            else if (!marks && _cam != null) Uninstall();
            MarksOn = marks && _cam != null;
            if (_cam == null) _camGo = null;
        }

        /// <summary>For RtStencilMask (RtCamera addendum): draw the mask this frame although the test setting is off.</summary>
        internal static bool StencilWanted => RtFrame.B(CaptureStencil, true);
        internal static bool StencilDrawNow => RtCapture.Busy && RtFrame.B(CaptureStencil, true);

        // ------------------------------------------------------------------ marks
        private static CommandBuffer MarkCb(int id)
        {
            var b = new CommandBuffer { name = "SPT-Redstone post timing " + id.ToString(CultureInfo.InvariantCulture) };
            b.IssuePluginEventAndData(RtHost.EventFunc, RtTimeline.EventTlMark, (IntPtr)id);
            return b;
        }

        private static void Install(Camera cam)
        {
            _cam = cam;
            _camGo = cam.gameObject;
            _cbBegin = MarkCb(MPostBegin); _cbEnd = MarkCb(MPostEnd);
            cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _cbBegin);
            cam.AddCommandBuffer(CameraEvent.AfterImageEffects, _cbEnd);
            for (int id = MTod; id <= LastMark; id++) if (_cb[id] == null) _cb[id] = MarkCb(id);
            if (_cb[RtTimeline.MFsrBefore] == null) { _cb[RtTimeline.MFsrBefore] = MarkCb(RtTimeline.MFsrBefore); _cb[RtTimeline.MFsrAfter] = MarkCb(RtTimeline.MFsrAfter); }
        }

        /// <summary>RtTimeline.MarkFsr without a frame command buffer: FSR 4's mark 10 / 11 while only the timer runs.</summary>
        internal static CommandBuffer FsrCb(bool before) => MarksOn ? _cb[before ? RtTimeline.MFsrBefore : RtTimeline.MFsrAfter] : null;

        private static void Uninstall()
        {
            MarksOn = false;
            if (_cbBegin != null)
            {
                try { if (_cam != null) { _cam.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _cbBegin); _cam.RemoveCommandBuffer(CameraEvent.AfterImageEffects, _cbEnd); } } catch (Exception) { }
                _cbBegin.Release(); _cbEnd.Release(); _cbBegin = _cbEnd = null;
            }
            _cam = null; _camGo = null;
        }

        private static void Mark(MonoBehaviour fx, int id)
        {
            if (!MarksOn || fx == null || fx.gameObject != _camGo) return;   // Unity equality (native object), FPS camera only
            CommandBuffer b = _cb[id];
            if (b != null) Graphics.ExecuteCommandBuffer(b);
        }

        // Harmony: one prefix / postfix pair per effect (no lookup per call)
        private static void TodPre(MonoBehaviour __instance) => Mark(__instance, MTod);
        private static void TodPost(MonoBehaviour __instance) => Mark(__instance, MTod + 1);
        private static void UBloomPre(MonoBehaviour __instance) => Mark(__instance, MUBloom);
        private static void UBloomPost(MonoBehaviour __instance) => Mark(__instance, MUBloom + 1);
        private static void PrismPre(MonoBehaviour __instance) => Mark(__instance, MPrism);
        private static void PrismPost(MonoBehaviour __instance) => Mark(__instance, MPrism + 1);
        private static void BFlaresPre(MonoBehaviour __instance) => Mark(__instance, MBFlares);
        private static void BFlaresPost(MonoBehaviour __instance) => Mark(__instance, MBFlares + 1);
        private static void LutPre(MonoBehaviour __instance) => Mark(__instance, MLut);
        private static void LutPost(MonoBehaviour __instance) => Mark(__instance, MLut + 1);
        private static void SharpenPre(MonoBehaviour __instance) => Mark(__instance, MSharpen);
        private static void SharpenPost(MonoBehaviour __instance) => Mark(__instance, MSharpen + 1);
        private static void CopyPre(MonoBehaviour __instance) => Mark(__instance, MCopy);
        private static void CopyPost(MonoBehaviour __instance) => Mark(__instance, MCopy + 1);

        private static Harmony H()
        {
            if (_h == null) _h = new Harmony(RtModule.HarmonyId);
            return _h;
        }

        /// <summary>Installs the timing hooks once, the first time marks are wanted. Never throws; a missing type only loses its stage.</summary>
        private static void Patch()
        {
            if (_patched) return;
            _patched = true;
            int ok = 0;
            var miss = new StringBuilder();
            Harmony h;
            try { h = H(); }
            catch (Exception e) { RtModule.Log("[post] timing hooks not installed: " + e.Message); return; }
            ok += One(h, "TOD_Scattering", "OnRenderImage", nameof(TodPre), nameof(TodPost), miss);
            ok += One(h, "UltimateBloom", "OnRenderImage", nameof(UBloomPre), nameof(UBloomPost), miss);
            ok += One(h, "PrismEffects", "OnRenderImage", nameof(PrismPre), nameof(PrismPost), miss);
            ok += One(h, "UnityStandardAssets.ImageEffects.BloomAndFlares", "OnRenderImage", nameof(BFlaresPre), nameof(BFlaresPost), miss);
            ok += One(h, "CC_Vintage", "OnRenderImage", nameof(LutPre), nameof(LutPost), miss);
            ok += One(h, "CC_Sharpen", "OnRenderImage", nameof(SharpenPre), nameof(SharpenPost), miss);
            ok += One(h, "SSAAImpl", "OnRenderImage", nameof(CopyPre), nameof(CopyPost), miss);
            RtModule.Log("[post] post-chain timing hooks: " + ok + " of 7 installed" + (miss.Length > 0 ? "; missing: " + miss : ""));
        }

        /// <summary>The PrismEffects.OnRenderImageInternal prefix / postfix (remembers the FPS camera's Prism targets every frame,
        /// copies them while a capture runs), once, at the first raid frame with ray tracing up. Never throws.</summary>
        private static void PatchCapture()
        {
            if (_patchedCap) return;
            _patchedCap = true;
            var miss = new StringBuilder();
            int ok = 0;
            try { ok = One(H(), "PrismEffects", "OnRenderImageInternal", nameof(PrismInPre), nameof(PrismInPost), miss); }
            catch (Exception e) { miss.Append(e.Message); }
            if (ok == 0) RtModule.Log("[post] Prism capture hook not installed (" + miss + "): captures have no post.* textures");
        }

        private static int One(Harmony h, string type, string method, string pre, string post, StringBuilder miss)
        {
            try
            {
                Type t = AccessTools.TypeByName(type);
                var m = t != null ? AccessTools.DeclaredMethod(t, method, new[] { typeof(RenderTexture), typeof(RenderTexture) }) : null;
                if (m == null) { miss.Append(miss.Length > 0 ? ", " : "").Append(type).Append('.').Append(method); return 0; }
                h.Patch(m, prefix: new HarmonyMethod(AccessTools.Method(typeof(RtPost), pre)), postfix: new HarmonyMethod(AccessTools.Method(typeof(RtPost), post)));
                return 1;
            }
            catch (Exception e) { miss.Append(miss.Length > 0 ? ", " : "").Append(type).Append('.').Append(method).Append(" (").Append(e.GetType().Name).Append(')'); return 0; }
        }

        // ------------------------------------------------------------------ capture textures ------------
        private static RenderTexture _lastSrc, _lastDst;
        private static PrismEffects _lastPrism;
        private static RenderTexture _capIn, _capOut, _capAdapt;
        private static IntPtr _capInPtr, _capOutPtr, _capAdaptPtr;
        private static bool _registered, _copyWarned;

        private static void PrismInPre(PrismEffects __instance, RenderTexture source, RenderTexture destination)
        {
            if (__instance == null) return;
            Remember(__instance, source, destination);
            if (_registered && RtCapture.Busy && ReferenceEquals(__instance, _lastPrism)) Copy(source, _capIn);
        }

        private static void PrismInPost(PrismEffects __instance, RenderTexture source, RenderTexture destination)
        {
            if (!_registered || !RtCapture.Busy || !ReferenceEquals(__instance, _lastPrism)) return;
            Copy(destination, _capOut);
            try { Copy(__instance.AdaptationTexture, _capAdapt); } catch (Exception) { }
        }

        /// PrismHooks.Prefix after our camera stage's event (OnRenderImageInternal does not run then): the same
        /// bookkeeping, and while a capture runs our input / output become post.prism_in / post.prism_out (post.prism_adapt stays empty).
        internal static void CameraFrame(PrismEffects p, RenderTexture src, RenderTexture dst)
        {
            if (p == null) return;
            Remember(p, src, dst);
            if (_registered && RtCapture.Busy && ReferenceEquals(p, _lastPrism)) { Copy(src, _capIn); Copy(dst, _capOut); }
        }

        /// Keeps the FPS camera's Prism source / destination (references only) for the next RegisterGameTextures.
        private static void Remember(PrismEffects p, RenderTexture src, RenderTexture dst)
        {
            Camera fps = RtFrame.FpsCam;
            if (fps == null || p.gameObject != fps.gameObject) return;
            _lastPrism = p; _lastSrc = src; _lastDst = dst;
        }

        private static void Copy(Texture src, RenderTexture dst)
        {
            if (src == null || dst == null) return;
            if (src.width != dst.width || src.height != dst.height || (src is RenderTexture r && r.format != dst.format))
            {
                if (!_copyWarned) { _copyWarned = true; RtModule.Log("[post] capture: Prism texture changed size / format since the arm (" + src.width + "x" + src.height + "): post.* textures of this capture stay as they were"); }
                return;
            }
            Graphics.CopyTexture(src, 0, 0, dst, 0, 0);
        }

        /// <summary>Called by RtCapture.CapNative.Arm right before RtDebugCaptureArm (addendum): makes the three capture textures
        /// from the last Prism frame of the FPS camera and registers them as game textures 1..3 (none: 1..3 = NULL). Never throws.</summary>
        internal static void RegisterGameTextures()
        {
            try
            {
                Unregister();
                _copyWarned = false;
                if (!_patchedCap) { RtModule.Log("[post] capture: the Prism hook is not installed yet (no raid frame with ray tracing): no post.* textures"); return; }
                RenderTexture s = _lastSrc, d = _lastDst;
                if (_lastPrism == null || s == null || d == null || !s.IsCreated() || !d.IsCreated())
                { RtModule.Log("[post] capture: no Prism frame of the game camera seen yet: no post.* textures"); return; }
                bool ok = RtFrame.Own(ref _capIn, ref _capInPtr, s.width, s.height, s.format, RenderTextureReadWrite.Linear, "SPT-Redstone capture Prism input")
                        & RtFrame.Own(ref _capOut, ref _capOutPtr, d.width, d.height, d.format, RenderTextureReadWrite.Linear, "SPT-Redstone capture Prism output");
                RenderTexture a = null;
                try { a = _lastPrism.AdaptationTexture; } catch (Exception) { }
                if (a != null) RtFrame.Own(ref _capAdapt, ref _capAdaptPtr, a.width, a.height, a.format, RenderTextureReadWrite.Linear, "SPT-Redstone capture Prism adaptation");
                if (!ok) { Unregister(); return; }
                SetGameTex(1, _capInPtr); SetGameTex(2, _capOutPtr); SetGameTex(3, _capAdapt != null ? _capAdaptPtr : IntPtr.Zero);
                // 4 = the game's own _ScopeMask (post.scope_mask): its pointer as is (like the motion vectors, code 0); the game keeps it
                Texture sm = null;
                try { sm = Shader.GetGlobalTexture("_ScopeMask"); } catch (Exception) { }
                SetGameTex(4, sm is RenderTexture smr && smr.IsCreated() ? smr.GetNativeTexturePtr() : IntPtr.Zero);
                _registered = true;
                RtModule.Log("[post] capture: Prism input " + s.width + "x" + s.height + " " + s.format + ", output " + d.format +
                             (a != null ? ", adaptation " + a.width + "x" + a.height + " " + a.format : ", no adaptation texture") +
                             (sm != null ? ", _ScopeMask " + sm.width + "x" + sm.height : ", no _ScopeMask") + " registered (post.*)");
            }
            catch (Exception e) { RtModule.Log("[post] capture: post.* textures not registered: " + e.GetType().Name + ": " + e.Message); try { Unregister(); } catch (Exception) { } }
        }

        private static void Unregister()
        {
            if (_registered || _capIn != null || _capOut != null || _capAdapt != null)
                for (int k = 1; k <= 4; k++) SetGameTex(k, IntPtr.Zero);   // the DLL forgets the pointers before the textures go
            _registered = false;
            RtFrame.Free(ref _capIn, ref _capInPtr); RtFrame.Free(ref _capOut, ref _capOutPtr); RtFrame.Free(ref _capAdapt, ref _capAdaptPtr);
        }

        private static void SetGameTex(int which, IntPtr p)
        {
            try { RtDebugCaptureGameTexture(which, p); } catch (Exception) { }   // an older DLL returns -4 for 1..3 (no post.*), or has no export
        }

        // ------------------------------------------------------------------ native timer + [stats]
        private static readonly byte[] _buf = new byte[PostTimesSize], _prev = new byte[PostTimesSize];
        private static bool _havePrev;
        internal const int PostTimesSize = 168, Stages = 12, OffSum = 24, OffCount = 120;

        private static void SetNative(bool on)
        {
            _nativeOn = on;
            if (_noNative || !RtHost.Loaded) return;
            try { RtDebugPostTimesNative(on ? 1 : 0, null); }
            catch (EntryPointNotFoundException) { _noNative = true; RtModule.Log("[post] this ToastRT.dll has no RtDebugPostTimes: post-chain timing off"); }
            catch (DllNotFoundException) { _noNative = true; }
            _havePrev = false;
        }

        /// <summary>[stats] fields (RtDiag.Stats addendum): post_timer=on|off|- post_frames post_dropped post_disjoint post_total_ms
        /// post_stages=fsr:..,tod:..,ubloom:..,prism:..,bflares:..,lut:..,sharpen:..,copy:..,other:.. (ms per timed frame of the
        /// window; "-" = no frame had that stage). Allocation-free except the line itself.</summary>
        internal static void AppendStats(StringBuilder sb)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            if (_noNative || !_nativeOn || !RtHost.Loaded)
            {
                sb.Append(" post_timer=").Append(_noNative ? "-" : "off");
                return;
            }
            int rc;
            try { BitConverter.GetBytes(PostTimesSize).CopyTo(_buf, 0); rc = RtDebugPostTimesNative(-1, _buf); }
            catch (Exception) { sb.Append(" post_timer=-"); return; }
            if (rc < 0) { sb.Append(" post_timer=-"); return; }
            if (!_havePrev) { Buffer.BlockCopy(_buf, 0, _prev, 0, PostTimesSize); _havePrev = true; sb.Append(" post_timer=on post_frames=0"); return; }
            uint frames = U(_buf, 8) - U(_prev, 8), dropped = U(_buf, 12) - U(_prev, 12), disjoint = U(_buf, 20) - U(_prev, 20);
            sb.Append(" post_timer=").Append(rc == 1 ? "on" : "off").Append(" post_frames=").Append(frames).Append(" post_dropped=").Append(dropped)
              .Append(" post_disjoint=").Append(disjoint);
            double total = -1, inside = 0;
            sb.Append(" post_total_ms=");
            if (frames > 0 && U(_buf, OffCount) != U(_prev, OffCount)) { total = (Dbl(_buf, OffSum) - Dbl(_prev, OffSum)) / frames; sb.Append(total.ToString("F3", inv)); }
            else sb.Append('-');
            sb.Append(" post_stages=");
            for (int i = 1; i < StageNames.Length; i++)
            {
                uint n = U(_buf, OffCount + 4 * i) - U(_prev, OffCount + 4 * i);
                sb.Append(i > 1 ? "," : "").Append(StageNames[i]).Append(':');
                if (n == 0 || frames == 0) { sb.Append('-'); continue; }
                double ms = (Dbl(_buf, OffSum + 8 * i) - Dbl(_prev, OffSum + 8 * i)) / frames;
                if (InsideTotal[i]) inside += ms;
                sb.Append(ms.ToString("F3", inv));
            }
            sb.Append(",other:").Append(total >= 0 ? Math.Max(0.0, total - inside).ToString("F3", inv) : "-");
            Buffer.BlockCopy(_buf, 0, _prev, 0, PostTimesSize);
        }

        private static uint U(byte[] b, int o) => BitConverter.ToUInt32(b, o);
        private static double Dbl(byte[] b, int o) => BitConverter.ToDouble(b, o);

        [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl, EntryPoint = "RtDebugPostTimes")]
        private static extern int RtDebugPostTimesNative(int enable, [In, Out] byte[] out168);
        [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl)]
        private static extern int RtDebugCaptureGameTexture(int which, IntPtr tex11);
    }
}
