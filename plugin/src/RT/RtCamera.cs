// The component on the game's "FPS Camera" (RtFrame adds it). Per frame:
//   OnPreCull   : decide this frame (RtFrame.Ready, size = prewarmed size); record E2 and put it on the sun light at
//                 LightEvent.AfterScreenspaceMask (a light's buffers are collected when the camera culls - EFT's
//                 ContactShadows uses the same pattern, adding its buffer here and removing it in OnPreRender; a light buffer
//                 runs for every camera that renders the light, so it is on the light only during this camera's culling and
//                 scopes never see it).
//   OnPreRender : take the light buffer off again; fill RtFrameParams (matrices, jitter, sun, SH, knobs) -> RtSubmitFrame(slot);
//                 re-record E1 (BeforeLighting; RtInputOrderGuard keeps it after the game's decal and "Stencil Shadow"
//                 buffers) and E3 (AfterLighting); zero the game's SH ambient for this camera only (RtAmbient).
//                 The game's SSAO (HBAO) is an image effect after the lighting, not a buffer in any event: there is no order
//                 to keep against it (its double darkening is handled by "AO strength with game SSAO", RtPresets.AoStrengthNow).
//   OnPostRender: restore the ambient; light buffer off (safety).
// Command buffers (data = slot = Time.frameCount & 3):
//   E1 "SPT-Redstone RT inputs"    (camera BeforeLighting): Blit ResolvedDepth -> Depth RFloat RT; [GBuffer2 copy +
//        the G-buffer fix-up of GBuffer1 (RtFixup.Record)]; CopyTexture GBuffer0/1 -> shared
//        (or owned RTs); CopyTexture GBuffer2 -> owned RT; IssuePluginEventAndData(FRAME_BEGIN); SetRenderTarget(CameraTarget)
//   E2 "SPT-Redstone RT sun"       (sun light AfterScreenspaceMask): IssuePluginEventAndData(SUN_WAIT); Blit SunApply -> CurrentActive
//        (MULTIPLY: UI/Default material, alpha blend; REPLACE: plain copy). The active target stays the mask.
//   E4 "SPT-Redstone RT area shadows" (camera BeforeForwardAlpha, first; area-light shadows, RtAreaShadows): Blit CameraTarget -> Colour RT;
//        IssuePluginEventAndData(AREA_APPLY); Blit Colour RT -> CameraTarget; only on frames with area records.
//   E3 "SPT-Redstone RT composite" (camera AfterLighting): [sun active and EFT has a distant mask: Blit SunApply -> _shadowMaskFull];
//        Blit CameraTarget -> Colour RT; IssuePluginEventAndData(FRAME_END) (native: copy in, composite, wait, copy out);
//        [light shafts, lamps and / or sun: Blit RT_SHARED_SHAFTS -> the game's volume buffer with Hidden/BlitAdd (RtShafts)];
//        Blit Colour RT -> CameraTarget
// 1.4:
//   - RtFrameExt.Submit(slot) right after a successful RtSubmitFrame (the frame extension block of the same ring slot).
//   - "Winter snow sees ray-traced sun shadows" (default off): the game's ShadowMaskExtractor copies the sun's screen-space
//     mask into _SnowShadowMask (read by "EFT/Snow Sparkling") with a buffer it adds to
//     the sun once in Awake, so it ran before E2. In OnPreCull, after E2 is put on the light, its buffer is removed and added
//     again: it then copies the mask with the ray-traced shadow in it.
//   - "Test: first-person motion from the game hands mask" (RT: Test, default off; RtStencilMask below): in E1, before
//     FRAME_BEGIN, a full-screen quad tested against the game's stencil (_StencilType in bits 0..1: 1 characters, 2 hands) draws
//     0.5 / 1 into an owned R8 with the G-buffer's depth-stencil bound, copied to RT_SHARED_STENCIL; RT_FF_STENCIL and
//     RT_EXT_STENCIL_FP_MOTION that frame.
//   - E1 leaves out the GBuffer1 copy (and texGBuffer1 is NULL) on frames where nothing reads GBuffer1: no reflection
//     rays, no specular occlusion, no light-shadow rows (exact or stochastic), no area-light records - and only with a DLL that
//     announces "gb1-optional" (its prepare pass then does not need GBuffer1 either; RtGb1.Needed).
// 1.4 (stats path only): PreRender keeps the [stats] window's slowest prerender split into its parts
//   (AppendPreStats, called by RtHitch.AppendStats: prerender_max_ms / prerender_max_part).
// Every callback is guarded: an exception switches RT off (RtModule.Fault) and never reaches the game. No GC allocations per frame.
using System;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace ToastRT
{
    internal sealed class RtCamera : MonoBehaviour
    {
        internal Camera Cam;
        internal bool Ready;                 // set by RtFrame.Tick each frame (false = record nothing)

        private CommandBuffer _cbIn, _cbSun, _cbOut;
        private bool _camAttached;
        private readonly RtLightHook _sunHook = new RtLightHook(LightEvent.AfterScreenspaceMask);   // _cbSun on the sun light, this camera's culling only
        private bool _frameOk, _sunThisFrame, _ambZeroed;
        private bool _sunLit;                // RtFrame.SunLit decided once in OnPreCull; the E2 hook and sunColor.w both use it
        private int _frameSlot;
        private bool _stencilThisFrame, _gb1Skip;   // 1.4: decided in Fill, recorded in RecordIn
        private bool _sunMaskThisFrame;             // E2 copies the sun's final mask (RT_FF_SUN_MASK)
        private Matrix4x4 _vpGpu;                   // 1.4: this frame's GPU view-projection (the stencil quad)
        private RtFrameParams _p;
        private RtViewHistory _history;      // the previous submitted frame (reprojection, history resets)
        private uint _frameIndex;
        private readonly RtInputOrderGuard _inOrder = new RtInputOrderGuard("[camera]");   // E1 after the game's G-buffer writers

        private const CameraEvent EvIn = CameraEvent.BeforeLighting, EvOut = CameraEvent.AfterLighting;

        private void Awake()
        {
            if (Cam == null) Cam = GetComponent<Camera>();
            _cbIn = new CommandBuffer { name = "SPT-Redstone RT inputs" };
            _cbSun = new CommandBuffer { name = "SPT-Redstone RT sun" };
            _cbOut = new CommandBuffer { name = "SPT-Redstone RT composite" };
            _p.structSize = 944;   // sizeof(RtFrameParams)
        }

        private void OnDisable() => DetachAll();

        private void OnDestroy()
        {
            DetachAll();
            RtFixup.Release();   // the DLL's fix-up views / shaders and our two textures
            RtSunPbr.Release();  // the mask copy RT and the wrapped texture 13
            _cbIn?.Release(); _cbSun?.Release(); _cbOut?.Release();
            _cbIn = _cbSun = _cbOut = null;
        }

        internal void DetachAll()
        {
            _sunHook.Take();
            try { RtDirect.Reset(); } catch (Exception) { }   // the game's own light shadows back
            try { RtAreaShadows.Reset(); } catch (Exception) { }   // the area-shadow apply buffer off
            try { RtShafts.Reset(); } catch (Exception) { }   // every game volumetric draw is the game's again
            if (_camAttached && Cam != null)
            {
                Cam.RemoveCommandBuffer(EvIn, _cbIn);
                Cam.RemoveCommandBuffer(EvOut, _cbOut);
            }
            _camAttached = false;
            _inOrder.Invalidate();
            if (_ambZeroed) { RtAmbient.Release(); _ambZeroed = false; }
            _history.Forget();
            RtFrame.Drawing = false;
        }

        // ------------------------------------------------------------------------------------------------ OnPreCull
        private void OnPreCull()
        {
            long h = RtHitch.Begin();
            try { PreCull(); }
            catch (Exception e) { Fail("RtCamera.OnPreCull", e); }
            RtHitch.End(h, "camera.precull");
        }

        private void PreCull()
        {
            _sunThisFrame = false;
            _sunMaskThisFrame = false;
            _sunLit = false;
            _sunHook.Take();
            _frameOk = Ready && Cam != null && Cam.pixelWidth == RtFrame.W && Cam.pixelHeight == RtFrame.H
                       && RtFrame.SunApplyTex != null && RtFrame.DepthRT != null && RtHost.EventFunc != IntPtr.Zero;
            if (!_frameOk) return;
            _frameSlot = Time.frameCount & 3;
            RtDirect.SafePreCull(Cam);   // the game's own shadow of the picked lights off for this camera (restored in OnPostRender)
            // Light shafts: this frame's set is decided here, before every OnPreRender (the game's VolumetricLightRenderer.OnPreRender,
            // where the prefixes switch the game's draw of those lamps off, may run before or after ours).
            RtShafts.SafePreCull(Cam);
            RtSunShafts.SafePreCull(Cam);   // sun shafts: after the shared readiness test above; decides this frame's sun row

            Light sun = RtFrame.Sun;
            _sunLit = RtFrame.SunLit(sun);
            int mode = RtSunLook.BlitMode();   // setting 3 = 1 + edges
            bool want = RtFrame.B(RtConfig.Sun, true) && (RtConfig.FrameFlags() & RtNative.FfSun) != 0 && (RtFrame.Ctx & RtNative.FfSun) != 0
                        && mode != 0 && (mode != 1 || RtFrame.MulMat != null)
                        && _sunLit && sun.shadows != LightShadows.None;
            if (!want) return;
            _cbSun.Clear();
            _cbSun.IssuePluginEventAndData(RtHost.EventFunc, RtNative.EventSunWait, (IntPtr)_frameSlot);
            if (mode == 1) _cbSun.Blit(RtFrame.SunApplyTex, BuiltinRenderTextureType.CurrentActive, RtFrame.MulMat);
            else _cbSun.Blit(RtFrame.SunApplyTex, BuiltinRenderTextureType.CurrentActive);
            _sunMaskThisFrame = RtSunPbr.RecordMaskCopy(_cbSun, RtFrame.W, RtFrame.H);   // the final mask -> texture 13
            _sunThisFrame = _sunHook.Put(sun, _cbSun);
            if (!_sunThisFrame) _sunMaskThisFrame = false;
            if (_sunThisFrame) SnowAfterOurs(sun);   // 1.4: "Winter snow sees ray-traced sun shadows"
        }

        // ---- 1.4: the game's snow shadow copy after E2 ---------------------------------------------------------------------------
        internal static ConfigEntry<bool> SnowSeesRt;
        private static HarmonyLib.AccessTools.FieldRef<ShadowMaskExtractor, CommandBuffer> _smeBuffer;
        private static bool _smeTried, _smeTold;
        private Light _smeLight;
        private ShadowMaskExtractor _sme;

        private void SnowAfterOurs(Light sun)
        {
            if (!RtFrame.B(SnowSeesRt, false)) return;
            if (!ReferenceEquals(sun, _smeLight)) { _smeLight = sun; _sme = sun.GetComponent<ShadowMaskExtractor>(); }   // once per light
            if (_sme == null) return;
            if (!_smeTried)
            {
                _smeTried = true;
                try { _smeBuffer = HarmonyLib.AccessTools.FieldRefAccess<ShadowMaskExtractor, CommandBuffer>("_commandBuffer"); }
                catch (Exception e) { RtModule.Log("[camera] winter snow: ShadowMaskExtractor._commandBuffer not found (" + e.Message + "): snow keeps the game's shadow only"); }
            }
            if (_smeBuffer == null) return;
            CommandBuffer cb = _smeBuffer(_sme);
            if (cb == null) return;
            sun.RemoveCommandBuffer(LightEvent.AfterScreenspaceMask, cb);   // by reference: the game's own buffer object
            sun.AddCommandBuffer(LightEvent.AfterScreenspaceMask, cb);      // now after E2: the copy sees the ray-traced shadow
            if (!_smeTold) { _smeTold = true; RtModule.Log("[camera] winter snow: the game's snow shadow copy ('" + cb.name + "') now runs after the ray-traced sun shadow"); }
        }

        // ------------------------------------------------------------------------------------------------ OnPreRender
        private void OnPreRender()
        {
            long h = RtHitch.Begin();
            try { PreRender(); }
            catch (Exception e) { Fail("RtCamera.OnPreRender", e); }
            RtHitch.End(h, "camera.prerender");
        }

        private void PreRender()
        {
            _sunHook.Take();   // culling has taken it; off now so no other camera's culling takes it
            if (!_frameOk || !Ready)
            {
                RtAreaShadows.Detach();   // paused / off: the picture is exactly the game's
                RtShafts.EndFrame();
                SetCamAttached(false);
                RtFrame.Drawing = false;
                return;
            }
            int slot = _frameSlot;
            long p0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Fill(slot);
            long p1 = System.Diagnostics.Stopwatch.GetTimestamp();
            int rc = RtNative.RtSubmitFrame(slot, ref _p);
            long p2 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (rc != RtNative.StatusOk)
            {
                _cbSun.Clear();   // best effort: the light already holds it this frame
                RtAreaShadows.Detach();
                RtShafts.EndFrame();   // no add this frame: the game draws the lamps it has not drawn yet
                SetCamAttached(false);
                RtFrame.Drawing = false;
                if (rc == 22) RtModule.Fault("RtSubmitFrame", new InvalidOperationException("ToastRT.dll rejected RtFrameParams (structSize 944, ABI v3)"));
                return;
            }
            RtFrameExt.Submit(slot);                            // 1.4: the frame extension block of this slot
            long p3 = System.Diagnostics.Stopwatch.GetTimestamp();
            RtLamps.Submit(slot, Cam);
            long p4 = System.Diagnostics.Stopwatch.GetTimestamp();
            RtDynamic.Submit(Cam);                              // lamps, dynamic scene updates
            long p5 = System.Diagnostics.Stopwatch.GetTimestamp();
            RtSkin.Submit(slot, Cam);                           // skinned characters: poses for this ring slot
            long p6 = System.Diagnostics.Stopwatch.GetTimestamp();
            RtReflections.Submit(slot);                         // this slot's reflection record
            long p7 = System.Diagnostics.Stopwatch.GetTimestamp();
            RtCapture.FrameInfo(slot, Cam);   // frame number / times for a running capture (nothing otherwise)
            RecordIn(slot);
            RecordOut(slot);
            SetCamAttached(true);
            _inOrder.Ensure(Cam, _cbIn);                         // E1 after the game's decal / "Stencil Shadow" buffers (re-adds it if not)
            long p8 = System.Diagnostics.Stopwatch.GetTimestamp();
            RtAreaShadows.SafeApply(Cam, slot);                  // second apply point, first buffer at BeforeForwardAlpha
            long p9 = System.Diagnostics.Stopwatch.GetTimestamp();
            // The game's diffuse ambient is replaced only by the GI composite: with GI off (sun only) it stays. rows that keep
            // the game's ambient (hideout, suburbs: our light is only added, RT_CF_MATCH_FRAME) never zero it.
            if ((_p.flags & RtNative.FfGi) != 0 && !RtCalibMaps.Current.KeepGameAmbient) { RtAmbient.Suppress(Cam); _ambZeroed = true; }
            RtFrame.Drawing = true;
            long p10 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (p10 - p0 > _winPreTicks)   // the window's slowest prerender and its parts for [stats] (no allocation)
            {
                _winPreTicks = p10 - p0;
                _winPre[0] = p0; _winPre[1] = p1; _winPre[2] = p2; _winPre[3] = p3; _winPre[4] = p4; _winPre[5] = p5;
                _winPre[6] = p6; _winPre[7] = p7; _winPre[8] = p8; _winPre[9] = p9; _winPre[10] = p10;
            }
            if (_slowPre < SlowPreLines && (p10 - p0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency >= SlowPreMs)   // no allocation otherwise
                SlowPreRender(new[] { p0, p1, p2, p3, p4, p5, p6, p7, p8, p9, p10 });
        }

        // A prerender above SlowPreMs is logged with its parts (at most SlowPreLines lines a session): the first ray-traced frame
        // took 141-178 ms in 1.4 testing and the parts say which call waited.
        private const double SlowPreMs = 12.0;
        private const int SlowPreLines = 12;
        private static int _slowPre;
        private static readonly string[] PreParts = { "fill", "submit", "frame ext", "lamps", "dynamic", "skin", "reflections", "record", "area shadows", "ambient" };

        // Stats path only: the [stats] window's slowest prerender, split as SlowPreRender splits it, so the
        // camera.prerender window maxima (0.4-3.5 ms measured in a raid) name the call that took the time.
        private static readonly long[] _winPre = new long[11];
        private static long _winPreTicks;

        /// <summary>" prerender_max_ms=<ms> prerender_max_part=<part>:<ms>" for the window, then reset (RtHitch.AppendStats).</summary>
        internal static void AppendPreStats(System.Text.StringBuilder sb)
        {
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (_winPreTicks <= 0) { sb.Append(" prerender_max_ms=- prerender_max_part=-"); return; }
            int big = 0;
            for (int i = 1; i + 1 < _winPre.Length && i < PreParts.Length; i++)
                if (_winPre[i + 1] - _winPre[i] > _winPre[big + 1] - _winPre[big]) big = i;
            sb.Append(" prerender_max_ms=").Append((_winPreTicks * f).ToString("F2", inv))
              .Append(" prerender_max_part=").Append(PreParts[big].Replace(' ', '_')).Append(':')
              .Append(((_winPre[big + 1] - _winPre[big]) * f).ToString("F2", inv));
            _winPreTicks = 0;
        }

        private static void SlowPreRender(long[] t)
        {
            double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            double all = (t[t.Length - 1] - t[0]) * f;
            if (all < SlowPreMs || _slowPre >= SlowPreLines) return;
            _slowPre++;
            var sb = new System.Text.StringBuilder(256);
            sb.Append("[camera] slow prerender (frame ").Append(Time.frameCount).Append("): ").Append(all.ToString("F1")).Append(" ms:");
            for (int i = 0; i + 1 < t.Length && i < PreParts.Length; i++)
                sb.Append(i == 0 ? " " : ", ").Append(PreParts[i]).Append(' ').Append(((t[i + 1] - t[i]) * f).ToString("F1"));
            RtModule.Log(sb.ToString());
        }

        // ------------------------------------------------------------------------------------------------ OnPostRender
        private void OnPostRender()
        {
            try
            {
                _sunHook.Take();
                RtDirect.SafeRestore();   // the game's own light shadows back
                RtShafts.EndFrame();      // the game draws every light shaft again (scopes, the next frame until its OnPreCull)
                if (_ambZeroed) { RtAmbient.Release(); _ambZeroed = false; }
            }
            catch (Exception e) { Fail("RtCamera.OnPostRender", e); }
        }

        private void Fail(string where, Exception e)
        {
            try { RtFrame.Detach(); } catch (Exception) { }
            RtModule.Fault(where, e);
        }

        // ------------------------------------------------------------------------------------------------ params
        /// <summary>"Bounces" -> RtFrameConstants.knobs.w (ToastRT.h RT_GI_BOUNCES_SHIFT = 8, max 4). One bounce sends 0, the
        /// native default.</summary>
        internal static uint BouncesBits(int bounces)
        {
            int b = Mathf.Clamp(bounces, 1, 4);
            return b > 1 ? (uint)b << 8 : 0u;
        }

        private void Fill(int slot)
        {
            Camera cam = Cam;
            int w = RtFrame.W, h = RtFrame.H;
            Matrix4x4 w2v = cam.worldToCameraMatrix;
            Matrix4x4 projJ = cam.projectionMatrix, projN = cam.nonJitteredProjectionMatrix;
            Matrix4x4 v2c = GL.GetGPUProjectionMatrix(projN, true);
            Matrix4x4 w2c = v2c * w2v;
            Vector3 pos = cam.transform.position;

            bool reset = RtFrame.ConsumeReset() || !_history.Known || _history.Teleported(pos);
            if (reset) _history.Commit(w2c, w2v, pos);   // a reset frame has no motion

            uint settings = RtConfig.FrameFlags();
            _p.structSize = 944;   // sizeof(RtFrameParams)
            _p.flags = RtPack.Flags(settings, RtFrame.Ctx, reset, _sunThisFrame);
            _stencilThisFrame = RtStencilMask.Ready(w, h);   // 1.4 (hands mask): RT_SHARED_STENCIL written in E1 this frame
            if (_stencilThisFrame) _p.flags |= RtNative.FfStencil; else _p.flags &= ~RtNative.FfStencil;
            RtFrameExt.Set(RtNative.ExtStencilFpMotion, _stencilThisFrame && RtFrame.B(RtStencilMask.Test, false));   // the mask may be drawn for a capture only
            RtGameMatch.GuardThisFrame = _stencilThisFrame;
            RtFrameExt.Set(RtNative.ExtLookGuard, _stencilThisFrame && RtGameMatch.WantsStencil);
            if (_sunMaskThisFrame) _p.flags |= RtSunPbr.FfSunMask; else _p.flags &= ~RtSunPbr.FfSunMask;
            RtSunPbr.Frame(RtFrame.Sun, _sunMaskThisFrame);                                                           // the tail words
            _vpGpu = GL.GetGPUProjectionMatrix(projJ, true) * w2v;
            _p.width = (uint)w;
            _p.height = (uint)h;
            _p.texDepth = RtFrame.DepthPtr;
            _p.texGBuffer0 = RtFrame.ExtGb ? IntPtr.Zero : RtFrame.Gb0Ptr;
            _p.texGBuffer1 = RtFrame.ExtGb ? IntPtr.Zero : RtFrame.Gb1Ptr;
            _p.texGBuffer2 = RtFrame.Gb2Ptr;
            _p.texColor = RtFrame.ColorPtr;
            _p.texIndoor = RtLamps.IndoorPtr;   // IntPtr.Zero when the indoor mask is not used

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
            bool lit = _sunLit && sun != null;   // the sun-apply and GI sun terms need w = 1 when lit (the OnPreCull decision)
            float rad = RtSunLook.RadiusRad(cam);   // the setting, grown by haze
            if (sun != null)
            {
                Vector3 d = -sun.transform.forward;
                g.sunDir = new Vector4(d.x, d.y, d.z, rad);
                // Linear _LightColor (the GI kernel works in linear space; the composite gamma-encodes): linear-intensity pipelines
                // multiply after linearising; a gamma project (EFT) lights with color x intensity as given, whose linear value is
                // (c x i).linear
                Color c = GraphicsSettings.lightsUseLinearIntensity ? sun.color.linear * sun.intensity : (sun.color * sun.intensity).linear;
                g.sunColor = new Vector4(c.r, c.g, c.b, lit ? 1f : 0f);
            }
            else
            {
                g.sunDir = new Vector4(0f, 1f, 0f, rad);
                g.sunColor = Vector4.zero;
            }
            RtFrame.SentSunW = g.sunColor.w;
            RtFrame.SentFrame = Time.frameCount;

            RtCalibMaps.Row row = RtCalibMaps.Current;   // per-map calibration (hideout / suburbs rows)
            Vector4[] sh = RtAmbient.SkySh;   // was RtAmbient.Sh (= SkySh while the setting is off)
            g.shAr = sh[0]; g.shAg = sh[1]; g.shAb = sh[2]; g.shBr = sh[3]; g.shBg = sh[4]; g.shBb = sh[5]; g.shC = sh[6];
            if (row.ZeroSh) { g.shAr = g.shAg = g.shAb = g.shBr = g.shBg = g.shBb = Vector4.zero; g.shC = new Vector4(0f, 0f, 0f, 1f); }   // no (stale) sky

            bool cb = (_p.flags & RtNative.FfCheckerboard) != 0;
            _frameIndex++;
            g.size = new RtUInt4 { x = (uint)w, y = (uint)h, z = RtPack.TraceWidth((uint)w, cb), w = _frameIndex };
            g.mode = new RtUInt4
            {
                x = RtConfig.ShaderFlags(),
                y = (uint)Mathf.Clamp(RtFrame.I(RtConfig.DebugView, 0), 0, RtConfig.DebugViewCount - 1),
                z = _frameIndex & 1u,
                w = RtPack.Seed(_frameIndex),
            };
            g.knobs = new RtUInt4
            {
                x = (uint)Mathf.Clamp(RtWeatherBoost.Gi(RtFrame.I(RtConfig.GiRays, 1)), 1, 4),   // 1.5.3: Overcast: more rays
                y = (uint)Mathf.Clamp(RtWeatherBoost.Ao(RtFrame.I(RtConfig.AoRays, 0)), 0, 8),
                z = RtSunLook.Word(cam),   // RT_SUNAPPLY_* + the select model
                // ToastRT.h RT_GI_BOUNCES_SHIFT. Underground maps (The Lab) always use one bounce: the game-match bound is off
                // there (RtCalibMaps) and the look was calibrated with one bounce; an extra bounce adds roughly 35-45 % more lamp
                // light in a closed lamp-lit room, more than the allowed deviation from the game's look.
                w = BouncesBits(row.OneBounce ? 1 : RtFrame.I(RtConfig.GiBounces, 1)),
            };
            g.jitter = RtPack.Jitter(TemporalAntialiasing.jitterPixelSpace, RtPack.IsJittered(projJ, projN), w, h,
                                     RtFrame.B(RtConfig.JitterFlipX, false), RtFrame.B(RtConfig.JitterFlipY, false));
            g.trace = new Vector4(RtFrame.F(RtConfig.GiMaxRay, 200f), RtFrame.F(RtConfig.SunMaxRay, 500f),
                                  RtFrame.F(RtConfig.NormalBias, 0.02f), RtFrame.F(RtConfig.BiasPerMeter, 0.001f));
            g.gi = new Vector4(RtFrame.F(RtConfig.GiStrength, 1f), RtFrame.F(RtConfig.AoRadius, 1f),
                               RtPresets.AoStrengthNow(RtNotices.HbaoOn) /* depends on the game's SSAO state */, RtFrame.F(RtConfig.SkyScale, 1f) * row.SkyMiss /* hideout rows */);
            g.gi2 = new Vector4(RtFrame.F(RtConfig.HitSkyScale, 1f) * RtCalibMaps.HitSkyFactor() /* per-map factor */, RtFrame.F(RtConfig.GiMaxDistance, 300f),
                                RtFrame.F(RtConfig.MaxRadiance, 4f), RtFrame.F(RtConfig.FadeWidth, 50f));
            g.sun = new Vector4(RtFrame.F(RtConfig.SunAtHitScale, 1f), Mathf.Clamp01(RtFrame.F(RtConfig.SunShadowStrength, 1f)),
                                RtFrame.F(RtConfig.RayTMin, 0.03f), RtFrame.F(RtConfig.UseMaterialOcclusion, 0f) > 0.5f ? 1f : 0f);
            RtLamps.FillConstants(ref g, slot); RtRays.FillConstants(ref g); RtDynamic.FillConstants(ref g);   // members at offsets 752..864
            RtDenoiserRes.FillConstants(ref g);   // dyn.w = denoiser resolution scale (0 = full)
            RtGameMatch.FillConstants(ref g);   // reserved1 = game match (strength 0 = off)
            RtDynamicLights.FillHint(ref g);    // reserved0.y/z = history-reset hint rows (after RtGameMatch, which writes reserved0)
            RtAreaShadows.SafePrepare(cam);   // this frame's area records (before the direct rows: they rank above the stochastic tier in the row budget)
            RtDirect.SafeFill(ref g);   // light-shadow rows after the hint rows: reserved0.w exact, lights.w bits 8..27 stochastic (RtLamps.Submit appends them)
            RtAreaShadows.SafeFill(ref g);    // records after the budget, reserved0.z bits 16..31 (after FillHint, which assigns z)
            if (RtAreaShadows.RecordCount > 0) _p.flags |= RtNative.FfLights;   // the native reads the rows also with lamp bounce off
            RtShafts.SafeFill(ref g);   // light-shaft rows last (the space left), knobs.w bits 12..31 ORed onto the bounces
            // sun shafts: after RtDynamicLights.FillHint (assigns reserved0.z), RtAreaShadows.SafeFill (bits 16..31, 8..15 = 0) and
            // RtShafts.SafeFill: lights.w bit 29, reserved0.z bits 8..15 ORed in, knobs.w bits 20..21 = the volume buffer's resolution
            RtSunShafts.SafeFill(ref g);
            RtShafts.FillMerge(ref g);   // shafts-merge: lights.w bit 30 on frames whose add goes through the native merge
            if (RtSunShafts.RowSent) _p.flags |= RtNative.FfLights;   // the native reads the rows also with lamp bounce off

            // 1.4: GBuffer1 only when something reads it this frame (and the DLL can do without it)
            bool rays = (_p.flags & RtNative.FfRefl) != 0 && (g.mode.x & RtNative.CfRefl) != 0 && !RtCalibMaps.Current.NoReflections;
            _gb1Skip = !RtGb1.Needed(RtHost.HasNativeFeature(RtGb1.Feature), rays, RtReflections.SpecOccWanted, (int)g.reserved0.w, RtDirect.ManyCount, RtAreaShadows.RecordCount)
                       && !RtSunPbr.NeedsGb1;   // the sun relight reads F0 / smoothness
            if (_gb1Skip) _p.texGBuffer1 = IntPtr.Zero;   // owned-RT path: no native copy either (ExtGb path: NULL already)

            _history.Commit(w2c, w2v, pos);   // this frame is the next frame's previous one
        }

        // ------------------------------------------------------------------------------------------------ command buffers
        private void RecordIn(int slot)
        {
            CommandBuffer b = _cbIn;
            b.Clear();
            b.Blit(BuiltinRenderTextureType.ResolvedDepth, RtFrame.DepthRT);
            bool fixedGb2 = RtFixup.Record(b, slot, Cam, _p.gpu.clipToViewJittered, _p.gpu.worldToView);   // GBuffer2 copy + GBuffer1 fix-up, before every reader below
            if (RtFrame.ExtGb)
            {
                b.CopyTexture(BuiltinRenderTextureType.GBuffer0, RtFrame.Gb0Ext);
                if (!_gb1Skip) b.CopyTexture(BuiltinRenderTextureType.GBuffer1, RtFrame.Gb1Ext);   // 1.4: optional GBuffer1
            }
            else
            {
                b.CopyTexture(BuiltinRenderTextureType.GBuffer0, RtFrame.Gb0RT);
                if (!_gb1Skip) b.CopyTexture(BuiltinRenderTextureType.GBuffer1, RtFrame.Gb1RT);    // 1.4: optional GBuffer1
            }
            if (!fixedGb2) b.CopyTexture(BuiltinRenderTextureType.GBuffer2, RtFrame.Gb2RT);   // "if": the fix-up copied it already
            if (_stencilThisFrame) RtStencilMask.Record(b, _vpGpu);   // 1.4 (hands mask): RT_SHARED_STENCIL before FRAME_BEGIN reads it
            b.IssuePluginEventAndData(RtHost.EventFunc, RtNative.EventFrameBegin, (IntPtr)slot);
            b.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);   // the camera's own target again for the game's lighting
        }

        private void RecordOut(int slot)
        {
            CommandBuffer b = _cbOut;
            b.Clear();
            // EFT's distant-shadow mask: here rather than at E2, so the sun mask stays the active target for the light's
            // other AfterScreenspaceMask buffers (ContactShadows, ShadowMaskExtractor). Its readers come after the lighting.
            RenderTexture far = RtFrame.FarShadowMask;
            if (_sunThisFrame && far != null)
            {
                int mode = RtSunLook.BlitMode();
                if (mode == 1) b.Blit(RtFrame.SunApplyTex, far, RtFrame.MulMat);
                else if (mode == 2) b.Blit(RtFrame.SunApplyTex, far);
            }
            // The FPS camera's own AmbientLight indoor texture (by reference, re-read every frame) -> RT_SHARED_INDOOR, at the
            // start of E3 where it is final. Blit, not CopyTexture, because the formats differ.
            RtLamps.RecordIndoorCopy(b);
            b.Blit(BuiltinRenderTextureType.CameraTarget, RtFrame.ColorRT);
            RtShafts.RecordPreEnd(b);   // shafts-merge: the game's volume buffer -> RT_SHARED_SHAFTS_GAME, before the native merge
            b.IssuePluginEventAndData(RtHost.EventFunc, RtNative.EventFrameEnd, (IntPtr)slot);
            // Light shafts: RT_SHARED_SHAFTS added into the game's volume buffer (Hidden/BlitAdd), before its blur and composite
            // at BeforeImageEffects. Nothing is recorded on frames without lamp-shaft rows or the sun-shaft row.
            RtShafts.RecordAdd(b);
            b.Blit(RtFrame.ColorRT, BuiltinRenderTextureType.CameraTarget);
            // Every buffer of ours ends with colour + depth bound again (the Blit leaves colour only; the game's buffers after
            // ours draw into whatever is active).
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
                RtAreaShadows.Detach();   // area-light shadows
                if (_ambZeroed) { RtAmbient.Release(); _ambZeroed = false; }
            }
            _camAttached = on;
            _inOrder.Invalidate();
        }
    }

    /// <summary>1.4: does this frame need the GBuffer1 copy? Pure (tested offline). Readers of GBuffer1 on the native side
    /// (ToastRT shaders, current tree): prepare.hlsl (RR normals roughness, specular albedo), trace_refl.hlsl / Refl.hlsli
    /// (reflections, specular occlusion), Lights.hlsli + trace_direct.hlsl (light-shadow rows: the game's specular term), area.hlsl
    /// (area-light records). Without the DLL's "gb1-optional" word it is always needed (prepare reads it every frame).</summary>
    internal static class RtGb1
    {
        internal const string Feature = RtNative.FeatureGb1Optional;   // a DLL with this word does not need GBuffer1 in prepare.hlsl on such frames
        internal static bool Needed(bool dllCanSkip, bool reflectionRays, bool specularOcclusion, int exactShadowRows, int stochasticShadowRows, int areaRecords) =>
            !dllCanSkip || reflectionRays || specularOcclusion || exactShadowRows > 0 || stochasticShadowRows > 0 || areaRecords > 0;
    }

    /// <summary>1.4: the game's character / hands stencil as an R8 mask (0 none, 0.5 character, 1 hands) in
    /// RT_SHARED_STENCIL, drawn in E1 (BeforeLighting) with the G-buffer pass's depth-stencil bound. Materials: two UI/Default
    /// instances (the shader the frame code already uses for MULTIPLY; its stencil state is material properties): Equal to 1 / 2
    /// under read mask 3, write mask 0, ZTest Always, colour 0.5 / 1. The quad is drawn in clip space (object-to-world = inverse
    /// view-projection, 1.5x oversize against jitter). Only with the "stencil-mask" and "frame-ext" words and the RT: Test setting.</summary>
    internal static class RtStencilMask
    {
        internal static ConfigEntry<bool> Test;
        private static RenderTexture _r8;
        private static IntPtr _r8Ptr;
        private static Material _chars, _hands;
        private static Mesh _quad;
        private static bool _tried, _failed, _told;

        internal static bool Wanted => !_failed && (RtFrame.B(Test, false) || RtPost.StencilWanted || RtGameMatch.WantsStencil || RtSunPbr.WantsStencil) && RtHost.HasNativeFeature(RtNative.FeatureStencilMask) && RtHost.HasNativeFeature(RtNative.FeatureFrameExt);   // + sheen / leaf glow guard, + capture mask (texture kept ready), + the lighting look's character guard
        /// RT_FF_STENCIL for the PREWARM flags (RtFrame.MainFlags).
        internal static uint PrewarmFlag() => Wanted ? RtNative.FfStencil : 0u;

        /// Everything for this frame's draw exists (prepared set with the bit, shared 12 wrapped, materials, owned R8).
        internal static bool Ready(int w, int h)
        {
            if (!Wanted || (RtFrame.Ctx & RtNative.FfStencil) == 0 || RtFrame.StencilExt == null) return false;
            if (!RtFrame.B(Test, false) && !RtPost.StencilDrawNow && !RtGameMatch.WantsStencil && !RtSunPbr.WantsStencil) return false;   // + RtSunPbr; without the test setting, drawn only while a capture runs or while the lighting look guards characters
            if (!EnsureMaterials()) return false;
            if (!RtFrame.Own(ref _r8, ref _r8Ptr, w, h, RenderTextureFormat.R8, RenderTextureReadWrite.Linear, "SPT-Redstone RT Stencil draw")) return false;
            if (!_told) { _told = true; RtModule.Log("[camera] stencil mask: the game's character / hands stencil -> RT_SHARED_STENCIL " + w + "x" + h + (RtFrame.B(Test, false) ? " (test setting on)" : RtGameMatch.WantsStencil ? " (lighting look: character guard)" : " (frame capture)")); }
            return true;
        }

        internal static void Record(CommandBuffer b, Matrix4x4 viewProjGpu)
        {
            b.SetRenderTarget(_r8, BuiltinRenderTextureType.CameraTarget);   // our R8 + the camera's depth-stencil (the G-buffer pass's)
            b.ClearRenderTarget(false, true, Color.clear);
            Matrix4x4 toWorld = viewProjGpu.inverse;
            b.DrawMesh(_quad, toWorld, _chars, 0, 0);
            b.DrawMesh(_quad, toWorld, _hands, 0, 0);
            b.CopyTexture(_r8, RtFrame.StencilExt);
        }

        private static bool EnsureMaterials()
        {
            if (_chars != null && _hands != null && _quad != null) return true;
            if (_tried) return false;
            _tried = true;
            Shader s = Shader.Find("UI/Default");
            if (s == null) { _failed = true; RtModule.Log("[camera] stencil mask off: shader 'UI/Default' not found"); return false; }
            _chars = Make(s, "SPT-Redstone RT stencil characters", 0.5f, 1);
            _hands = Make(s, "SPT-Redstone RT stencil hands", 1f, 2);
            _quad = Quad(1.5f, 0.5f);
            return true;
        }

        private static Material Make(Shader s, string name, float value, int stencilRef)
        {
            var m = new Material(s) { name = name, hideFlags = HideFlags.HideAndDontSave };
            m.mainTexture = Texture2D.whiteTexture;
            m.SetColor("_Color", new Color(value, value, value, 1f));
            m.SetVector("_TextureSampleAdd", Vector4.zero);
            m.SetVector("_ClipRect", new Vector4(-1e6f, -1e6f, 1e6f, 1e6f));
            m.SetFloat("unity_GUIZTestMode", (float)CompareFunction.Always);
            m.SetFloat("_ColorMask", 15f);
            m.SetFloat("_Stencil", stencilRef);
            m.SetFloat("_StencilComp", (float)CompareFunction.Equal);
            m.SetFloat("_StencilOp", (float)StencilOp.Keep);
            m.SetFloat("_StencilReadMask", 3f);
            m.SetFloat("_StencilWriteMask", 0f);
            return m;
        }

        /// A clip-space quad (x, y in -e..e, z = depth, w = 1) with white vertex colours.
        internal static Mesh Quad(float e, float depth)
        {
            var q = new Mesh { name = "SPT-Redstone RT clip quad", hideFlags = HideFlags.HideAndDontSave };
            q.vertices = new[] { new Vector3(-e, -e, depth), new Vector3(e, -e, depth), new Vector3(e, e, depth), new Vector3(-e, e, depth) };
            q.uv = new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f) };
            q.colors32 = new[] { new Color32(255, 255, 255, 255), new Color32(255, 255, 255, 255), new Color32(255, 255, 255, 255), new Color32(255, 255, 255, 255) };
            q.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            q.bounds = new Bounds(Vector3.zero, Vector3.one * 1e6f);
            return q;
        }
    }

    /// <summary>One plugin command buffer on a light for the culling of one camera only (RtCamera, RtScopeCamera). A light's
    /// buffers run for every camera that renders the light, collected when that camera culls; so the buffer is put on in the
    /// owning camera's OnPreCull and taken off in its OnPreRender (the game's ContactShadows does the same), and no other camera
    /// (scope, reflection probe) ever runs it.</summary>
    internal sealed class RtLightHook
    {
        private readonly LightEvent _event;
        private Light _holder;           // the light the buffer is on now (null = on no light)
        private CommandBuffer _onIt;

        internal RtLightHook(LightEvent at) { _event = at; }

        /// <summary>Puts the buffer on the light at this hook's event, after taking it off any light it was on. True when the
        /// buffer is now on the light; false for a null light or buffer. Main thread, from OnPreCull.</summary>
        internal bool Put(Light light, CommandBuffer buffer)
        {
            Take();
            if (light == null || buffer == null) return false;
            light.AddCommandBuffer(_event, buffer);
            _holder = light;
            _onIt = buffer;
            return true;
        }

        /// <summary>Takes the buffer off the light that holds it, if any. Idempotent; never throws for a destroyed light.</summary>
        internal void Take()
        {
            Light l = _holder;
            CommandBuffer b = _onIt;
            _holder = null;
            _onIt = null;
            if (ReferenceEquals(l, null) || b == null) return;
            try { if (l != null) l.RemoveCommandBuffer(_event, b); }   // a destroyed light dropped its buffers with it
            catch (Exception) { }
        }
    }

    /// <summary>The previous submitted frame of one view: matrices and camera position for reprojection, and the teleport test.
    /// A struct held in a non-readonly field (a readonly one would make every mutating call act on a copy).</summary>
    internal struct RtViewHistory
    {
        // One frame never moves the camera this far by walking or sprinting (well under 1 m even at 20 fps): a spawn, a
        // teleport or a camera swap, after which the denoiser history must not be reprojected.
        private const float TeleportMetres = 5f;

        private Matrix4x4 _w2c, _w2v;
        private Vector3 _at;
        private bool _known;

        /// <summary>World-to-clip (GPU projection, unjittered) of the previous frame.</summary>
        internal Matrix4x4 WorldToClip => _w2c;
        /// <summary>World-to-view of the previous frame.</summary>
        internal Matrix4x4 WorldToView => _w2v;
        /// <summary>Camera position of the previous frame.</summary>
        internal Vector3 Position => _at;
        /// <summary>A previous frame is recorded.</summary>
        internal bool Known => _known;

        /// <summary>True when a previous frame is known and the camera moved farther than the teleport distance since.</summary>
        internal bool Teleported(Vector3 pos) => _known && (pos - _at).sqrMagnitude > TeleportMetres * TeleportMetres;

        /// <summary>Records this frame as the previous one.</summary>
        internal void Commit(Matrix4x4 worldToClip, Matrix4x4 worldToView, Vector3 pos)
        {
            _w2c = worldToClip;
            _w2v = worldToView;
            _at = pos;
            _known = true;
        }

        /// <summary>No previous frame any more (the next frame resets).</summary>
        internal void Forget() { _known = false; }
    }
}
