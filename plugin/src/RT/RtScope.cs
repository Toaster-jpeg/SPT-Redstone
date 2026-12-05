// Ray tracing inside magnified scopes: view 1 of ToastRT.dll (feature "scope-view") for the game's optic camera.
//   Settings: "RT: 1. Ray tracing" > "Ray tracing in scopes" (Off / Sun shadows / Full), "Scope GI resolution" (fraction of the
//   optic size per side), "Scope GI bounces"; "RT: Test" > "Test: scope view off" (A/B without a restart).
//   Prewarm (main thread, from RtFrame.Prewarm at raid load / in the menu, and from Tick when a setting changes what view 1 needs):
//     RtViewSubmit(1, 0) with dyn.w = the GI scale, then RtViewPrewarm(1, w, h, flags) + RT_EVENT_VIEW_PREWARM (data 1). View 1 is
//     never created on the first aim. "Off" keeps a prepared view for the rest of the raid and releases it at the next raid's
//     prewarm (RtViewPrewarm(1, 0, 0, 0) + VIEW_PREWARM).
//   Tick (main thread, every frame from RtFrame.Tick): the optic camera from CameraManager.Instance.OpticCameraManager (no scene
//     search), RtScopeCamera attached once per optic camera (the game makes a new one per raid), the on / off decision (Decide),
//     the view-1 shared textures wrapped by generation, the owned RTs (made with the prewarm, not on the first aim).
//   Per frame while not aiming: one property chain and one P/Invoke (the shared generation); no allocation on a steady frame.
//   Any exception switches ray tracing in scopes off for the session (logged); the main view is never affected.
using System;
using BepInEx.Configuration;
using EFT.CameraControl;
using UnityEngine;

namespace ToastRT
{
    internal enum RtScopeMode { Off = 0, SunShadows = 1, Full = 2 }

    internal static class RtScope
    {
        internal const string STest = Redstone.Sections.Rt + "Test";
        internal static ConfigEntry<RtScopeMode> Mode;
        internal static ConfigEntry<float> GiScale;
        internal static ConfigEntry<int> Bounces;
        internal static ConfigEntry<bool> TestOff;

        internal const int DefaultSize = 1024;            // OpticCameraManager.OpticFinalResolution in this build
        private const int PrewarmSettleFrames = 4;
        internal const uint CtxMask = RtNative.FfSun | RtNative.FfGi;

        // ---- decision reasons (constant strings: no per-frame allocation)
        internal const string WhyFeature = "not available with this ToastRT.dll", WhyOff = "off (setting)", WhyTest = "off (Test: scope view off)",
                              WhyMain = "main view not drawing", WhyFailed = "off after an error", WhyNative = "native scope view off",
                              WhyPrepare = "preparing", WhyNotAiming = "not aiming", WhyNoSight = "no sight (warm-up frame)",
                              WhyThermal = "thermal scope", WhyPath = "optic camera not deferred HDR", WhyNothing = "sun and bounce light both off";

        internal static string WhyNot = WhyOff;
        internal static bool Drawing;                     // RtScopeCamera recorded and submitted its last frame
        internal static bool Failed;                      // a C# error: off for this session
        internal static OpticSight Sight;                 // this frame's sight (null = none)

        // prepared view 1 (only this is ever submitted)
        internal static int W, H;
        internal static float Scale;
        internal static uint Ctx;                         // SUN / GI bits the view was prepared with
        private static bool _pending;
        private static int _pendingFrame, _pendingGen;
        internal static int Gen;                          // wrapped generation (0 = nothing wrapped)
        private static bool _reset = true;

        // wrapped view-1 shared textures and owned RTs
        internal static Texture2D SunApplyTex, Gb0Ext, Gb1Ext;
        internal static bool ExtGb;
        internal static RenderTexture DepthRT, Gb0RT, Gb1RT, Gb2RT, ColorRT;
        internal static IntPtr DepthPtr, Gb0Ptr, Gb1Ptr, Gb2Ptr, ColorPtr;

        private static Camera _cam;
        private static RtScopeCamera _sc;
        private static ThermalVision _thermal;
        private static Camera _thermalCam;
        private static OpticSight _loggedSight;

        // stats (4 times per second from RtHost.PollStats)
        internal static RtViewStats Stats;
        internal static int ViewStatus;
        private static bool _statusLogged, _prewarmLogged;

        private static HarmonyLib.AccessTools.FieldRef<DistantShadow, RenderTexture> _maskFullOptic;   // made on first use (offline tests touch this type)
        private static bool _maskTried;

