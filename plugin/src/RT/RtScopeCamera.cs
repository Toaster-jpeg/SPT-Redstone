// The component on the game's optic camera (RtScope adds it): ray tracing inside magnified scopes (view 1 of ToastRT.dll).
// The same pattern as RtCamera on the FPS camera, with its own state (matrices, frame index, seed, reset), its own command
// buffers and the view-1 render events (data = (1 << 8) | slot). The optic camera renders before the FPS camera in a frame
// (ReflexController order, target texture); nothing here depends on that order.
//   OnPreCull   : decide this frame (RtScope ready, size = prepared size); record E2s and put it on the sun light at
//                 AfterScreenspaceMask (on the light only during this camera's culling; the FPS camera's own buffer is separate).
//   OnPreRender : take the light buffer off again; fill RtFrameParams from the optic camera's own matrices -> RtViewSubmit(1, slot);
//                 re-record E1s (BeforeLighting, kept after the optic camera's decal / "Stencil Shadow" buffers by
//                 RtInputOrderGuard) and E3s (AfterLighting); zero the game's SH ambient for this camera only.
//                 AO strength follows THIS camera's SSAO (HBAO image effect): the optic camera prefab has none, so normally
//                 "AO strength" (not "AO strength with game SSAO", which is for the FPS camera's HBAO).
//   OnPostRender: restore the ambient (before the FPS camera renders); light buffer off (safety).
// 1.4: a frame whose lens is off the screen (RtScopeLens below) is not drawn (as a not-ready frame: buffers
//   detached, the game's own scope picture); OnPreCull / OnPreRender are RtHitch sections ("scope.precull", "scope.prerender").
// Command buffers:
//   E1s "SPT-Redstone RT scope inputs"    : Blit ResolvedDepth -> scope Depth RFloat RT; CopyTexture GBuffer0/1 -> view-1 shared
//        set (or owned RTs); CopyTexture GBuffer2 -> owned RT; VIEW_BEGIN; SetRenderTarget(CameraTarget)
//   E2s "SPT-Redstone RT scope sun"       : VIEW_SUN_WAIT; Blit view-1 SunApply -> CurrentActive (MULTIPLY / REPLACE as the main view)
//   E3s "SPT-Redstone RT scope composite" : [SunApply -> DistantShadow._shadowMaskFullOptic]; indoor copy; Blit CameraTarget ->
//        Colour RT; VIEW_END; Blit Colour RT -> CameraTarget
// What view 1 never gets (native forces them off too): reflections, light shadows, area shadows, light shafts, hint rows, dynamic
// scene updates. Lamps: the main view's last submitted rows (lights.z = slot x 256, lights.x = that count; native clamps to 8).
// Every callback is guarded: an exception switches ray tracing in scopes off for the session (RtScope.Fail), never the main view.
// No GC allocations per frame.
using System;
using EFT.CameraControl;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal sealed class RtScopeCamera : MonoBehaviour
    {
        internal Camera Cam;
        internal bool Ready;                 // set by RtScope.Tick each frame
        internal bool Rewrapped;             // set by RtScope.Wrap: the shared set changed (history reset)

        private CommandBuffer _cbIn, _cbSun, _cbOut;
        private bool _camAttached;
        private readonly RtLightHook _sunHook = new RtLightHook(LightEvent.AfterScreenspaceMask);   // _cbSun on the sun light, this camera's culling only
        private bool _frameOk, _sunThisFrame, _sunLit, _ambZeroed;
        private int _frameSlot, _w, _h;
        private RtFrameParams _p;
        private RtViewHistory _history;      // the previous submitted frame of view 1
        private uint _frameIndex;
        private int _lastFrame = -100;
        private OpticSight _lastSight;
        private int _drawn;                  // frames drawn on this camera (diagnostics: order line, camera dump)
        private readonly RtInputOrderGuard _inOrder = new RtInputOrderGuard("[scope]");   // E1s after the game's G-buffer writers
        private uint _flags;
        private Camera _hbaoOf;              // the camera _hbao was looked up on (Cam can be set after Awake)
        private HBAO _hbao;                  // this camera's own SSAO image effect, if any (none on the game's optic prefab)
        private bool _hbaoSaid, _hbaoWas;

        private const CameraEvent EvIn = CameraEvent.BeforeLighting, EvOut = CameraEvent.AfterLighting;

        private void Awake()
        {
            if (Cam == null) Cam = GetComponent<Camera>();
            _cbIn = new CommandBuffer { name = "SPT-Redstone RT scope inputs" };
            _cbSun = new CommandBuffer { name = "SPT-Redstone RT scope sun" };
            _cbOut = new CommandBuffer { name = "SPT-Redstone RT scope composite" };
            _p.structSize = RtNative.FrameParamsSize;
        }

        private void OnDisable() => DetachAll();   // not aiming: the game deactivates the optic camera's GameObject

        private void OnDestroy()
        {
            DetachAll();
            _cbIn?.Release(); _cbSun?.Release(); _cbOut?.Release();
            _cbIn = _cbSun = _cbOut = null;
        }

        internal void DetachAll()
        {
            _sunHook.Take();
            if (_camAttached && Cam != null)
            {
                Cam.RemoveCommandBuffer(EvIn, _cbIn);
                Cam.RemoveCommandBuffer(EvOut, _cbOut);
            }
            _camAttached = false;
            _inOrder.Invalidate();
            if (_ambZeroed) { RtAmbient.Release(); _ambZeroed = false; }
            RtScope.Drawing = false;
        }

        // ------------------------------------------------------------------------------------------------ OnPreCull
        private void OnPreCull()
        {
            long h = RtHitch.Begin();   // the scope's main-thread time counts in the [stats] plugin means
            try { PreCull(); }
            catch (Exception e) { RtScope.Fail("RtScopeCamera.OnPreCull", e); }
            RtHitch.End(h, "scope.precull");
        }

        private void PreCull()
        {
            _sunThisFrame = false;
            _sunLit = false;
            _sunHook.Take();
            _w = RtScope.W; _h = RtScope.H;
            _frameOk = Ready && Cam != null && Cam.pixelWidth == _w && Cam.pixelHeight == _h && RtScope.SunApplyTex != null
                       && RtScope.DepthRT != null && RtHost.EventFunc != IntPtr.Zero
                       && RtScopeLens.OnScreen();   // lens off the screen = nobody sees view 1 (reset when it is back)
            if (!_frameOk) return;
            _frameSlot = Time.frameCount & 3;
            _flags = RtScope.WantFlags(false, false);

            Light sun = RtFrame.Sun;
            _sunLit = RtFrame.SunLit(sun);
            int mode = RtSunLook.BlitMode();
            bool want = (_flags & RtNative.FfSun) != 0 && (RtScope.Ctx & RtNative.FfSun) != 0
                        && mode != 0 && (mode != 1 || RtFrame.MulMat != null) && _sunLit && sun.shadows != LightShadows.None;
            if (!want) return;
            _cbSun.Clear();
            _cbSun.IssuePluginEventAndData(RtHost.EventFunc, RtNative.EventViewSunWait, (IntPtr)((RtNative.ViewScope << 8) | _frameSlot));
            if (mode == 1) _cbSun.Blit(RtScope.SunApplyTex, BuiltinRenderTextureType.CurrentActive, RtFrame.MulMat);
            else _cbSun.Blit(RtScope.SunApplyTex, BuiltinRenderTextureType.CurrentActive);
            _sunThisFrame = _sunHook.Put(sun, _cbSun);
        }

        // ------------------------------------------------------------------------------------------------ OnPreRender
        private void OnPreRender()
        {
            long h = RtHitch.Begin();
            try { PreRender(); }
            catch (Exception e) { RtScope.Fail("RtScopeCamera.OnPreRender", e); }
            RtHitch.End(h, "scope.prerender");
        }

        private void PreRender()
        {
            _sunHook.Take();
            if (!_frameOk || !Ready)
            {
                SetCamAttached(false);
                RtScope.Drawing = false;
                return;
            }
            int slot = _frameSlot;
            Fill(slot);
            int rc = RtNative.RtViewSubmit(RtNative.ViewScope, slot, ref _p);
            if (rc != RtNative.StatusOk)
            {
                _cbSun.Clear();
                SetCamAttached(false);
                RtScope.Drawing = false;
                if (!_submitLogged) { _submitLogged = true; RtModule.Log("[scope] RtViewSubmit returned " + rc + ": scope frame skipped (logged once)"); }
                return;
            }
            RecordIn(slot);
            RecordOut(slot);
            SetCamAttached(true);
            _inOrder.Ensure(Cam, _cbIn);
            // the game's diffuse ambient is replaced by the GI composite only (sun-only scopes keep it), as in the main view
            if ((_p.flags & RtNative.FfGi) != 0 && !RtCalibMaps.Current.KeepGameAmbient) { RtAmbient.Suppress(Cam); _ambZeroed = true; }
            RtScope.Drawing = true;
            _drawn++;
            if (_drawn == 1) RtDiag.ScopeOrder(Time.frameCount, RtFrame.SentFrame);
            else if (_drawn == 2) RtDiag.ScopeCameraDump(Cam);   // buffers attached since the first frame
        }
        private bool _submitLogged;

        // ------------------------------------------------------------------------------------------------ OnPostRender
        private void OnPostRender()
        {
            try
            {
                _sunHook.Take();
                if (_ambZeroed) { RtAmbient.Release(); _ambZeroed = false; }
            }
            catch (Exception e) { RtScope.Fail("RtScopeCamera.OnPostRender", e); }
        }

        // ------------------------------------------------------------------------------------------------ params
        private void Fill(int slot)
        {
            Camera cam = Cam;
            int w = _w, h = _h;
            Matrix4x4 w2v = cam.worldToCameraMatrix;
            Matrix4x4 projJ = cam.projectionMatrix, projN = cam.nonJitteredProjectionMatrix;
            Matrix4x4 v2c = GL.GetGPUProjectionMatrix(projN, true);
            Matrix4x4 w2c = v2c * w2v;
            Vector3 pos = cam.transform.position;

            int now = Time.frameCount;
            OpticSight sight = RtScope.Sight;
            bool rewrapped = Rewrapped; Rewrapped = false;
            bool reset = RtScope.NeedReset(_history.Known, now - _lastFrame - 1, !ReferenceEquals(sight, _lastSight),
                                           _history.Teleported(pos), rewrapped, RtScope.ConsumeReset());
            _lastFrame = now; _lastSight = sight;
            if (reset) _history.Commit(w2c, w2v, pos);   // a reset frame has no motion

            IntPtr indoor = RtLamps.ScopeIndoorPtr(cam, w, h);
            uint settings = RtConfig.FrameFlags();
            bool lamps = RtFrame.LastLampCount > 0 && (settings & RtNative.FfLights) != 0;
            uint f = RtScope.ViewFlags(settings, (int)RtScope.ModeNow, lamps, indoor != IntPtr.Zero);
            f = (f & ~RtScope.CtxMask) | (f & RtScope.Ctx);   // only contexts that were prepared (fewer are switched live)
            if (reset) f |= RtNative.FfReset;
            if (_sunThisFrame) f |= RtNative.FfSunActive;
            _p.structSize = RtNative.FrameParamsSize;
            _p.flags = f;
            _p.width = (uint)w;
            _p.height = (uint)h;
            _p.texDepth = RtScope.DepthPtr;
            _p.texGBuffer0 = RtScope.ExtGb ? IntPtr.Zero : RtScope.Gb0Ptr;
            _p.texGBuffer1 = RtScope.ExtGb ? IntPtr.Zero : RtScope.Gb1Ptr;
            _p.texGBuffer2 = RtScope.Gb2Ptr;
            _p.texColor = RtScope.ColorPtr;
            _p.texIndoor = indoor;

            ref RtFrameConstants g = ref _p.gpu;
            g.worldToView = w2v;
            g.viewToWorld = cam.cameraToWorldMatrix;
            g.viewToClip = v2c;
            g.clipToViewJittered = GL.GetGPUProjectionMatrix(projJ, true).inverse;
            g.worldToClip = w2c;
            g.prevWorldToClip = _history.WorldToClip;
            g.prevWorldToView = _history.WorldToView;
            g.cameraPos = new Vector4(pos.x, pos.y, pos.z, 1f);
            Vector3 back = _history.Position - pos;
            g.cameraDelta = new Vector4(back.x, back.y, back.z, 0f);

            Light sun = RtFrame.Sun;
            bool lit = _sunLit && sun != null;
            float rad = RtSunLook.RadiusRad(null);   // the per-frame value of the main view
            if (sun != null)
            {
                Vector3 d = -sun.transform.forward;
                g.sunDir = new Vector4(d.x, d.y, d.z, rad);
                Color c = GraphicsSettings.lightsUseLinearIntensity ? sun.color.linear * sun.intensity : (sun.color * sun.intensity).linear;
                g.sunColor = new Vector4(c.r, c.g, c.b, lit ? 1f : 0f);
            }
            else { g.sunDir = new Vector4(0f, 1f, 0f, rad); g.sunColor = Vector4.zero; }

            RtCalibMaps.Row row = RtCalibMaps.Current;
            Vector4[] sh = RtAmbient.SkySh;   // was RtAmbient.Sh (= SkySh while the setting is off)
            g.shAr = sh[0]; g.shAg = sh[1]; g.shAb = sh[2]; g.shBr = sh[3]; g.shBg = sh[4]; g.shBb = sh[5]; g.shC = sh[6];
            if (row.ZeroSh) { g.shAr = g.shAg = g.shAb = g.shBr = g.shBg = g.shBb = Vector4.zero; g.shC = new Vector4(0f, 0f, 0f, 1f); }

            _frameIndex++;
            g.size = new RtUInt4 { x = (uint)w, y = (uint)h, z = (uint)w /* no checkerboard in view 1 */, w = _frameIndex };
            g.mode = new RtUInt4
            {
                x = ShaderFlags(f),
                y = (uint)Mathf.Clamp(RtFrame.I(RtConfig.DebugView, 0), 0, RtConfig.DebugViewCount - 1),   // native keeps 1..10, 12, 13
                z = _frameIndex & 1u,
                w = RtPack.Seed(_frameIndex ^ 0x5C09E000u),   // own sequence: not the main view's seed of the same index
            };
            g.knobs = new RtUInt4
            {
                x = (uint)Mathf.Clamp(RtFrame.I(RtConfig.GiRays, 1), 1, 4),
                y = (uint)Mathf.Clamp(RtFrame.I(RtConfig.AoRays, 0), 0, 8),
                z = (uint)RtSunLook.BlitMode(),   // the scope view keeps MULTIPLY (no select)
                w = RtCamera.BouncesBits(row.OneBounce ? 1 : RtScope.BouncesNow),
            };
            g.jitter = RtPack.JitterFromMatrices(projJ, projN, w, h, RtFrame.B(RtConfig.JitterFlipX, false), RtFrame.B(RtConfig.JitterFlipY, false));
            g.trace = new Vector4(RtFrame.F(RtConfig.GiMaxRay, 200f), RtFrame.F(RtConfig.SunMaxRay, 500f),
                                  RtFrame.F(RtConfig.NormalBias, 0.02f), RtFrame.F(RtConfig.BiasPerMeter, 0.001f));
            g.gi = new Vector4(RtFrame.F(RtConfig.GiStrength, 1f), RtFrame.F(RtConfig.AoRadius, 1f),
                               RtPresets.AoStrengthNow(OwnHbaoOn(cam)), RtFrame.F(RtConfig.SkyScale, 1f) * row.SkyMiss);
            g.gi2 = new Vector4(RtFrame.F(RtConfig.HitSkyScale, 1f) * RtCalibMaps.HitSkyFactor(), RtFrame.F(RtConfig.GiMaxDistance, 300f),
                                RtFrame.F(RtConfig.MaxRadiance, 4f), RtFrame.F(RtConfig.FadeWidth, 50f));
            g.sun = new Vector4(RtFrame.F(RtConfig.SunAtHitScale, 1f), Mathf.Clamp01(RtFrame.F(RtConfig.SunShadowStrength, 1f)),
                                RtFrame.F(RtConfig.RayTMin, 0.03f), RtFrame.F(RtConfig.UseMaterialOcclusion, 0f) > 0.5f ? 1f : 0f);
            // lamps: the main view's last submitted rows, read only (never written by view 1)
            g.lights = new RtUInt4
            {
                x = (f & RtNative.FfLights) != 0 ? (uint)RtFrame.LastLampCount : 0u,
                y = (uint)Mathf.Clamp(RtFrame.I(RtLampsConfig.SamplesPerHit, 1), 1, 2),
                z = (uint)((RtFrame.LastSubmittedSlot & 3) * RtNative.MaxLights),
                w = 0u,
            };
            g.lamp = new Vector4(RtFrame.F(RtLampsConfig.LampStrength, 1f), 0.05f, RtFrame.F(RtLampsConfig.MaxRadiance, 8f),
                                 Mathf.Clamp01(RtFrame.F(RtLampsConfig.IndoorFactor, 0.2f)));
            RtRays.FillConstants(ref g);   // masks, leaf / glass bits, foliage (pure config reads)
            g.ray.z &= 0xFFFFu;
            g.dyn = new Vector4(0f, 0f, 0f, RtScope.Scale);   // dyn.w = the GI resolution scale of view 1; no TLAS requests from the scope
            RtGameMatch.FillConstants(ref g, true);   // reserved1 = game match; reserved0 = (indoor blend, 0, 0, 0); scope = Game look (no character mask)
            g.reserved0.y = g.reserved0.z = g.reserved0.w = 0u;

            _history.Commit(w2c, w2v, pos);   // this frame is the next frame's previous one
        }

        /// <summary>True when THIS camera runs the game's SSAO (HBAO) image effect; it darkens after our composite only on the
        /// camera that carries it. The optic camera prefab has none, so the scope normally uses
        /// "AO strength"; one that gets an HBAO at run time switches to "AO strength with game SSAO" like the main view.
        /// GetComponent only when the camera changes; one log line on the first frame and on every change. No allocation otherwise.</summary>
        private bool OwnHbaoOn(Camera cam)
        {
            if (!ReferenceEquals(cam, _hbaoOf)) { _hbaoOf = cam; _hbao = cam != null ? cam.GetComponent<HBAO>() : null; _hbaoSaid = false; }
            bool on = _hbao != null && _hbao.isActiveAndEnabled;
            if (!_hbaoSaid || on != _hbaoWas)
            {
                _hbaoSaid = true;
                RtModule.Log("[scope] optic camera SSAO (HBAO) " + (on ? "on: AO strength = 'AO strength with game SSAO'" : (_hbao == null ? "absent" : "off") + ": AO strength = 'AO strength'")
                             + " " + RtPresets.AoStrengthNow(on).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            }
            _hbaoWas = on;
            return on;
        }

        /// RT_CF_* of view 1: the main view's shader flags without checkerboard / reflections / first-person motion fix, with SUN, GI,
        /// LAMPS and INDOOR from this frame's view-1 flags (native sets RT_CF_VIEW_SCOPE itself).
        internal static uint ShaderFlags(uint f)
        {
            uint cf = RtConfig.ShaderFlags() & ~(RtNative.CfCheckerboard | RtNative.CfRefl | RtNative.CfFpMotion | RtNative.CfSun | RtNative.CfGi
                                                  | RtNative.CfLamps | RtNative.CfIndoor | RtNative.CfViewScope);
            if ((f & RtNative.FfSun) != 0) cf |= RtNative.CfSun;
            if ((f & RtNative.FfGi) != 0) cf |= RtNative.CfGi;
            if ((f & RtNative.FfLights) != 0) cf |= RtNative.CfLamps;
            if ((f & RtNative.FfIndoor) != 0 && (RtFrame.F(RtLampsConfig.IndoorFactor, 0.2f) > 0f || RtGameMatch.On)) cf |= RtNative.CfIndoor;
            return cf;
        }

        // ------------------------------------------------------------------------------------------------ command buffers
        private void RecordIn(int slot)
        {
            CommandBuffer b = _cbIn;
            b.Clear();
            b.Blit(BuiltinRenderTextureType.ResolvedDepth, RtScope.DepthRT);
            if (RtScope.ExtGb)
            {
                b.CopyTexture(BuiltinRenderTextureType.GBuffer0, RtScope.Gb0Ext);
                b.CopyTexture(BuiltinRenderTextureType.GBuffer1, RtScope.Gb1Ext);
            }
            else
            {
                b.CopyTexture(BuiltinRenderTextureType.GBuffer0, RtScope.Gb0RT);
                b.CopyTexture(BuiltinRenderTextureType.GBuffer1, RtScope.Gb1RT);
            }
            b.CopyTexture(BuiltinRenderTextureType.GBuffer2, RtScope.Gb2RT);
            b.IssuePluginEventAndData(RtHost.EventFunc, RtNative.EventViewBegin, (IntPtr)((RtNative.ViewScope << 8) | slot));
            b.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
        }

        private void RecordOut(int slot)
        {
            CommandBuffer b = _cbOut;
            b.Clear();
            RenderTexture far = _sunThisFrame ? RtScope.FarShadowMaskOptic() : null;   // EFT's optic distant-shadow mask, same size only
            if (far != null)
            {
                int mode = RtSunLook.BlitMode();
                if (mode == 1) b.Blit(RtScope.SunApplyTex, far, RtFrame.MulMat);
                else if (mode == 2) b.Blit(RtScope.SunApplyTex, far);
            }
            RtLamps.RecordScopeIndoorCopy(b, Cam, _w, _h);
            b.Blit(BuiltinRenderTextureType.CameraTarget, RtScope.ColorRT);
            b.IssuePluginEventAndData(RtHost.EventFunc, RtNative.EventViewEnd, (IntPtr)((RtNative.ViewScope << 8) | slot));
            b.Blit(RtScope.ColorRT, BuiltinRenderTextureType.CameraTarget);
            b.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
        }

        private void SetCamAttached(bool on)
        {
            if (on == _camAttached || Cam == null) return;
            if (on)
            {
                Cam.AddCommandBuffer(EvIn, _cbIn);
                Cam.AddCommandBuffer(EvOut, _cbOut);
                Cam.depthTextureMode |= DepthTextureMode.Depth;
            }
            else
            {
                Cam.RemoveCommandBuffer(EvIn, _cbIn);
                Cam.RemoveCommandBuffer(EvOut, _cbOut);
                if (_ambZeroed) { RtAmbient.Release(); _ambZeroed = false; }
            }
            _camAttached = on;
            _inOrder.Invalidate();
        }
    }

    // 1.4: is the optic picture on screen this frame? The optic camera renders whenever an OpticSight is
    // enabled (aiming, and for sights whose mode keeps the optic on at the hip: ScopePrefabCache.CurrentModIgnoreOpticsForCameraPlane),
    // also while the weapon has turned away and the lens has left the screen. Then nobody sees the scope picture, and the
    // scope's ray-traced view (RtScopeCamera) and FSR 4 in scopes (Redstone.Fsr.ScopeFsr) skip their work (the game's own scope
    // rendering and TAA still run, as without them). Decided once per frame, at the first ask (the optic camera's OnPreCull or its
    // PPv2 render, both after LateUpdate, so the FPS camera and the lens are where this frame draws them):
    //   the lens renderer's world bounds through the FPS camera's projection; "off" = all 8 corners behind the camera, or the
    //   corners' screen box more than Margin (a quarter of the screen) beyond one edge. A box that straddles the camera plane,
    //   a missing lens / FPS camera or empty bounds count as on screen.
    //   Hysteresis: off only after OffFrames frames in a row (no flicker); on again at the first frame the lens is near the screen,
    //   so the histories (RR, FSR 4) restart while the lens is still outside the picture.
    // No GC allocation per frame; one log line per change (at most MaxLines per session).
    internal static class RtScopeLens
    {
        internal const float Margin = 0.25f;     // viewport units beyond each screen edge that still count as on screen
        internal const int OffFrames = 8;        // consecutive off-screen frames before the scope work pauses
        private const int MaxLines = 40;

        private static int _frame = -1, _offRun, _lines;
        private static bool _onScreen = true;
        internal static int SkippedFrames;       // frames the scope work paused (RtHitch's [stats] window reads and resets it)

        /// <summary>True = the scope picture may be visible this frame (do the scope work); false = paused (lens off screen).</summary>
        internal static bool OnScreen()
        {
            int f = Time.frameCount;
            if (f == _frame) return _onScreen;
            _frame = f;
            bool off;
            try { off = LensOffNow(); }
            catch (Exception) { off = false; }
            _offRun = off ? _offRun + 1 : 0;
            bool on = _offRun < OffFrames;
            if (on != _onScreen)
            {
                _onScreen = on;
                if (_lines < MaxLines)
                {
                    _lines++;
                    RtModule.Log(on ? "[scope] lens back near the screen: scope ray tracing / FSR 4 in scopes resume (frame " + f + ")"
                                    : "[scope] lens off the screen for " + OffFrames + " frames: scope ray tracing / FSR 4 in scopes paused (frame " + f + ")");
                }
            }
            if (!on) SkippedFrames++;
            return on;
        }

        private static bool LensOffNow()
        {
            if (!EFT.CameraControl.CameraManager.Exist) return false;
            EFT.CameraControl.CameraManager cm = EFT.CameraControl.CameraManager.Instance;
            OpticSight sight = cm.OpticCameraManager != null ? cm.OpticCameraManager.CurrentOpticSight : null;
            Renderer lens = sight != null ? sight.LensRenderer : null;
            Camera fps = cm.Camera;
            if (lens == null || fps == null) return false;
            Bounds b = lens.bounds;
            if (b.extents.sqrMagnitude <= 0f) return false;   // an inactive renderer reports empty bounds: unknown = on screen
            Matrix4x4 vp = fps.projectionMatrix * fps.worldToCameraMatrix;
            return OffScreen(vp, b.center, b.extents, Margin);
        }

        /// <summary>Pure rule (offline test): true when the box (centre c, half size e) is entirely behind the camera of `vp`
        /// (projection * worldToCamera, OpenGL convention: clip w = distance in front) or its screen box lies more than `margin`
        /// viewport units beyond one edge. A box that straddles the camera plane counts as on screen.</summary>
        internal static bool OffScreen(Matrix4x4 vp, Vector3 c, Vector3 e, float margin)
        {
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            int behind = 0;
            for (int i = 0; i < 8; i++)
            {
                Vector4 p = new Vector4(c.x + ((i & 1) != 0 ? e.x : -e.x), c.y + ((i & 2) != 0 ? e.y : -e.y), c.z + ((i & 4) != 0 ? e.z : -e.z), 1f);
                Vector4 h = vp * p;
                if (h.w <= 1e-4f) { behind++; continue; }
                float x = h.x / h.w, y = h.y / h.w;   // NDC -1..1 = viewport 0..1
                if (x < minX) minX = x; if (x > maxX) maxX = x;
                if (y < minY) minY = y; if (y > maxY) maxY = y;
            }
            if (behind == 8) return true;
            if (behind > 0) return false;
            float lim = 1f + 2f * margin;   // viewport margin m = NDC 2m beyond +-1
            return maxX < -lim || minX > lim || maxY < -lim || minY > lim;
        }

        /// <summary>New raid: the log budget starts again (the state follows the next frame by itself).</summary>
        internal static void ResetRaid() { _lines = 0; }
    }
}
