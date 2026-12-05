// Per-frame orchestration on the main thread (Update). Finds the game's "FPS Camera"
// (never a scope or stereo camera) and puts RtCamera on it; decides each frame whether RT is drawn (module up, A/B on,
// native healthy and OK, scene ready, deferred HDR); keeps the frame resources in step with the render size and the (ctx)
// frame flags through RtPrewarm + the PREWARM event; wraps the native shared textures (CreateExternalTexture, re-wrapped
// when RtGetSharedGeneration changes); owns the Unity-side RTs (depth RFloat, GBuffer2 copy, colour, G-buffer fallbacks);
// finds the sun light (TOD_Sky / TODSkyProvider LightObject) and EFT's distant-shadow mask; makes the MULTIPLY material.
// 1.4: the sun comes only from the game's own registries (no scene search; intensity 0 is final), the cloud cookie
// (RtClouds) is fed once the main view is ready (the frame extension block is sent by RtCamera next to RtSubmitFrame), the
// game's render size event (Redstone.Fsr.RenderScale) prepares a new size at once, RT_FF_STENCIL is prepared with the (ctx)
// bits (PrepMask; RT_SHARED_STENCIL wrapped by EnsureStencilWrap), and RtSunSteps (end of this file) watches the sun's steps.
//
// Use-after-free rule: the shared textures are re-created by native only inside FrameEnsureSize (PREWARM, or FRAME_BEGIN when
// the submitted size / (ctx) flags differ from the prewarmed ones). C# therefore never submits a size or (ctx) flag set that
// was not prewarmed: on any change Tick pauses RT (no command buffer records anything that frame), issues PREWARM from Update
// (ordered after every earlier frame's render work on the render thread), and resumes when the generation changed, or after
// PrewarmSettleFrames frames when it did not (nothing was re-created).
// Zero GC allocations per frame on the steady path (cached camera, light, textures, pointers; constant reason strings).
using System;
using System.Runtime.InteropServices;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtFrame
    {
        internal const uint CtxMask = RtNative.FfSun | RtNative.FfGi | RtNative.FfCheckerboard | RtNative.FfRrDebug | RtNative.FfRrValidation | RtNative.FfRefl;
        // SUN / GI only switch the denoiser contexts on and off natively (kept, never destroyed, no frame resources
        // re-created), so such a change is submitted at once, without a pause or PREWARM.
        internal const uint LiveCtxMask = RtNative.FfSun | RtNative.FfGi;
        // 1.4 (hands mask): RT_FF_STENCIL is prepared like a (ctx) bit (RT_SHARED_STENCIL exists only after a PREWARM with it), so
        // Ctx holds it too; RtPack.Flags passes it through from the per-frame settings (RtCamera sets it only on frames it wrote 12).
        internal const uint PrepMask = CtxMask | RtNative.FfStencil | RtNative.FfSkinMotion | RtSunPbr.FfSunMask;   // 1.4: + RT_FF_SKIN_MOTION (textures made at PREWARM); 1.5: + RT_FF_SUN_MASK
        /// The main view's RT_FF_* wish: the settings plus the stencil mask (not in RtConfig.FrameFlags: view 1 has no texture 12).
        internal static uint MainFlags() => RtConfig.FrameFlags() | RtStencilMask.PrewarmFlag() | RtSunPbr.PrewarmFlag();   // 1.5: + the sun mask texture
        private const int PrewarmSettleFrames = 4;   // the main thread runs at most about 2 frames ahead of the render thread
        // 1.4: RtPrewarm bit 30 = "staged": a size change in a raid is built by native over several render events
        // (one RR context or ~4 ms of textures each) while ray tracing pauses (the game's lighting shows), instead of one ~180 ms
        // render event (measured in a Customs raid, FSR Native AA -> Quality). The host repeats the PREWARM event every frame until the
        // shared generation changes (native bumps it once the new set is complete; a size change always does). A DLL without the
        // bit builds at once and the generation changes after the first event. Only for size changes (anything else: at once).
        internal const uint PrewarmStagedBit = 0x40000000u;
        internal const int StagedMaxFrames = 120;    // safety: then the next FRAME_BEGIN finishes what is left at once (as before)

        internal static bool Drawing;                // RtCamera recorded and submitted the last frame
        internal static string WhyNot = "idle";      // constant strings only (no per-frame allocation)

        internal static Camera Cam;                  // the FPS camera
        private static RtCamera _rc;
        internal static Camera FpsCam => _rc != null ? _rc.Cam : null;   // for RtDiag's camera dump
        internal static Light Sun;                   // TOD_Sky.LightObject (sun by day, moon by night)
        internal static string SunFrom = "";         // which source gave Sun (constant strings)
        internal static float SentSunW = -1f;        // diagnostics: sunColor.w of the last submitted frame (-1 = none yet)
        internal static int SentFrame = -1;          // diagnostics: Time.frameCount of that frame
        internal static RenderTexture FarShadowMask; // DistantShadow._shadowMaskFull at the render size, or null
        // the main view's last submitted frame (RtLamps.Submit right after RtSubmitFrame): the scope view reads that slot's lamp rows
        internal static int LastSubmittedSlot, LastLampCount;
        internal static DistantShadow FarShadowSource => _farShadowSrc;   // found by LocateFarShadowMask (RtScope reads its optic mask)

        // what the native frame resources are prepared for (RtPrewarm); only this is ever submitted
        internal static int W, H;
        internal static uint Ctx = uint.MaxValue;
        internal static int DnPermille = -1;         // 1.4: the denoiser scale (thousandths, 0 = full) given with the last RtPrewarm
        private static bool _prewarmPending;
        private static bool _prewarmStaged;          // the pending PREWARM is staged (repeat the event until the generation changes)
        private static int _stagedEvents;            // PREWARM events issued for it
        private static int _waitW, _waitH;           // the pending render size first seen while waiting (RtRenderSize.Pending)
        private static int _prewarmFrame, _prewarmGen;
        private static int _sizeWait;                // frames waited for the game's pending SSAA size (RtRenderSize.Step)

        // native shared set (wrapped) and our own RTs
        internal static int Gen;
        internal static Texture2D SunApplyTex, Gb0Ext, Gb1Ext;
        internal static Texture2D ShaftsTex;         // RT_SHARED_SHAFTS (W/2 x H/2 RGBAHalf) wrapped; null = light shafts off (RtShafts)
        internal static Texture2D ShaftsGameTex;     // RT_SHARED_SHAFTS_GAME (same size; shafts-merge); null = no merge path
        internal static bool ExtGb;                  // GBuffer0/1: CopyTexture straight into the shared textures (else owned RT + native copy)
        private static bool _extGbTested, _extGbOk;
        internal static RenderTexture DepthRT, Gb0RT, Gb1RT, Gb2RT, ColorRT;
        internal static IntPtr DepthPtr, Gb0Ptr, Gb1Ptr, Gb2Ptr, ColorPtr;

        internal static Material MulMat;             // UI/Default: SrcAlpha/OneMinusSrcAlpha (premultiplied variant equivalent with rgb 0)
        private static bool _mulTried;

        private static bool _reset = true, _wasOff = true;
        private static float _nextCamFind, _nextFarShadowFind;
        private static readonly SearchGate FarShadowGate = new SearchGate(2, 5f);
        private static DistantShadow _farShadowSrc;
        private static readonly HarmonyLib.AccessTools.FieldRef<DistantShadow, RenderTexture> ShadowMaskFull =
            HarmonyLib.AccessTools.FieldRefAccess<DistantShadow, RenderTexture>("_shadowMaskFull");

        // ------------------------------------------------------------------------------------------------ module interface
        /// <summary>Called by RtModule.Update: find/attach RtCamera, apply AbActive, detach when unhealthy.</summary>
        internal static void Tick()
        {
            if (!_resizeHooked) HookResize();   // 1.4: the game's render size event
            try { TickGuarded(); }
            catch (Exception e) { Detach(); RtModule.Fault("RtFrame.Tick", e); }
            RtScope.Tick();   // the scope view (optic camera): after the main view's decision for this frame; never throws
        }

        /// <summary>Called by RtScene at raid load with the expected render size (frame resources and Ray Regeneration contexts
        /// are created behind the loading screen).</summary>
        internal static void Prewarm(int w, int h)
        {
            try
            {
                if (!RtHost.Loaded || !RtHost.Healthy || w <= 0 || h <= 0) return;
                RtScope.Prewarm();   // view 1 with the main prewarm (raid load / menu): created here, never on the first aim; released when Off
                uint flags = MainFlags();
                bool sameDn = RtDenoiserRes.Permille(RtDenoiserRes.Scale()) == DnPermille;   // 1.4
                if (w == W && h == H && (flags & PrepMask) == Ctx && sameDn) { RtModule.Log("[frame] already prepared for " + w + "x" + h + " (menu prewarm kept)"); return; }   // 1.4 (+ sameDn)
                if (w == W && h == H && !sameDn) { PrewarmNow(w, h, flags); return; }   // 1.4: the denoiser scale changed since: prepare it behind the loading screen
                if (w == W && h == H && LiveSwitch(flags & PrepMask)) return;
                PrewarmNow(w, h, flags);
            }
            catch (Exception e) { RtModule.Fault("RtFrame.Prewarm", e); }
        }

        /// <summary>Right after INIT, in the menu: prepare the frame resources and the denoiser at the render size of the last
        /// raid, while video memory is still empty. Created at raid load on a nearly full card, the denoiser's memory can land in
        /// shared system memory and run many times slower for minutes.</summary>
        internal static void MenuPrewarm()
        {
            try
            {
                if (W > 0 || RtConfig.LastRenderSize == null) return;
                string s = RtConfig.LastRenderSize.Value ?? "";
                int x = s.IndexOf('x'), w = 0, h = 0;
                if (x <= 0 || !int.TryParse(s.Substring(0, x), out w) || !int.TryParse(s.Substring(x + 1), out h) || w < 320 || h < 200 || w > 8192 || h > 8192)
                {
                    RtModule.Log("[frame] no menu prewarm: no render size remembered yet (the first raid prepares the denoiser on the loading screen)");
                    return;
                }
                RtModule.Log("[frame] menu prewarm at the remembered render size " + w + "x" + h);
                RtLamps.PrewarmIndoorRT(w, h);   // 1.4: the indoor target's native pointer (a render-thread sync) here, not in a raid frame
                Prewarm(w, h);
            }
            catch (Exception e) { RtModule.Log("[frame] menu prewarm failed: " + e.Message); }
        }

        /// <summary>1.4: the raid-load PREWARM (RtScene hand-over) at the size the raid will render at. While the raid
        /// loads, the FPS camera has not drawn yet, so the game's SSAA ratio (Native AA 0.995, FSR modes) is still pending in
        /// SSAAImpl (applied in its OnPostRender after the first frame): the camera's pixel size is then the screen size. Before this,
        /// it prewarmed 3440x1440 from it and re-created everything at 3423x1433 one frame later (RR context A twice in the loading
        /// screen). The size comes from RtRenderSize.Expected; the frame's own check (TickGuarded) still decides if it differs.</summary>
        internal static void LoadPrewarm(Camera cam)
        {
            if (cam == null) return;
            int cw = cam.pixelWidth, ch = cam.pixelHeight;
            string why = RtRenderSize.Expected(cam, out int w, out int h);
            if (w != cw || h != ch)
                RtModule.Log("[frame] raid-load prewarm at the size the raid will render at: " + w + "x" + h + " (camera " + cw + "x" + ch + " now; " + why + ")");
            Prewarm(w, h);
        }

        /// <summary>Off path: command buffers removed (camera and sun light), the game's ambient restored.</summary>
        internal static void Detach()
        {
            try { if (_rc != null) _rc.DetachAll(); } catch (Exception) { }
            try { RtAmbient.Release(); } catch (Exception) { }
            try { RtReflections.Reset(); } catch (Exception) { }   // the game's SSR back, the next raid's cube found again
            try { RtSsao.Restore("ray tracing off"); } catch (Exception) { }   // 1.5.3: the game's SSAO back
            try { RtShafts.Reset(); } catch (Exception) { }        // every game volumetric draw is the game's again
            try { RtScope.Detach(); } catch (Exception) { }        // the scope's buffers off, its ambient zeroing undone
            Drawing = false;
            _wasOff = true;
        }

        internal static void RequestReset() { _reset = true; RtScope.RequestReset(); }

        // ------------------------------------------------------------------------------------------------ internals
        internal static bool ConsumeReset() { bool r = _reset; _reset = false; return r; }

        private static void TickGuarded()
        {
            string why = NotWanted();
            if (why != null) { Off(why); return; }
            Camera cam = FindCam();
            if (cam == null) { Off("no FPS camera"); return; }
            if (!cam.isActiveAndEnabled || cam.pixelWidth <= 0 || cam.pixelHeight <= 0) { Off("camera off"); return; }   // with Fika the camera is off while the raid loads
            if (!cam.allowHDR || cam.actualRenderingPath != RenderingPath.DeferredShading) { RtNotices.NotDeferred(); Off(RtNotices.WhyNotDeferred); return; }
            string camPause = RtNotices.CameraPause(cam); if (camPause != null) { Off(camPause); return; }   // supersampling, thermal vision; also tracks the HBAO state
            if (_wasOff) { _wasOff = false; _reset = true; }   // A/B back on, raid start, after a fault-free pause
            EnsureComponent(cam);

            Sun = RtCalibMaps.Current.NoSun ? null : FindSun();   // no sun in the hideout rows
            if (Sun == null && RtCalibMaps.Current.NoSun) SunFrom = "none (hideout calibration row)";
            int w = cam.pixelWidth, h = cam.pixelHeight;
            // The game's SSAA ratio is applied only after the camera's first frame (SSAAImpl.OnPostRender), so
            // the first raid frame shows the screen size (3440x1440) for one frame. An earlier build prewarmed that size here and the real one a
            // frame later (RR context A twice in the loading screen); now a pending size that is the prepared one is waited for.
            if (w != W || h != H)
            {
                string pend = RtRenderSize.Expected(cam, out int ew, out int eh);
                RtRenderSize.Pending(w, h, _sizeWait, _waitW, _waitH, ref ew, ref eh);   // a pending size seen once stays the target
                int step = RtRenderSize.Step(w, h, ew, eh, W, H, _sizeWait);
                if (step != RtRenderSize.Camera)
                {
                    if (_sizeWait == 0) { _waitW = ew; _waitH = eh; }
                    if (_sizeWait++ == 0)
                        RtModule.Log(step == RtRenderSize.Wait
                            ? "[frame] already prepared for " + W + "x" + H + " (menu prewarm kept): the camera draws " + w + "x" + h + " until the game's pending size applies; " + pend + " -> " + ew + "x" + eh + "; no PREWARM"
                            : "[frame] the camera draws " + w + "x" + h + " until the game's pending size applies; " + pend + " -> " + ew + "x" + eh + " (prepared " + W + "x" + H + "): PREWARM at that size");
                    if (step == RtRenderSize.PrewarmPending) PrewarmNow(ew, eh, MainFlags(), true);   // staged
                    Pause("waiting for the game's render size");
                    return;
                }
                if (_sizeWait > 0) RtModule.Log("[frame] the game's pending render size " + ew + "x" + eh + " did not arrive in " + _sizeWait + " frames: the camera's " + w + "x" + h + " decides");
            }
            else if (_sizeWait > 0)
                RtModule.Log("[frame] the game's pending render size arrived after " + _sizeWait + " frame(s): the camera draws " + w + "x" + h + ", prepared " + W + "x" + H);
            _sizeWait = 0; _waitW = _waitH = 0;
            uint ctx = MainFlags() & PrepMask;
            if (w == W && h == H && ctx != Ctx && LiveSwitch(ctx)) ctx = Ctx;   // sun / GI on-off: no pause, no PREWARM
            if (w != W || h != H || ctx != Ctx || RtDenoiserRes.Permille(RtDenoiserRes.Scale()) != DnPermille)   // 1.4: + denoiser scale
            {
                Pause("preparing the frame resources");
                PrewarmNow(w, h, MainFlags(), w != W || h != H);   // a size change is staged
                return;
            }
            int gen = RtNative.RtGetSharedGeneration();
            if (_prewarmPending)
            {
                int age = Time.frameCount - _prewarmFrame;
                if (gen == _prewarmGen && _prewarmStaged && age < StagedMaxFrames)
                {
                    RtHost.Issue(RtNative.EventPrewarm, IntPtr.Zero);   // native does the next part in this frame's render events
                    _stagedEvents++;
                    Pause("preparing the frame resources");
                    return;
                }
                if (gen == _prewarmGen && age < PrewarmSettleFrames) { Pause("preparing the frame resources"); return; }
                if (_prewarmStaged)
                    RtModule.Log("[frame] staged PREWARM " + W + "x" + H + (gen != _prewarmGen ? " ready" : " NOT ready (the frame finishes it at once)") + " after "
                                 + age + " frames (" + (_stagedEvents + 1) + " PREWARM events, generation " + _prewarmGen + " -> " + gen + "); ray tracing draws again");
                _prewarmPending = false;
                _prewarmStaged = false;
            }
            if (gen <= 0) { Pause("waiting for the frame resources"); return; }
            if (gen != Gen && !Wrap(gen, w, h)) { Pause("shared textures missing"); return; }
            if (!EnsureOwned(w, h)) { Pause("could not make the copy textures"); return; }
            EnsureMulMat();
            FarShadowMask = LocateFarShadowMask(w, h);
            EnsureStencilWrap(w, h);                   // 1.4 (hands mask): RT_SHARED_STENCIL when prepared with it
            RtSunPbr.EnsureWrap(w, h);                 // 1.5: RT_SHARED_SUN_MASK when prepared with it
            _rc.Ready = true;
            WhyNot = "";
            // 1.5.3: the game's SSAO off while RT GI + AO draws (Replace game SSAO). Here, after every Pause above: ray tracing that
            // has not drawn yet (raid start, waiting for the render size or resources) never leaves the picture without the game's
            // SSAO; a short pause mid-raid (a size or preset change) leaves the state as it is (no HBAO on / off for a few frames).
            RtSsao.Tick(cam, (MainFlags() & RtNative.FfGi) != 0);
            RtClouds.Frame(Sun);                       // 1.4: the sun's cloud cookie -> RT_SHARED_CLOUD + the gCloud rows
            RtReflRough.Frame();                     // 1.5: RT_EXT_REFL_* bits + the TOD fog words
            // (RtFrameExt.Submit: RtCamera.PreRender, right after RtSubmitFrame of the same slot)
        }

        private static string NotWanted()
        {
            if (!RtModule.Up) return "module off";
            if (!RtModule.AbActive) return "compare key: game lighting";
            if (!RtHost.Loaded || !RtHost.Healthy) return "off";
            if (RtHost.Status == RtNative.StatusNotInit) return "starting";
            if (RtHost.Status == RtNative.StatusSceneFailed) return "no scene this raid";
            if (RtHost.Status != RtNative.StatusOk) return "native not ready";
            if (RtHideout.InHideout && (RtHideout.Failed || !RtHideout.Shown)) return RtHideout.Failed ? "hideout: off after an error" : "hideout in the background (menu)";   // hideout
            if (RtScene.State == RtNative.SceneFailed) return "no scene this raid";
            if (RtScene.State != RtNative.SceneReady) return "waiting for the scene";
            return null;
        }

        private static void Off(string why)
        {
            if (!_wasOff || Drawing) Detach();
            _wasOff = true;
            if (_rc != null) _rc.Ready = false;
            WhyNot = why;
            RtClouds.Pause();
        }

        private static void Pause(string why)
        {
            if (_rc != null) _rc.Ready = false;   // RtCamera records nothing and removes its camera buffers this frame
            WhyNot = why;
            RtClouds.Pause();
        }

        /// Only SUN / GI differ from the prepared (ctx) bits: take them as they are (the native side keeps / re-uses / creates the
        /// contexts on the next FRAME_BEGIN and re-creates no shared texture). No RESET: the native side resets only the
        /// re-enabled context.
        private static bool LiveSwitch(uint ctx)
        {
            if (Ctx == uint.MaxValue || ((ctx ^ Ctx) & ~LiveCtxMask) != 0) return false;
            RtModule.Log("[frame] sun/GI switched live: (ctx) 0x" + Ctx.ToString("x") + " -> 0x" + ctx.ToString("x") + " (denoiser contexts kept, no PREWARM)");
            Ctx = ctx;
            return true;
        }

        private static void PrewarmNow(int w, int h, uint flags, bool staged = false)
        {
            int dn = RtDenoiserRes.Permille(RtDenoiserRes.Scale());   // 1.4: the scale the frames will send (dyn.w)
            int rc = RtNative.RtPrewarm(w, h, flags | RtDenoiserRes.PrewarmBitsOf(dn) | (staged ? PrewarmStagedBit : 0u));   // 1.4 (was: flags); + bit 30 (staged)
            if (rc >= RtNative.StatusFatalFirst) { RtModule.Log("[frame] RtPrewarm " + w + "x" + h + " returned " + rc); return; }
            _prewarmGen = RtNative.RtGetSharedGeneration();
            RtHost.Issue(RtNative.EventPrewarm, IntPtr.Zero);
            W = w; H = h; Ctx = flags & PrepMask;
            DnPermille = dn;   // 1.4
            try { string v = w + "x" + h; if (RtConfig.LastRenderSize != null && RtConfig.LastRenderSize.Value != v) RtConfig.LastRenderSize.Value = v; } catch (Exception) { }
            _prewarmPending = true;
            _prewarmStaged = staged;
            _stagedEvents = 0;
            _prewarmFrame = Time.frameCount;
            _reset = true;
            // the prepared bits too: RT_FF_LIGHTS / DYNAMIC / INDOOR (0x200 / 0x400 / 0x800) are per-frame content bits (lamp rows,
            // dynamic objects, indoor texture) that exist only in a raid; native (kCtxFlags) and PrepMask ignore them for resources
            RtModule.Log("[frame] PREWARM " + w + "x" + h + " flags 0x" + flags.ToString("x") + " (prepared bits 0x" + (flags & PrepMask).ToString("x") + ", frame " + Time.frameCount + ")"
                         + "; denoiser resolution " + (dn > 0 ? "scale " + RtDenoiserRes.DynW(dn).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) : "full")   // 1.4
                         + (staged ? "; staged: ray tracing pauses until the new set is ready (native builds it over several frames)" : ""));
        }

        private static Camera FindCam()
        {
            if (Cam != null) return Cam;
            float now = Time.unscaledTime;
            if (now < _nextCamFind) return null;
            _nextCamFind = now + 1f;
            foreach (Camera c in Camera.allCameras)   // allocates: at most once a second, only while there is no camera
                if (c != null && c.name == "FPS Camera" && !c.stereoEnabled) { Cam = c; RtModule.Log("[frame] camera 'FPS Camera' found"); return c; }
            return null;
        }

        private static void EnsureComponent(Camera cam)
        {
            if (_rc != null && _rc.Cam == cam) return;
            if (_rc != null) { _rc.DetachAll(); UnityEngine.Object.Destroy(_rc); }
            _rc = cam.GetComponent<RtCamera>() ?? cam.gameObject.AddComponent<RtCamera>();
            _rc.Cam = cam;
            _reset = true;
        }

        /// <summary>The sun term is on this frame: the chosen light renders and gives light. EFT's TOD_Sky puts its light
        /// at intensity 0 when the day is fully overcast (WeatherController: cloudiness >= 0.4 -> TOD Fogginess 1 -> TOD_Sky
        /// UpdateCelestials: intensity = Lerp(0, Day.LightIntensity, 0)); the game then has no sun either.</summary>
        internal static bool SunLit(Light l) => l != null && l.isActiveAndEnabled && l.intensity > 0f;

        // The light the game renders the sun (moon) with (1.4: the game's own registries only). Candidates in order:
        // the sky registered with TODSkyProvider (TOD_Sky on most maps, TODSkySimple on Factory / the Lab), the TOD_Sky singleton
        // (the same light, in case the provider is not registered yet), RenderSettings.sun; the first switched-on directional light
        // wins (a giving one over one at intensity 0). Intensity 0 is final (fully overcast, or night without moonlight: the game
        // has no direct sun either). No scene search: a missing sun stays missing until the game registers its sky (LESSONS
        // 2026-12-01: whole-scene searches stutter). Cheap: static singletons, no allocation.
        private static Light FindSun()
        {
            Light best = null;
            int bestScore = -1;
            string from = "none";
            try
            {
                if (TODSkyProvider.IsAvailable)
                {
                    ITODSky p = TODSkyProvider.Instance;
                    if (p is UnityEngine.Object o && o != null) Consider(p.LightObject, "TODSkyProvider", ref best, ref bestScore, ref from);
                }
            }
            catch (Exception) { }
            try
            {
                if (bestScore < 3 && TOD_Sky.Instantiated)
                {
                    TOD_Sky s = TOD_Sky.Instance;
                    if (s != null && s.Components != null) Consider(s.Components.LightSource, "TOD_Sky", ref best, ref bestScore, ref from);
                }
            }
            catch (Exception) { }
            if (bestScore < 2) { try { Consider(RenderSettings.sun, "RenderSettings.sun", ref best, ref bestScore, ref from); } catch (Exception) { } }
            SunFrom = from;
            return best;
        }

        // -1 none, 0 not directional, 1 directional switched off, 2 on at intensity 0, 3 on and giving light. Ties: first wins.
        private static void Consider(Light l, string from, ref Light best, ref int bestScore, ref string bestFrom)
        {
            if (l == null) return;
            int s = l.type != LightType.Directional ? 0 : !l.isActiveAndEnabled ? 1 : l.intensity > 0f ? 3 : 2;
            if (s > bestScore) { best = l; bestScore = s; bestFrom = from; }
        }

        private static RenderTexture LocateFarShadowMask(int w, int h)
        {
            if (_farShadowSrc == null)
            {
                float now = Time.unscaledTime;
                if (now < _nextFarShadowFind) return null;
                _nextFarShadowFind = now + 1f;
                if (Cam != null) _farShadowSrc = Cam.GetComponentInChildren<DistantShadow>();   // 1.4: the game's own lookup (WindowsManager: camera.gameObject.GetComponentInChildren<DistantShadow>()): on the FPS camera or below it
                if (_farShadowSrc == null && FarShadowGate.Allow(Cam, now))   // whole-scene search: twice per camera at most
                {
                    long hd = RtHitch.Begin();
                    _farShadowSrc = UnityEngine.Object.FindObjectOfType<DistantShadow>();
                    RtHitch.End(hd, "search.distantshadow");
                }
                if (_farShadowSrc == null) return null;
            }
            if (!_farShadowSrc.PreComputeMask) return null;
            return MaskAtSize(ShadowMaskFull(_farShadowSrc), w, h);
        }

        /// <summary>The game's mask texture when it can be drawn into at this render size right now, else null.</summary>
        internal static RenderTexture MaskAtSize(RenderTexture mask, int w, int h)
        {
            // Our sun result is blitted over the whole mask: any other size (or a mask the game released) would smear it.
            if (mask == null || mask.width != w || mask.height != h) return null;
            return mask.IsCreated() ? mask : null;
        }

        // ---- shared textures ---------------------------------------------------------------------------------------
        private static bool Wrap(int gen, int w, int h)
        {
            IntPtr pSun = RtNative.RtGetSharedTexture(RtNative.SharedSunApply);
            if (pSun == IntPtr.Zero) return false;
            SunApplyTex = WrapExt(SunApplyTex, pSun, w, h, true, "SPT-Redstone RT SunApply");
            // light shafts: half the render size (the game's half-resolution volume buffer); NULL = feature off
            IntPtr pSh = RtHost.NativeLightShafts ? RtNative.RtGetSharedTexture(RtNative.SharedShafts) : IntPtr.Zero;
            if (pSh != IntPtr.Zero && w >= 2 && h >= 2) ShaftsTex = WrapExt(ShaftsTex, pSh, w / 2, h / 2, true, "SPT-Redstone RT Shafts", TextureFormat.RGBAHalf);
            else if (ShaftsTex != null) { UnityEngine.Object.Destroy(ShaftsTex); ShaftsTex = null; }
            IntPtr pShG = RtHost.NativeShaftsMerge && ShaftsTex != null ? RtNative.RtGetSharedTexture(RtNative.SharedShaftsGame) : IntPtr.Zero;
            if (pShG != IntPtr.Zero) ShaftsGameTex = WrapExt(ShaftsGameTex, pShG, w / 2, h / 2, true, "SPT-Redstone RT Shafts game", TextureFormat.RGBAHalf);
            else if (ShaftsGameTex != null) { UnityEngine.Object.Destroy(ShaftsGameTex); ShaftsGameTex = null; }

            bool can = (SystemInfo.copyTextureSupport & CopyTextureSupport.RTToTexture) != 0;
            IntPtr p0 = can ? RtNative.RtGetSharedTexture(RtNative.SharedGBuffer0) : IntPtr.Zero;
            IntPtr p1 = can ? RtNative.RtGetSharedTexture(RtNative.SharedGBuffer1) : IntPtr.Zero;
            if (p0 != IntPtr.Zero && p1 != IntPtr.Zero)
            {
                Gb0Ext = WrapExt(Gb0Ext, p0, w, h, false, "SPT-Redstone RT GBuffer0");
                Gb1Ext = WrapExt(Gb1Ext, p1, w, h, false, "SPT-Redstone RT GBuffer1");
                if (!_extGbTested) { _extGbTested = true; _extGbOk = TestCopy(Gb0Ext) && TestCopy(Gb1Ext); }
                ExtGb = _extGbOk;
            }
            else ExtGb = false;
            Gen = gen;
            RtModule.Log("[frame] shared set " + gen + " wrapped at " + w + "x" + h + "; G-buffer 0/1 "
                         + (ExtGb ? "copied straight into the shared textures" : "copied via owned RTs + native copy")
                         + (can ? "" : " (no RT-to-texture CopyTexture on this device)")
                         + (ShaftsTex != null ? "; light shafts texture " + ShaftsTex.width + "x" + ShaftsTex.height : RtHost.NativeLightShafts ? "; light shafts texture missing" : ""));
            return true;
        }

        internal static Texture2D WrapExt(Texture2D old, IntPtr p, int w, int h, bool linear, string name, TextureFormat fmt = TextureFormat.RGBA32)
        {
            if (old != null && old.width == w && old.height == h && old.format == fmt) { old.UpdateExternalTexture(p); return old; }
            if (old != null) UnityEngine.Object.Destroy(old);
            Texture2D t = Texture2D.CreateExternalTexture(w, h, fmt, false, linear, p);
            t.name = name;
            t.filterMode = FilterMode.Point;
            t.wrapMode = TextureWrapMode.Clamp;
            return t;
        }

        // First-frame check (main thread, immediate): an 8x8 region of an ARGB32 sRGB RT (the G-buffer's format) into the
        // external texture. Unity validates the formats on the main thread and logs an error when it refuses.
        private static bool _copyRefused;
        private static bool TestCopy(Texture2D dst)
        {
            RenderTexture tmp = null;
            _copyRefused = false;
            Application.LogCallback cb = (msg, st, type) => { if (type != LogType.Log && type != LogType.Warning && msg != null && msg.IndexOf("CopyTexture", StringComparison.OrdinalIgnoreCase) >= 0) _copyRefused = true; };
            try
            {
                tmp = new RenderTexture(8, 8, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB) { name = "SPT-Redstone RT copy check" };
                tmp.Create();
                Application.logMessageReceived += cb;
                Graphics.CopyTexture(tmp, 0, 0, 0, 0, 8, 8, dst, 0, 0, 0, 0);
            }
            catch (Exception e) { _copyRefused = true; RtModule.Log("[frame] CopyTexture check: " + e.Message); }
            finally
            {
                Application.logMessageReceived -= cb;
                if (tmp != null) { tmp.Release(); UnityEngine.Object.Destroy(tmp); }
            }
            if (_copyRefused) RtModule.Log("[frame] Unity refused CopyTexture into the shared " + dst.name + ": owned RT + native copy instead");
            return !_copyRefused;
        }

        // ---- owned RTs (GetNativeTexturePtr only at (re)create: it syncs with the render thread) ------------------------
        private static bool EnsureOwned(int w, int h)
        {
            bool ok = Own(ref DepthRT, ref DepthPtr, w, h, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear, "SPT-Redstone RT Depth")
                    & Own(ref Gb2RT, ref Gb2Ptr, w, h, RenderTextureFormat.ARGB2101010, RenderTextureReadWrite.Linear, "SPT-Redstone RT GBuffer2")
                    & Own(ref ColorRT, ref ColorPtr, w, h, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear, "SPT-Redstone RT Colour");
            if (ExtGb) { Free(ref Gb0RT, ref Gb0Ptr); Free(ref Gb1RT, ref Gb1Ptr); }
            else ok &= Own(ref Gb0RT, ref Gb0Ptr, w, h, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB, "SPT-Redstone RT GBuffer0")
                     & Own(ref Gb1RT, ref Gb1Ptr, w, h, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB, "SPT-Redstone RT GBuffer1");
            return ok;
        }

        /// <summary>A plugin-owned copy target of exactly this size and format, made or kept, with its native
        /// pointer. False when it cannot be made (rt and ptr are then empty). Main thread. RtFrame, RtScope.</summary>
        internal static bool Own(ref RenderTexture rt, ref IntPtr ptr, int w, int h, RenderTextureFormat fmt, RenderTextureReadWrite rw, string name)
        {
            if (w < 1 || h < 1) return false;
            // Reuse test: size AND format (a format change must give a new target). The colour space is not compared: in the
            // game's gamma project RenderTexture.sRGB need not echo the requested rw, and every call site passes a fixed rw.
            if (rt != null && ptr != IntPtr.Zero && rt.width == w && rt.height == h && rt.format == fmt && rt.IsCreated()) return true;

            Free(ref rt, ref ptr);
            // One level, no depth buffer; rw picks the sRGB or linear form of fmt exactly as the (w, h, depth, fmt, rw) constructor does.
            var desc = new RenderTextureDescriptor(w, h, fmt, 0, 1, rw) { autoGenerateMips = false, useMipMap = false };
            RenderTexture made;
            try { made = new RenderTexture(desc); }
            catch (Exception e)
            {
                RtModule.Log("[frame] no texture description for " + name + " " + w + "x" + h + " " + fmt + ": " + e.Message);
                return false;
            }
            made.name = name;
            made.anisoLevel = 0;
            made.filterMode = FilterMode.Point;
            if (!made.Create())
            {
                RtModule.Log("[frame] could not create " + name + " " + w + "x" + h + " " + fmt);
                Free(ref made, ref ptr);
                return false;
            }
            rt = made;
            ptr = made.GetNativeTexturePtr();   // once per creation: the call waits for the render thread
            if (ptr != IntPtr.Zero) return true;
            RtModule.Log("[frame] no native pointer for " + name + " " + w + "x" + h + " " + fmt);
            Free(ref rt, ref ptr);
            return false;
        }

        /// <summary>Releases a target made by Own; rt and ptr are empty afterwards. Safe on empty input. RtFrame, RtScope.</summary>
        internal static void Free(ref RenderTexture rt, ref IntPtr ptr)
        {
            RenderTexture old = rt;
            rt = null;
            ptr = IntPtr.Zero;
            if (old == null) return;   // empty, or already destroyed (Unity null)
            try
            {
                if (old.IsCreated()) old.Release();
                UnityEngine.Object.Destroy(old);
            }
            catch (Exception) { }
        }

        private static void EnsureMulMat()
        {
            if (_mulTried) return;
            _mulTried = true;
            Shader s = Shader.Find("UI/Default");
            if (s == null)
            {
                RtModule.Log("[frame] shader 'UI/Default' not found: sun shadow MULTIPLY mode off (REPLACE still works)");
                Redstone.Notices.Once("rt.sunapply", "SPT-Redstone: ray-traced sun shadow (multiply) off - shader UI/Default not found");
                return;
            }
            MulMat = new Material(s) { name = "SPT-Redstone RT sun multiply", hideFlags = HideFlags.HideAndDontSave };
            MulMat.SetFloat("unity_GUIZTestMode", (float)CompareFunction.Always);   // 8: no depth test
            MulMat.SetColor("_Color", Color.white);
            MulMat.SetVector("_TextureSampleAdd", Vector4.zero);
            MulMat.SetVector("_ClipRect", new Vector4(-1e6f, -1e6f, 1e6f, 1e6f));
            MulMat.SetFloat("_ColorMask", 15f);
        }

        // ---- 1.4: the game's render size event ----------------------------------------------------------------------------
        // Redstone.Fsr.RenderScale.Changed is raised by the FSR module's resize hook (SSAAImpl switch) in the frame the size changes.
        // Update polls the camera's pixel size every frame anyway; the event only makes the PREWARM happen at once (no frame drawn
        // with the old set after a switch inside a frame). The camera's own pixel size decides, never the event's numbers.
        private static bool _resizeHooked, _toldResize;
        private static void HookResize()
        {
            _resizeHooked = true;
            try { Redstone.Fsr.RenderScale.Changed += OnRenderScale; }
            catch (Exception e) { RtModule.Log("[frame] render size event not hooked: " + e.Message); }
        }

        private static void OnRenderScale(int w, int h)
        {
            if (_rc == null || !_rc.Ready || Cam == null || !RtModule.Up) return;   // not drawing: the next Tick decides
            int cw = Cam.pixelWidth, ch = Cam.pixelHeight;
            if (!_toldResize || cw != w || ch != h)
            {
                _toldResize = true;
                RtModule.Log("[frame] render size event " + w + "x" + h + " (camera " + cw + "x" + ch + ", prepared " + W + "x" + H + ")");
            }
            if (cw == W && ch == H || cw <= 0 || ch <= 0) return;
            Pause("preparing the frame resources");   // nothing records with the old shared set this frame
            PrewarmNow(cw, ch, MainFlags(), true);    // staged (a size change)
        }

        // ---- 1.4: RT_SHARED_STENCIL (R8 render size, "stencil-mask") ----------------------------------------------------------
        // Created by native only at a PREWARM with RT_FF_STENCIL (Ctx has the bit then). Wrapped here once the frame set is current
        // (after the PREWARM pause, so the pointer is the new texture's); dropped when the prepared set has no stencil.
        internal static Texture2D StencilExt;
        private static IntPtr _stencilPtr;
        private static int _stencilGen;
        private static void EnsureStencilWrap(int w, int h)
        {
            if ((Ctx & RtNative.FfStencil) == 0)
            {
                if (StencilExt != null) { UnityEngine.Object.Destroy(StencilExt); StencilExt = null; _stencilPtr = IntPtr.Zero; }
                return;
            }
            if (StencilExt != null && _stencilGen == Gen && StencilExt.width == w && StencilExt.height == h) return;
            IntPtr p = RtNative.RtGetSharedTexture(RtNative.SharedStencil);
            if (p == IntPtr.Zero)
            {
                if (StencilExt != null) { UnityEngine.Object.Destroy(StencilExt); StencilExt = null; }
                _stencilPtr = IntPtr.Zero;
                return;
            }
            if (p != _stencilPtr || StencilExt == null || StencilExt.width != w || StencilExt.height != h)
            {
                StencilExt = WrapExt(StencilExt, p, w, h, true, "SPT-Redstone RT Stencil", TextureFormat.R8);
                _stencilPtr = p;
                RtModule.Log("[frame] shared stencil mask " + w + "x" + h + " R8 wrapped (generation " + Gen + ")");
            }
            _stencilGen = Gen;
        }

        // ---- config reads that tolerate a not-yet-bound entry ------------------------------------------------------------
        internal static bool B(ConfigEntry<bool> e, bool d) => e != null ? e.Value : d;
        internal static int I(ConfigEntry<int> e, int d) => e != null ? e.Value : d;
        internal static float F(ConfigEntry<float> e, float d) => e != null ? e.Value : d;
    }

    /// <summary>1.4: the sun's direction steps, seen by a prefix + postfix on TOD_Sky.UpdateCelestials (installed by
    /// RtAmbient.Install). Below Ultra shadows the game snaps the light only every 1 / 0.5 / 0.1 s (about 0.03 deg per second of play
    /// at the raid's time speed: far below the sun's own 0.27 deg radius); at the day / night switch the light jumps from the sun to
    /// the moon. While "Sun steps reset sun history" is on:
    ///   - with a DLL that has RT_EXT_SUN_HISTORY_RESET (RtFrameExt.SunResetAvailable): the sun-shadow history alone is reset for
    ///     one frame (RtFrameExt.RequestSunReset) on a jump only (the day / night switch, JumpDeg or more in one call). Snapped
    ///     steps of every shadow quality (Low 1 s, Medium 0.5 s, High 0.1 s, Ultra per frame; each about 0.01-0.03 deg, far
    ///     below the sun's 0.27 deg radius) keep the history: RR follows such a step within a frame or two by itself.
    ///     Resetting on every step >= 0.25 s after the previous one (twice a second at Medium) was visible: a reset frame is
    ///     RR's spatial-only estimate of one sample per pixel, which bleeds the back-face zeros of
    ///     leaf cards and grass (CSTraceSun writes 0 at N.L <= 0) into their lit neighbours: about 3 % of the screen (sunlit
    ///     leaves, the lit spots of dappled ground) went ~26 levels darker for one frame, twice a second;
    ///   - without it (fallback): a jump asks RtFrame for a full denoiser history reset; steps are only counted (a full reset also
    ///     drops the bounce light's history).</summary>
    internal static class RtSunSteps
    {
        internal static ConfigEntry<bool> ResetOnSteps;
        internal const float JumpDeg = 1f;
        internal const int None = 0, Step = 1, Flip = 2, Jump = 3;
        internal static long Steps, Jumps, Resets, SunResets;   // since start (Steps counts every change of the light's direction)
        internal static float LastDeg, LastInterval = -1f;  // the last change: its angle (deg) and the seconds since the one before
        internal static int LastKind;
        internal static bool Hooked;
        private static float _lastStepAt = -1f;
        private static Vector3 _before;
        private static bool _nightBefore, _have;

        internal static void Install(HarmonyLib.Harmony h, Action<string> warn)
        {
            try
            {
                var target = HarmonyLib.AccessTools.DeclaredMethod(typeof(TOD_Sky), nameof(TOD_Sky.UpdateCelestials), Type.EmptyTypes);
                if (target == null) throw new MissingMethodException("TOD_Sky", "UpdateCelestials");
                h.Patch(target, prefix: new HarmonyLib.HarmonyMethod(HarmonyLib.AccessTools.Method(typeof(RtSunSteps), nameof(Before))),
                                postfix: new HarmonyLib.HarmonyMethod(HarmonyLib.AccessTools.Method(typeof(RtSunSteps), nameof(After))));
                Hooked = true;
                RtModule.Log("[sun] TOD_Sky.UpdateCelestials hook installed: sun steps and the day / night switch are seen as they happen");
            }
            catch (Exception e) { Hooked = false; warn?.Invoke("[sun] sun step hook not installed (" + e.Message + "): no history reset on sun jumps"); }
        }

        private static void Before(TOD_Sky __instance)
        {
            try
            {
                Transform t = __instance.Components != null ? __instance.Components.LightTransform : null;
                _have = t != null;
                if (!_have) return;
                _before = t.forward;
                _nightBefore = __instance.IsNight;
            }
            catch (Exception) { _have = false; }
        }

        private static void After(TOD_Sky __instance)
        {
            try
            {
                if (!_have) return;
                _have = false;
                Transform t = __instance.Components != null ? __instance.Components.LightTransform : null;
                if (t == null) return;
                bool night = __instance.IsNight;
                float deg;
                int kind = Classify(_before, t.forward, _nightBefore, night, out deg);
                if (kind == None) return;
                float now = Time.unscaledTime;
                Steps++;
                LastDeg = deg; LastKind = kind;
                LastInterval = _lastStepAt < 0f ? -1f : now - _lastStepAt;
                _lastStepAt = now;
                bool on = RtFrame.B(ResetOnSteps, true), sunOnly = RtFrameExt.SunResetAvailable;
                if (kind == Step)
                {
                    if (on && sunOnly && Decide(kind, LastInterval)) { SunResets++; RtFrameExt.RequestSunReset(); }
                    return;
                }
                Jumps++;
                string what;
                if (!on) what = "; no reset (setting off)";
                else if (sunOnly) { SunResets++; RtFrameExt.RequestSunReset(); what = "; sun-shadow history reset"; }
                else { Resets++; RtFrame.RequestReset(); what = "; denoiser history reset"; }
                RtModule.Log("[sun] " + (kind == Flip ? (night ? "day -> night switch" : "night -> day switch") : "sun jump") + ": the light turned "
                             + deg.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " deg in one step" + what);
            }
            catch (Exception) { }
        }

        /// Pure (tested offline): does this change earn a sun-only history reset? Flips and jumps always; a step never, however long
        /// after the previous change it came (interval is kept for the log and the tests).
        internal static bool Decide(int kind, float interval) => kind == Flip || kind == Jump;

        /// Pure (tested offline): None (no change), Step (a small change), Flip (IsNight changed), Jump (JumpDeg or more). deg = the
        /// angle between the two light directions (atan2 of |a x b| and a . b in double: exact for tiny steps).
        internal static int Classify(Vector3 before, Vector3 after, bool nightBefore, bool nightAfter, out float deg)
        {
            double ax = before.x, ay = before.y, az = before.z, bx = after.x, by = after.y, bz = after.z;
            double cx = ay * bz - az * by, cy = az * bx - ax * bz, cz = ax * by - ay * bx;
            double cr = Math.Sqrt(cx * cx + cy * cy + cz * cz), dt = ax * bx + ay * by + az * bz;
            deg = (float)(Math.Atan2(cr, dt) * (180.0 / Math.PI));
            if (nightBefore != nightAfter) return Flip;
            if (deg >= JumpDeg) return Jump;
            return before.x != after.x || before.y != after.y || before.z != after.z ? Step : None;
        }
    }

    /// <summary>Pure packing helpers (no Unity engine calls): unit-tested offline.</summary>
    internal static class RtPack
    {
        /// The projection carries a sub-pixel jitter this frame (TAA / upscaler on): m02 / m12 differ from the unjittered one.
        internal static bool IsJittered(Matrix4x4 jittered, Matrix4x4 plain) => jittered.m02 != plain.m02 || jittered.m12 != plain.m12;

        /// RtFrameConstants.jitter: xy = RR jitter in NDC (2 jx / W, -2 jy / H, each axis negated by its flip switch),
        /// zw = TemporalAntialiasing.jitterPixelSpace (zero when the projection is not jittered: the static keeps its last value).
        internal static Vector4 Jitter(Vector2 jps, bool jittered, int w, int h, bool flipX, bool flipY)
        {
            if (!jittered || w <= 0 || h <= 0) return Vector4.zero;
            float x = 2f * jps.x / w, y = -2f * jps.y / h;
            return new Vector4(flipX ? -x : x, flipY ? -y : y, jps.x, jps.y);
        }

        /// The scope's jitter from its own matrices (the PPv2 static TemporalAntialiasing.jitterPixelSpace is shared by the main and
        /// the optic camera's layers): PPv2 adds 2 jx / W to m02 and 2 jy / H to m12 (RuntimeUtilities.GetJitteredPerspectiveProjection-
        /// Matrix), so jps = ((projJ.m02 - projN.m02) W / 2, (projJ.m12 - projN.m12) H / 2); then the same Jitter path and flips.
        internal static Vector4 JitterFromMatrices(Matrix4x4 jittered, Matrix4x4 plain, int w, int h, bool flipX, bool flipY)
        {
            var jps = new Vector2((jittered.m02 - plain.m02) * w * 0.5f, (jittered.m12 - plain.m12) * h * 0.5f);
            return Jitter(jps, IsJittered(jittered, plain), w, h, flipX, flipY);
        }

        internal static uint TraceWidth(uint w, bool checkerboard) => checkerboard ? (w + 1u) / 2u : w;

        /// Per-frame RNG seed (Wang hash of the frame index; never 0).
        internal static uint Seed(uint frame)
        {
            uint s = frame;
            s = (s ^ 61u) ^ (s >> 16);
            s *= 9u;
            s ^= s >> 4;
            s *= 0x27d4eb2du;
            s ^= s >> 15;
            return s == 0u ? 1u : s;
        }

        /// Flags to submit: the settings' bits, but the (ctx) bits exactly as prewarmed (never a set the native side would
        /// re-create resources for).
        internal static uint Flags(uint settings, uint prewarmedCtx, bool reset, bool sunActive)
        {
            uint f = (settings & ~RtFrame.CtxMask) | (prewarmedCtx & RtFrame.CtxMask);
            f &= ~(RtNative.FfReset | RtNative.FfSunActive);
            if (reset) f |= RtNative.FfReset;
            if (sunActive) f |= RtNative.FfSunActive;
            return f;
        }

        /// A camera jump (teleport / spawn) that must reset the denoiser history.
        internal static bool Jumped(Vector3 a, Vector3 b, float metres)
        {
            float dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
            return dx * dx + dy * dy + dz * dz > metres * metres;
        }
    }

    /// <summary>1.4: the render size a camera will draw at once the game's pending SSAA ratio is applied.
    /// Game facts (SSAAImpl, decompiled): Switch(r) only stores _nextSSRation; OnPostRender applies it after the camera drew
    /// (NeedToApplySwitch: next != current or the pixel size changed), ApplySwitch sets camera.rect = (0, 0, r, r) for r < 1
    /// (UPSCALE, target = the screen), the full rect for r = 1 and its own bigger render texture for r > 1 (supersampling, where
    /// ray tracing pauses anyway). Unity rounds the viewport to whole pixels: Native AA 0.995 at 3440x1440 renders 3423x1433
    /// (3422.8 / 1432.8, from the game's logs), FSR Quality 2/3 renders 2293x960 (2293.33 / 960.00005).</summary>
    internal static class RtRenderSize
    {
        private static HarmonyLib.AccessTools.FieldRef<SSAAImpl, float> _next;
        private static bool _broken;

        /// One side of the upscale viewport in pixels: full x ratio rounded to the nearest pixel (float product, as the engine). Pure.
        internal static int Side(int full, float ratio)
        {
            float p = full * ratio;
            return Math.Max(1, (int)Math.Floor(p + 0.5f));
        }

        /// What TickGuarded does when the camera's size (cw x ch) is not the prepared one (w x h): the camera size
        /// decides (Camera), or the game's pending size (ew x eh, Expected) differs from the camera's and arrives with the camera's next
        /// frame: wait one frame when it is the prepared size (Wait), else prepare that size now (PrewarmPending). A pending size that does
        /// not arrive within PendingFrames frames is given up (Camera). Pure.
        internal const int Camera = 0, Wait = 1, PrewarmPending = 2, PendingFrames = 8;
        internal static int Step(int cw, int ch, int ew, int eh, int w, int h, int waited)
        {
            if (cw == w && ch == h) return Camera;                                    // prepared: nothing to decide (the caller's own checks)
            if ((ew == cw && eh == ch) || ew <= 0 || eh <= 0 || waited >= PendingFrames) return Camera;
            return ew == w && eh == h ? Wait : PrewarmPending;
        }

        /// While TickGuarded waits (waited > 0), a pending size it saw once (sw x sh) stays the target when the
        /// pending ratio is not visible this frame (ew x eh = the camera's size): between SSAA's re-send and SSAAImpl's apply, and while the
        /// FSR module's smooth ratio step hides the impl's stored ratio for one frame, the size is still on its way. Bounded by PendingFrames
        /// in Step. Pure.
        internal static void Pending(int cw, int ch, int waited, int sw, int sh, ref int ew, ref int eh)
        {
            if (waited > 0 && sw > 0 && sh > 0 && ew == cw && eh == ch) { ew = sw; eh = sh; }
        }

        /// The ratio the camera will draw at. Seen in a Customs raid (Fika): the game's Switch(0.995) arrived while
        /// SSAA._impl was still null ("[mode] FSR 3 switch 0.667 -> 0.995 ... camera not initialised yet"), so SSAA kept it in its own
        /// _nextSSRatio and SSAAImpl still held its initial 1; Expected read only the impl, found the screen size = the camera's size and
        /// the first raid frame prewarmed 3440x1440 (then 3423x1433 a frame later: RR context A twice, a 194 ms frame). Game facts
        /// (SSAA.cs, decompiled): Switch(r) stores _nextSSRatio and forwards to _impl only when it is set (then _currentSSRatio = r);
        /// SSAA.Update re-sends Switch(_nextSSRatio) while it differs from _currentSSRatio and _impl is set. So: SSAA's stored ratio
        /// while it is unsent, else the impl's stored one. Pure (wrapper / impl values as floats; NaN = no wrapper).
        internal static float PendingRatio(float wrapperNext, float wrapperCur, float implNext, out bool fromWrapper)
        {
            fromWrapper = !float.IsNaN(wrapperNext) && !float.IsNaN(wrapperCur) && Math.Abs(wrapperNext - wrapperCur) > float.Epsilon;
            return fromWrapper ? wrapperNext : implNext;
        }

        private static HarmonyLib.AccessTools.FieldRef<SSAA, float> _wNext, _wCur;

        /// The size the camera renders at after the pending switch; returns how it was found (log text, constant strings plus the ratio).
        internal static string Expected(Camera cam, out int w, out int h)
        {
            w = cam.pixelWidth; h = cam.pixelHeight;
            if (_broken) return "the camera's size (SSAA ratio not readable)";
            try
            {
                SSAAImpl ss = cam.GetComponent<SSAAImpl>();
                if (ss == null) return "the camera's size (no SSAA on it)";
                if (_next == null) _next = HarmonyLib.AccessTools.FieldRefAccess<SSAAImpl, float>("_nextSSRation");
                if (_wNext == null) { _wNext = HarmonyLib.AccessTools.FieldRefAccess<SSAA, float>("_nextSSRatio"); _wCur = HarmonyLib.AccessTools.FieldRefAccess<SSAA, float>("_currentSSRatio"); }
                SSAA wrap = cam.GetComponent<SSAA>();   // the game's wrapper on the same object (SSAA.Init: GetComponent<SSAAImpl>)
                float r = PendingRatio(wrap != null ? _wNext(wrap) : float.NaN, wrap != null ? _wCur(wrap) : float.NaN, _next(ss), out bool fromWrapper);
                if (cam.targetTexture != null || !(r > 0f) || r > 1f) return "the camera's size (ratio " + r.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + ")";
                int sw = Screen.width, sh = Screen.height;
                if (sw <= 0 || sh <= 0) return "the camera's size (no screen size)";
                if (r >= 1f) { w = sw; h = sh; }
                else { w = Side(sw, r); h = Side(sh, r); }
                return "the game's SSAA ratio " + r.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " of the " + sw + "x" + sh + " screen"
                       + (fromWrapper ? " (SSAA's stored ratio, re-sent by SSAA.Update once the camera is bound)" : "") + ", applied after the camera's first frame";
            }
            catch (Exception e)
            {
                _broken = true;
                RtModule.Log("[frame] SSAA ratio not readable (" + e.GetType().Name + ": " + e.Message + "): the raid-load prewarm uses the camera's size");
                w = cam.pixelWidth; h = cam.pixelHeight;
                return "the camera's size";
            }
        }
    }
}