        private static int _order;
        private static ConfigDescription D(string text, AcceptableValueBase range = null) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = _order-- });

        // ------------------------------------------------------------------------------------------------ settings
        internal static void Bind(ConfigFile c)
        {
            _order = 880;
            Mode = c.Bind(RtConfig.S1, "Ray tracing in scopes", RtScopeMode.Full, D(
                "Ray-traced lighting inside magnified scopes: Off = the game's own lighting in the scope; Sun shadows = ray-traced sun " +
                "shadows only (small cost); Full = also bounce light and corner shading, so the picture in the lens matches the one " +
                "around it (about 1 ms while aiming). No cost while not aiming. Off frees its video memory at the next raid."));
            GiScale = c.Bind(RtConfig.S1, "Scope GI resolution", 0.25f, D(
                "Resolution of the bounce light inside scopes, as a share of the scope picture (0.25 = a quarter per side). Higher = " +
                "finer, costs more while aiming. Set by the Quality preset. A change prepares the scope again (a short hitch).",
                new AcceptableValueList<float>(0.25f, 0.375f, 0.5f, 0.75f, 1f)));
            Bounces = c.Bind(RtConfig.S1, "Scope GI bounces", 1, D(
                "How many times light bounces inside scopes (1 or 2). Set by the Quality preset.", new AcceptableValueRange<int>(1, 2)));
            TestOff = c.Bind(STest, "Test: scope view off", false, D(
                "For testing: the scope shows the game's own lighting while ray tracing stays prepared, to compare without a restart."));
        }

        internal static RtScopeMode ModeNow => Mode != null ? Mode.Value : RtScopeMode.Off;
        internal static float GiScaleNow => Mathf.Clamp(GiScale != null ? GiScale.Value : 0.25f, 0.1875f, 1f);
        internal static int BouncesNow => Mathf.Clamp(Bounces != null ? Bounces.Value : 1, 1, 2);

        // ------------------------------------------------------------------------------------------------ pure rules (offline tests)
        /// <summary>On / off for this frame: null = draw, else the reason. Order: what the player chose, then the main view, then the
        /// view's readiness, then the optic camera's state.</summary>
        internal static string Decide(bool feature, int mode, bool testOff, bool failed, bool nativeOk, bool mainDrawing, bool prepared,
                                      bool camActive, bool hasSight, bool thermal, bool deferredHdr, uint viewFlags)
        {
            if (!feature) return WhyFeature;
            if (mode <= 0) return WhyOff;
            if (failed) return WhyFailed;
            if (testOff) return WhyTest;
            if (!nativeOk) return WhyNative;
            if (!mainDrawing) return WhyMain;
            if (!prepared) return WhyPrepare;
            if (!camActive) return WhyNotAiming;
            if (!hasSight) return WhyNoSight;
            if (thermal) return WhyThermal;
            if (!deferredHdr) return WhyPath;
            if ((viewFlags & CtxMask) == 0) return WhyNothing;
            return null;
        }

        /// <summary>RT_FF_* of view 1: the main settings' sun / GI limited by the scope mode (Sun shadows = sun without GI), the
        /// denoiser switches, lamps (the main view's rows) and the indoor mask. Bits native masks for view 1 are never set.</summary>
        internal static uint ViewFlags(uint settings, int mode, bool lamps, bool indoor)
        {
            // RT_FF_CHECKERBOARD (native: the scope's checkerboard sun, lever L1) is not sent: it halves the sun trace but its
            // sun edges failed the image quality check, so the full sun is traced.
            uint f = settings & (RtNative.FfSun | RtNative.FfGi | RtNative.FfNoDenoiser | RtNative.FfNoSelfCheck);
            if (mode < 1) f &= ~(RtNative.FfSun | RtNative.FfGi);
            if (mode < 2) f &= ~RtNative.FfGi;
            if (lamps && (f & RtNative.FfGi) != 0) f |= RtNative.FfLights;
            if (indoor) f |= RtNative.FfIndoor;
            return f;
        }

        /// <summary>Denoiser history reset: no previous frame, off for at least 2 frames, another sight, a camera jump, re-wrapped
        /// shared textures, or a reset requested for the main view (RtFrame.RequestReset).</summary>
        internal static bool NeedReset(bool known, int framesOff, bool sightChanged, bool jumped, bool rewrapped, bool requested) =>
            !known || framesOff >= 2 || sightChanged || jumped || rewrapped || requested;

        /// <summary>View 1 must be prepared again: size or GI scale differ, or a context the frame needs was not prepared (so a
        /// denoiser context is never created on the first aim). Fewer contexts than prepared are submitted live.</summary>
        internal static bool NeedPrewarm(int w, int h, float scale, uint ctx, int pw, int ph, float pscale, uint pctx) =>
            w != pw || h != ph || ((ctx & RtNative.FfGi) != 0 && Mathf.Abs(scale - pscale) > 1e-4f) || (ctx & ~pctx & CtxMask) != 0;

        // ------------------------------------------------------------------------------------------------ module interface
        internal static void RequestReset() => _reset = true;
        internal static bool ConsumeReset() { bool r = _reset; _reset = false; return r; }

        /// <summary>From RtFrame.Prewarm (raid load, menu): prepare view 1 with the settings, or release it when Off.</summary>
        internal static void Prewarm()
        {
            try
            {
                if (!RtHost.NativeScopeView || Failed) return;
                if (ModeNow == RtScopeMode.Off) { Release("ray tracing in scopes is off"); return; }
                int size = OpticSize();
                uint ctx = WantFlags(false, false) & CtxMask;
                if (ctx == 0) return;
                if (W > 0 && ViewStatus < RtNative.StatusFatalFirst && !NeedPrewarm(size, size, GiScaleNow, ctx, W, H, Scale, Ctx)) { RtModule.Log("[scope] view already prepared for " + W + "x" + H + " (kept)"); return; }
                PrewarmNow(size, size, ctx);
            }
            catch (Exception e) { Fail("RtScope.Prewarm", e); }
        }

        internal static void Detach()
        {
            try { if (_sc != null) _sc.DetachAll(); } catch (Exception) { }
            Drawing = false;
        }

        internal static void Tick()
        {
            try { TickGuarded(); }
            catch (Exception e) { Fail("RtScope.Tick", e); }
        }

        private static void TickGuarded()
        {
            int mode = (int)ModeNow;
            bool feature = RtHost.NativeScopeView;
            if (!feature || mode == 0 || Failed) { Off(Decide(feature, mode, false, Failed, true, true, true, true, true, false, true, CtxMask)); return; }

            OpticCameraManager ocm = CameraManager.Exist ? CameraManager.Instance.OpticCameraManager : null;
            Camera cam = ocm != null ? ocm.Camera : null;
            if (cam != null && !ReferenceEquals(cam, _cam)) Attach(cam);

            uint want = WantFlags(false, false);
            uint ctx = want & CtxMask;
            bool hostOk = RtHost.Loaded && RtHost.Healthy && RtHost.Status == RtNative.StatusOk && RtFrame.W > 0;
            // a setting changed what view 1 needs (or the optic size changed): prepare again now, never on the first aim
            if (hostOk && ctx != 0 && ViewStatus < RtNative.StatusFatalFirst)
            {
                int size = cam != null && cam.targetTexture != null ? cam.targetTexture.width : W > 0 ? W : OpticSize();
                int sizeH = cam != null && cam.targetTexture != null ? cam.targetTexture.height : H > 0 ? H : size;
                if (!_pending && NeedPrewarm(size, sizeH, GiScaleNow, ctx, W, H, Scale, Ctx)) { Off(WhyPrepare); PrewarmNow(size, sizeH, ctx | (Ctx & CtxMask)); return; }
            }

            bool prepared = hostOk && W > 0 && ViewStatus < RtNative.StatusFatalFirst && Prepared();
            Sight = ocm != null ? ocm.CurrentOpticSight : null;
            bool active = cam != null && cam.isActiveAndEnabled;
            bool thermal = active && Thermal(cam);
            bool path = active && cam.allowHDR && cam.actualRenderingPath == RenderingPath.DeferredShading;
            string why = Decide(true, mode, TestOff != null && TestOff.Value, false, ViewStatus < RtNative.StatusFatalFirst, RtFrame.Drawing,
                                prepared, active, Sight != null, thermal, path, want);
            if (why != null) { Off(why); return; }
            if (!EnsureOptic()) { Off(WhyPrepare); return; }
            if (!ReferenceEquals(Sight, _loggedSight))
            {
                _loggedSight = Sight;
                RtModule.Log("[scope] on: sight " + Sight.gameObject.name + " fov " + cam.fieldOfView.ToString("0.###") + ", view " + W + "x" + H
                             + ", flags 0x" + want.ToString("x") + (W > 0 && (want & RtNative.FfGi) != 0 ? ", GI " + GiSize(W, Scale) + "x" + GiSize(H, Scale) : ", sun only"));
            }
            _sc.Ready = true;
            WhyNot = "";
        }

        private static void Off(string why)
        {
            if (_sc != null) _sc.Ready = false;
            if (Drawing) Detach();
            WhyNot = why ?? WhyOff;
        }

        private static void Attach(Camera cam)
        {
            if (_sc != null) { try { _sc.DetachAll(); } catch (Exception) { } }
            _cam = cam;
            _sc = cam.GetComponent<RtScopeCamera>() ?? cam.gameObject.AddComponent<RtScopeCamera>();
            _sc.Cam = cam;
            _thermal = null; _thermalCam = null; _loggedSight = null;
            _reset = true;
            RtModule.Log("[scope] optic camera '" + cam.name + "' found (target " + (cam.targetTexture != null ? cam.targetTexture.width + "x" + cam.targetTexture.height : "none") + "): ray tracing in scopes attached");
        }

        private static bool Thermal(Camera cam)
        {
            if (!ReferenceEquals(cam, _thermalCam)) { _thermalCam = cam; _thermal = cam.GetComponent<ThermalVision>(); }
            return ThermalOn(_thermal);
        }

        /// <summary>A camera's thermal view is on only when its ThermalVision component is active and enabled AND On. The game turns
        /// the optic camera's component off for a normal scope (OpticComponentUpdater: thermalVision.enabled = the scope's flag, On
        /// written only while enabled), so after a thermal scope, or by default, a normal scope keeps a disabled component with
        /// On == true (1.5.2 fix: regular scopes were taken for thermal ones). Used for the optic and the FPS camera.</summary>
        internal static bool ThermalOn(ThermalVision tv) => tv != null && ThermalOnPure(tv.isActiveAndEnabled, tv.On);

        /// <summary>Pure (offline test): see ThermalOn(ThermalVision).</summary>
        internal static bool ThermalOnPure(bool activeAndEnabled, bool on) => activeAndEnabled && on;

        /// <summary>RT_FF_* this frame wants (lamps / indoor known only per frame: false when called for the prepared contexts).</summary>
        internal static uint WantFlags(bool lamps, bool indoor) => ViewFlags(RtConfig.FrameFlags(), (int)ModeNow, lamps, indoor);

        private static int OpticSize()
        {
            try { if (CameraManager.Exist) { int r = CameraManager.Instance.OpticCameraManager.OpticRenderResolution; if (r >= 64 && r <= 8192) return r; } }
            catch (Exception) { }
            return DefaultSize;
        }

        internal static int GiSize(int w, float scale) => Mathf.Max(1, Mathf.RoundToInt(w * scale));

        // ------------------------------------------------------------------------------------------------ prewarm / release
        private static RtFrameParams _pp;

        private static void PrewarmNow(int w, int h, uint ctx)
        {
            float scale = GiScaleNow;
            uint flags = WantFlags(false, false);
            flags = (flags & ~CtxMask) | (ctx & CtxMask);
            // contract: the GI scale of the newest RtViewSubmit(1, ...) is used by the prewarm (any slot)
            _pp = default(RtFrameParams);
            _pp.structSize = RtNative.FrameParamsSize;
            _pp.flags = flags;
            _pp.width = (uint)w; _pp.height = (uint)h;
            _pp.gpu.dyn.w = scale;
            int rs = RtNative.RtViewSubmit(RtNative.ViewScope, 0, ref _pp);
            int rc = RtNative.RtViewPrewarm(RtNative.ViewScope, w, h, flags);
            if (rc >= RtNative.StatusFatalFirst) { RtModule.Log("[scope] RtViewPrewarm " + w + "x" + h + " returned " + rc + ": ray tracing in scopes off"); ViewStatus = rc; return; }
            RtNative.RtViewGetSharedTexture(RtNative.ViewScope, RtNative.SharedSunApply, out _pendingGen);
            RtHost.Issue(RtNative.EventViewPrewarm, (IntPtr)RtNative.ViewScope);
            W = w; H = h; Scale = scale; Ctx = ctx & CtxMask;
            _pending = true; _pendingFrame = Time.frameCount; _reset = true; _prewarmLogged = false; _statusLogged = false; ViewStatus = 0;
            RtModule.Log("[scope] VIEW_PREWARM " + w + "x" + h + ", GI scale " + scale.ToString("0.###") + " (" + GiSize(w, scale) + "x" + GiSize(h, scale)
                         + "), flags 0x" + flags.ToString("x") + (rs != 0 ? ", params submit returned " + rs : "") + " (frame " + Time.frameCount + ")");
        }

        private static void Release(string why)
        {
            if (W <= 0 && Gen == 0) return;
            Detach();
            RtNative.RtViewPrewarm(RtNative.ViewScope, 0, 0, 0);
            RtHost.Issue(RtNative.EventViewPrewarm, (IntPtr)RtNative.ViewScope);
            W = H = 0; Scale = 0f; Ctx = 0; Gen = 0; _pending = false;
            FreeOwned();
            RtModule.Log("[scope] view released: " + why);
        }

        /// <summary>The prepared view is usable: the prewarm settled and the view-1 shared set is wrapped at its generation.</summary>
        private static bool Prepared()
        {
            IntPtr pSun = RtNative.RtViewGetSharedTexture(RtNative.ViewScope, RtNative.SharedSunApply, out int gen);
            if (_pending)
            {
                if (gen == _pendingGen && Time.frameCount - _pendingFrame < PrewarmSettleFrames) return false;
                _pending = false;
            }
            if (pSun == IntPtr.Zero || gen <= 0) return false;
            if (gen != Gen && !Wrap(gen, pSun)) return false;
            return SunApplyTex != null && DepthRT != null;
        }

        private static bool Wrap(int gen, IntPtr pSun)
        {
            int w = W, h = H;
            SunApplyTex = RtFrame.WrapExt(SunApplyTex, pSun, w, h, true, "SPT-Redstone RT scope SunApply");
            IntPtr p0 = RtFrame.ExtGb ? RtNative.RtViewGetSharedTexture(RtNative.ViewScope, RtNative.SharedGBuffer0, out _) : IntPtr.Zero;
            IntPtr p1 = RtFrame.ExtGb ? RtNative.RtViewGetSharedTexture(RtNative.ViewScope, RtNative.SharedGBuffer1, out _) : IntPtr.Zero;
            if (p0 != IntPtr.Zero && p1 != IntPtr.Zero)   // the main view's CopyTexture check holds for the same formats
            {
                Gb0Ext = RtFrame.WrapExt(Gb0Ext, p0, w, h, false, "SPT-Redstone RT scope GBuffer0");
                Gb1Ext = RtFrame.WrapExt(Gb1Ext, p1, w, h, false, "SPT-Redstone RT scope GBuffer1");
                ExtGb = true;
            }
            else ExtGb = false;
            bool ok = RtFrame.Own(ref DepthRT, ref DepthPtr, w, h, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear, "SPT-Redstone RT scope Depth")
                    & RtFrame.Own(ref Gb2RT, ref Gb2Ptr, w, h, RenderTextureFormat.ARGB2101010, RenderTextureReadWrite.Linear, "SPT-Redstone RT scope GBuffer2")
                    & RtFrame.Own(ref ColorRT, ref ColorPtr, w, h, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear, "SPT-Redstone RT scope Colour");
            if (ExtGb) { RtFrame.Free(ref Gb0RT, ref Gb0Ptr); RtFrame.Free(ref Gb1RT, ref Gb1Ptr); }
            else ok &= RtFrame.Own(ref Gb0RT, ref Gb0Ptr, w, h, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB, "SPT-Redstone RT scope GBuffer0")
                     & RtFrame.Own(ref Gb1RT, ref Gb1Ptr, w, h, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB, "SPT-Redstone RT scope GBuffer1");
            RtLamps.EnsureScopeIndoorRT(w, h);
            if (!ok) { RtModule.Log("[scope] could not make the scope's copy textures " + w + "x" + h); return false; }
            Gen = gen;
            _reset = true;
            if (_sc != null) _sc.Rewrapped = true;
            if (!_prewarmLogged)
            {
                _prewarmLogged = true;
                PollStats();
                RtModule.Log("[scope] view prewarmed " + w + "x" + h + ", GI " + (Stats.giWidth > 0 ? Stats.giWidth + "x" + Stats.giHeight : GiSize(w, Scale) + "x" + GiSize(h, Scale))
                             + ", RR " + Stats.rrMB.ToString("0.0") + " MB, textures " + Stats.texturesMB.ToString("0.0") + " MB (generation " + gen + ", G-buffer 0/1 "
                             + (ExtGb ? "copied straight into the shared textures" : "via owned RTs") + ")");
            }
            return true;
        }

        private static void FreeOwned()
        {
            RtFrame.Free(ref DepthRT, ref DepthPtr); RtFrame.Free(ref Gb2RT, ref Gb2Ptr); RtFrame.Free(ref ColorRT, ref ColorPtr);
            RtFrame.Free(ref Gb0RT, ref Gb0Ptr); RtFrame.Free(ref Gb1RT, ref Gb1Ptr);
            if (SunApplyTex != null) { UnityEngine.Object.Destroy(SunApplyTex); SunApplyTex = null; }
            if (Gb0Ext != null) { UnityEngine.Object.Destroy(Gb0Ext); Gb0Ext = null; }
            if (Gb1Ext != null) { UnityEngine.Object.Destroy(Gb1Ext); Gb1Ext = null; }
            RtLamps.FreeScopeIndoor();
        }

        private static bool EnsureOptic() => _sc != null && SunApplyTex != null && DepthRT != null && ColorRT != null && Gb2RT != null;

        /// <summary>EFT's distant-shadow mask of the optic camera (DistantShadow._shadowMaskFullOptic) when it has the view's size.</summary>
        internal static RenderTexture FarShadowMaskOptic()
        {
            DistantShadow ds = RtFrame.FarShadowSource;
            if (ds == null || !ds.PreComputeMask) return null;
            if (!_maskTried)
            {
                _maskTried = true;
                try { _maskFullOptic = HarmonyLib.AccessTools.FieldRefAccess<DistantShadow, RenderTexture>("_shadowMaskFullOptic"); }
                catch (Exception e) { RtModule.Log("[scope] DistantShadow._shadowMaskFullOptic not found: the optic distant-shadow mask keeps the game's own (" + e.Message + ")"); }
            }
            if (_maskFullOptic == null) return null;
            return RtFrame.MaskAtSize(_maskFullOptic(ds), W, H);
        }

        // ------------------------------------------------------------------------------------------------ stats / faults
        /// <summary>4 times per second (RtHost.PollStats): view-1 stats for the overlay and its status (>= 10 = view 1 off).</summary>
        internal static void PollStats()
        {
            if (!RtHost.NativeScopeView || W <= 0) return;
            try
            {
                if (Stats.gpuMs == null) { Stats.gpuMs = new float[16]; Stats.gpuMsAvg = new float[16]; }
                Stats.structSize = 168;
                int rc = RtNative.RtViewGetStats(RtNative.ViewScope, ref Stats);
                if (rc == 0) ViewStatus = Stats.status;
                if (ViewStatus >= RtNative.StatusFatalFirst && !_statusLogged)
                {
                    _statusLogged = true;
                    RtModule.Log("[scope] the native scope view is off (status " + ViewStatus + "); the main view is not affected");
                    Detach();
                }
            }
            catch (Exception e) { Fail("RtScope.PollStats", e); }
        }

        internal static void Fail(string where, Exception e)
        {
            if (!Failed) RtModule.Log("[scope] ray tracing in scopes off for this session after an error in " + where + " (the main view is not affected): " + e);
            Failed = true;
            WhyNot = WhyFailed;
            Detach();
        }

        /// <summary>The overlay's scope line (RtOverlayInfo), at the overlay's cadence.</summary>
        internal static string OverlayLine()
        {
            if (!RtHost.NativeScopeView) return null;
            var sb = new System.Text.StringBuilder(160);
            sb.Append("     scope: ").Append(Drawing ? "on" : WhyNot.Length > 0 ? WhyNot : "on").Append(" · ").Append(ModeNow.ToString());
            if (W > 0)
            {
                sb.Append(" · ").Append(W).Append('x').Append(H);
                if (Stats.giWidth > 0) sb.Append(" GI ").Append(Stats.giWidth).Append('x').Append(Stats.giHeight);
                float[] last = Stats.gpuMs, avg = Stats.gpuMsAvg;
                if (last != null && avg != null && last.Length > 7)
                    sb.Append(" · GPU ").Append(last[7] < 0f ? "-" : last[7].ToString("F2")).Append('/').Append(avg[7] < 0f ? "-" : avg[7].ToString("F2")).Append(" ms");
                sb.Append(" · RR ").Append(Stats.rrMB.ToString("F0")).Append(" · textures ").Append(Stats.texturesMB.ToString("F0")).Append(" MB");
                if (ViewStatus != 0) sb.Append(" · status ").Append(ViewStatus);
            }
            return sb.Append('\n').ToString();
        }
    }
}
