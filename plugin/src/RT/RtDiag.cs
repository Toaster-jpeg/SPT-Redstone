// Diagnostics of the sun and sky inputs, the machine-readable [stats] line and a once-per-raid camera dump. Log only: nothing
// here changes what RT draws.
//   [sun] full lines: the first RT frame of a raid (with a census of the scene's directional lights), the raid start
//         (GameStatus Started), a change of the chosen sun light, a change of the lit flag (at most one per 5 s). Each says
//         which light (name, path, source), its state (enabled, intensity, colour, shadows, direction), lit, the sunColor.w
//         last sent, TOD_Sky's day / fog state (why a light is at intensity 0), the sky SH (patch, age, source, vectors
//         0..2, irradiance up/down, ok/zero, globals difference) and the colour space.
//   [sun] 30 s: the same values in one compact line while RT draws.
//   [stats] every 10 s while RT draws, and once right after the first traced frame of a raid: key=value pairs, no spaces
//         inside a value (a script splits on spaces, then on the first '='); "-" = not available. Stage values are
//         "last/avg" in GPU ms as on the overlay (3 frames late, 60-frame mean).
//   [rain] right after each [stats] line (RtReflections.RainLine): the game's rain intensity, wetting, _WaterLevel,
//         _SurfaceWetIntensity, the reflection intensities sent (game / ours), the fade band and the rain word.
//   1.4: the [sun] full lines add the game's own sun visibility (TODSkyProvider SunVisibility / ClearSky, _SunVisibility),
//         the sun steps (RtSunSteps) and the cloud cookie state (RtClouds); [stats] adds clouds= / sun_steps= / sun_jumps= / ext=.
//   [exposure] the game's two exposure systems on the FPS camera (Prism exposure with EnvironmentManager's offset, PPv2
//         AutoExposure in the camera's volume profile): at the first RT frame of a raid and on each compare-key (A/B) toggle.
//   [ambient] once per raid at the first RT frame: RtAmbient.LeftoverLine (Unity's ambient probe, light probes,
//         AmbientHighlight).
// RtOverlayInfo shows SunWord / ShWord. Called from RtModule.Update after RtFrame.Tick. Never throws into RtModule (an
// error logs once and stops the diagnostics only). Per frame: a few float adds and compares, no allocation; strings are
// built only for the lines above.
using System;
using System.Globalization;
using System.Text;
using EFT.CameraControl;
using EFT.EnvironmentEffect;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace ToastRT
{
    internal static class RtDiag
    {
        internal static string SunWord = "", ShWord = "";   // overlay, constant strings ("" = not drawing)

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly StringBuilder _sb = new StringBuilder(2048);
        private const float StatsEvery = 10f, SunEvery = 30f, LitChangeGap = 5f;
        private static readonly string[] Stage = { "prepare", "sun_trace", "rr_sun", "sun_apply", "gi_trace", "rr_gi", "composite" };
        private const int StageTotal = 7, CopyIn = 8, WaitSun = 9, WaitEnd = 10, SceneUpdate = RtNative.StageSceneUpdate;

        private static bool _inRaid, _firstLogged, _startedLogged, _statsFirstPending, _drawSeen, _faulted;
        private static string _raidMap = "";
        private static Light _lastSun;
        private static int _lastLit = -1;
        private static float _nextStats, _nextSun, _litChangeAt = -100f, _raidT0;
        private static uint _framesAtStart;
        private static float _winTime, _winWorst;
        private static int _winFrames;
        private static int _lastAb = -1;   // 1.4: compare-key state of the last [exposure] line (-1 = none this raid)

        internal static void Tick()
        {
            if (_faulted) return;
            try { TickInner(); }
            catch (Exception e)
            {
                _faulted = true;
                SunWord = ShWord = "";
                RtModule.Log("[diag] diagnostics stopped after an error (RT itself is not affected): " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void TickInner()
        {
            string map = RtScene.Map;
            if (string.IsNullOrEmpty(map))
            {
                if (_inRaid) { _inRaid = false; _raidMap = ""; }
                SunWord = ShWord = "";
                return;
            }
            float now = Time.unscaledTime;
            if (!_inRaid || map != _raidMap) BeginRaid(map, now);

            float dt = Time.unscaledDeltaTime;
            _winTime += dt; _winFrames++;
            if (dt > _winWorst) _winWorst = dt;
            int ab = RtModule.AbActive ? 1 : 0;   // 1.4: exposure state at each A/B toggle (after the raid's first line)
            if (_lastAb >= 0 && ab != _lastAb) { _lastAb = ab; ExposureLine(ab == 1 ? "compare key: ray tracing on" : "compare key: game lighting"); }

            if (!RtFrame.Drawing) { SunWord = ShWord = ""; return; }
            Light sun = RtFrame.Sun;
            bool lit = RtFrame.SunLit(sun);
            bool shOk = RtAmbient.ShNonZero();
            SunWord = sun == null ? "no sun light" : lit ? "sun lit" : "sun unlit";
            ShWord = RtAmbient.SetShFrame < 0 && !RtAmbient.ShFromGlobals ? "SH none" : shOk ? "SH ok" : "SH zero";

            if (!_drawSeen)
            {
                _drawSeen = true;
                _nextStats = now + StatsEvery;   // the first line comes when the native side has rendered a frame (or at this time)
            }
            if (!_firstLogged)
            {
                _firstLogged = true;
                _lastSun = sun; _lastLit = lit ? 1 : 0;
                SunLine(RtScene.RaidStarted() ? "first RT frame of the raid (raid running)" : "first RT frame of the raid (loading screen)", true, true);
                _nextSun = now + SunEvery;
                _lastAb = RtModule.AbActive ? 1 : 0; ExposureLine("first RT frame of the raid");   // 1.4: [exposure]
                try { RtModule.Log(RtAmbient.LeftoverLine()); } catch (Exception) { }               // 1.4: [ambient]
            }
            else if (!ReferenceEquals(sun, _lastSun))
            {
                _lastSun = sun; _lastLit = lit ? 1 : 0;
                SunLine("the chosen sun light changed", true, false);
            }
            else if ((lit ? 1 : 0) != _lastLit && now - _litChangeAt >= LitChangeGap)
            {
                _litChangeAt = now; _lastLit = lit ? 1 : 0;
                SunLine(lit ? "the sun light gives light now (lit)" : "the sun light gives no light now (unlit)", true, false);
            }
            if (!_startedLogged && RtScene.RaidStarted())
            {
                _startedLogged = true;
                SunLine("raid started", true, false);
                _nextSun = now + SunEvery;
            }
            if (now >= _nextSun)
            {
                _nextSun = now + SunEvery;
                SunLine("30 s", false, false);
            }

            uint fr = RtOverlayInfo.Stats.framesRendered;
            if (_statsFirstPending && fr != _framesAtStart && RtOverlayInfo.LastPoll > 0f)
            {
                _statsFirstPending = false;
                _nextStats = now + StatsEvery;
                Stats("first", now);
                CameraDump();   // once per raid, after the first traced frame
            }
            else if (now >= _nextStats)
            {
                string kind = _statsFirstPending ? "first-late" : "10s";
                _statsFirstPending = false;
                _nextStats = now + StatsEvery;
                Stats(kind, now);
            }
        }

        private static void BeginRaid(string map, float now)
        {
            _inRaid = true; _raidMap = map; _raidT0 = now; RtHitch.ResetRaid();
            _firstLogged = _startedLogged = _drawSeen = false;
            _statsFirstPending = true;
            _framesAtStart = RtOverlayInfo.Stats.framesRendered;
            _lastSun = null; _lastLit = -1; _litChangeAt = -100f;
            _winTime = 0f; _winWorst = 0f; _winFrames = 0;
            _lastAb = -1;
        }

        // ------------------------------------------------------------------ [camera]
        // One multi-line block per raid: the FPS camera's command buffers per CameraEvent in order (name, size), its components in
        // order (image effects), render path, HDR, target format and pixel size, and whether an optic camera exists. Allocates
        // (GetCommandBuffers, GetComponents): once per raid only.
        private static void CameraDump()
        {
            try
            {
                Camera cam = RtFrame.FpsCam;
                if (cam == null) { RtModule.Log("[camera] no FPS camera to dump"); return; }
                var sb = new StringBuilder(2048);
                RenderTexture tt = cam.targetTexture;
                sb.Append("[camera] FPS camera '").Append(cam.name).Append("': path ").Append(cam.actualRenderingPath)
                  .Append(", HDR ").Append(cam.allowHDR).Append(", pixel ").Append(cam.pixelWidth).Append('x').Append(cam.pixelHeight)
                  .Append(", target ").Append(tt != null ? tt.format + " " + tt.width + "x" + tt.height : "screen");
                bool optic = false;
                foreach (Camera c in Camera.allCameras)
                    if (c != null && c != cam && (c.CompareTag("OpticCamera") || c.name.IndexOf("optic", StringComparison.OrdinalIgnoreCase) >= 0)) optic = true;
                sb.Append(", optic camera ").Append(optic ? "yes" : "no");
                sb.Append("\n  components:");
                foreach (Component k in cam.GetComponents<Component>())
                {
                    if (k == null) continue;
                    bool en = !(k is Behaviour bh) || bh.enabled;
                    sb.Append(' ').Append(k.GetType().Name).Append(en ? "" : "(off)");
                }
                foreach (CameraEvent ev in (CameraEvent[])Enum.GetValues(typeof(CameraEvent)))
                {
                    CommandBuffer[] bs = cam.GetCommandBuffers(ev);
                    if (bs == null || bs.Length == 0) continue;
                    sb.Append("\n  ").Append(ev).Append(':');
                    foreach (CommandBuffer b in bs) sb.Append(" '").Append(b != null ? b.name : "null").Append("' (").Append(b != null ? b.sizeInBytes : 0).Append(" B)");
                }
                RtModule.Log(sb.ToString());
            }
            catch (Exception e) { RtModule.Log("[camera] dump failed (RT not affected): " + e.GetType().Name + ": " + e.Message); }
        }

        // ------------------------------------------------------------------ [scope]
        /// <summary>Once per optic camera (raid): does the optic camera render before or after the FPS camera in a frame? At the
        /// optic camera's first drawn OnPreRender, RtFrame.SentFrame (Time.frameCount of the main view's last submit) equals the
        /// current frame only if the FPS camera already rendered this frame.</summary>
        internal static void ScopeOrder(int frame, int mainSentFrame)
        {
            try
            {
                string o = mainSentFrame == frame ? "AFTER the FPS camera (main view already submitted this frame)"
                         : mainSentFrame == frame - 1 ? "BEFORE the FPS camera (main view last submitted the previous frame)"
                         : "unknown (main view last submitted frame " + mainSentFrame.ToString(Inv) + ")";
                RtModule.Log("[scope] order: optic camera OnPreRender at frame " + frame.ToString(Inv) + ", main view last submit at frame "
                             + mainSentFrame.ToString(Inv) + ": the optic camera renders " + o + "; lamp rows read from main slot " + RtFrame.LastSubmittedSlot.ToString(Inv)
                             + " (" + RtFrame.LastLampCount.ToString(Inv) + " lamps)");
            }
            catch (Exception e) { RtModule.Log("[scope] order line failed: " + e.Message); }
        }

        /// <summary>Once per optic camera (raid), on its second drawn frame: path, HDR, target, components, command buffers per
        /// event (HBAO, Stencil Shadow, DistantShadow's optic buffers, ours) and the optic distant-shadow mask. Allocates: once only.</summary>
        internal static void ScopeCameraDump(Camera cam)
        {
            try
            {
                if (cam == null) return;
                var sb = new StringBuilder(2048);
                RenderTexture tt = cam.targetTexture;
                RenderTexture far = RtScope.FarShadowMaskOptic();
                sb.Append("[scope] optic camera '").Append(cam.name).Append("' (").Append(PathOf(cam.transform)).Append("): path ").Append(cam.actualRenderingPath)
                  .Append(", HDR ").Append(cam.allowHDR).Append(", pixel ").Append(cam.pixelWidth).Append('x').Append(cam.pixelHeight)
                  .Append(", target ").Append(tt != null ? tt.name + " " + tt.format + " " + tt.width + "x" + tt.height : "screen")
                  .Append(", fov ").Append(F(cam.fieldOfView, "0.###")).Append(", near ").Append(F(cam.nearClipPlane, "0.###")).Append(", far ").Append(F(cam.farClipPlane, "0"))
                  .Append(", distant-shadow mask ").Append(far != null ? far.width + "x" + far.height : "none / other size")
                  .Append(", G-buffer 0/1 ").Append(RtScope.ExtGb ? "straight into the shared set" : "via owned RTs");
                sb.Append("\n  components:");
                foreach (Component k in cam.GetComponents<Component>())
                {
                    if (k == null) continue;
                    bool en = !(k is Behaviour bh) || bh.enabled;
                    sb.Append(' ').Append(k.GetType().Name).Append(en ? "" : "(off)");
                }
                foreach (CameraEvent ev in (CameraEvent[])Enum.GetValues(typeof(CameraEvent)))
                {
                    CommandBuffer[] bs = cam.GetCommandBuffers(ev);
                    if (bs == null || bs.Length == 0) continue;
                    sb.Append("\n  ").Append(ev).Append(':');
                    foreach (CommandBuffer b in bs) sb.Append(" '").Append(b != null ? b.name : "null").Append("' (").Append(b != null ? b.sizeInBytes : 0).Append(" B)");
                }
                RtModule.Log(sb.ToString());
            }
            catch (Exception e) { RtModule.Log("[scope] optic camera dump failed (RT not affected): " + e.GetType().Name + ": " + e.Message); }
        }

        // ------------------------------------------------------------------ [sun]
        private static void SunLine(string why, bool full, bool census)
        {
            StringBuilder sb = _sb;
            sb.Length = 0;
            sb.Append("[sun] ").Append(why).Append(": ");
            Light l = RtFrame.Sun;
            bool lit = RtFrame.SunLit(l);
            if (l == null) sb.Append("no sun light (TODSkyProvider, TOD_Sky and RenderSettings.sun have none)");
            else
            {
                sb.Append('\'').Append(l.name).Append("' (").Append(PathOf(l.transform)).Append(") from ").Append(RtFrame.SunFrom)
                  .Append("; ").Append(l.type == LightType.Directional ? "directional" : l.type.ToString())
                  .Append(", on ").Append(l.isActiveAndEnabled ? "yes" : "no");
                if (!l.isActiveAndEnabled) sb.Append(" (component ").Append(l.enabled ? "enabled" : "disabled").Append(", object ").Append(l.gameObject.activeInHierarchy ? "active" : "inactive").Append(')');
                sb.Append(", intensity ").Append(F(l.intensity, "0.000")).Append(", colour ").Append(C(l.color))
                  .Append(", shadows ").Append(l.shadows.ToString()).Append(" strength ").Append(F(l.shadowStrength, "0.00"));
                Vector3 d = -l.transform.forward;
                sb.Append(", direction (-forward) ").Append(V3(d)).Append(" = ").Append(F(Mathf.Asin(Mathf.Clamp(d.y, -1f, 1f)) * Mathf.Rad2Deg, "0.0")).Append(" deg above the horizon");
                if (full)
                {
                    Color c = GraphicsSettings.lightsUseLinearIntensity ? l.color.linear * l.intensity : (l.color * l.intensity).linear;
                    sb.Append(", sent colour (linear) ").Append(C(c));
                }
            }
            sb.Append(", lit ").Append(lit ? "yes" : "no");
            if (!lit) sb.Append(" (").Append(WhyUnlit(l)).Append(')');
            sb.Append("; sunColor.w sent ").Append(RtFrame.SentSunW < 0f ? "-" : F(RtFrame.SentSunW, "0"));
            if (full) sb.Append(" (frame ").Append(RtFrame.SentFrame.ToString(Inv)).Append(", now ").Append(Time.frameCount.ToString(Inv)).Append(')');
            Tod(sb, full);
            Sky(sb, full);
            Sh(sb, full);
            if (full)
            {
                sb.Append("; colour space ").Append(QualitySettings.activeColorSpace.ToString())
                  .Append(", lights linear intensity ").Append(GraphicsSettings.lightsUseLinearIntensity ? "yes" : "no");
            }
            if (census) Census(sb);
            RtModule.Log(sb.ToString());
        }

        private static string WhyUnlit(Light l)
        {
            if (l == null) return "no light";
            if (!l.isActiveAndEnabled) return "the light is switched off";
            if (l.intensity > 0f) return "?";
            try
            {
                if (TOD_Sky.Instantiated)
                {
                    TOD_Sky s = TOD_Sky.Instance;
                    if (s != null)
                    {
                        if (s.IsDay && s.Atmosphere != null && s.Atmosphere.Fogginess >= 0.999f)
                            return "intensity 0: fully overcast day - EFT sets TOD fogginess 1 at cloudiness >= 0.4 and the sun's intensity to 0; the game has no sun either";
                        if (!s.IsDay) return "intensity 0: night, the moon gives no light now";
                        return "intensity 0: TOD day/night switch or the map's Day.LightIntensity is 0";
                    }
                }
            }
            catch (Exception) { }
            return "intensity 0";
        }

        private static void Tod(StringBuilder sb, bool full)
        {
            try
            {
                if (!TOD_Sky.Instantiated) { sb.Append("; TOD_Sky none"); return; }
                TOD_Sky s = TOD_Sky.Instance;
                if (s == null) { sb.Append("; TOD_Sky destroyed"); return; }
                sb.Append("; TOD: day ").Append(s.IsDay ? "yes" : "no");
                if (s.Atmosphere != null) sb.Append(", fogginess ").Append(F(s.Atmosphere.Fogginess, "0.00"));
                if (full)
                {
                    if (s.Cycle != null) sb.Append(", hour ").Append(F(s.Cycle.Hour, "0.00"));
                    sb.Append(", lerp ").Append(F(s.LerpValue, "0.00"));
                    if (s.Day != null) sb.Append(", Day.LightIntensity ").Append(F(s.Day.LightIntensity, "0.00"));
                    Light own = s.Components != null ? s.Components.LightSource : null;
                    if (!ReferenceEquals(own, RtFrame.Sun)) sb.Append(", its own light ").Append(own == null ? "none" : "'" + own.name + "' (not the chosen one)");
                }
            }
            catch (Exception e) { sb.Append("; TOD read failed (").Append(e.GetType().Name).Append(')'); }
        }

        // 1.4: the game's own sun visibility (logged next to our intensity rule), the sun steps and the cloud cookie.
        private static void Sky(StringBuilder sb, bool full)
        {
            try
            {
                if (TODSkyProvider.IsAvailable && TODSkyProvider.Instance is UnityEngine.Object o && o != null)
                    sb.Append("; game sun visibility ").Append(F(TODSkyProvider.Instance.SunVisibility, "0.00")).Append(" (shader ")
                      .Append(F(Shader.GetGlobalFloat("_SunVisibility"), "0.00")).Append("), clear sky ").Append(F(TODSkyProvider.Instance.ClearSky, "0.00"));
                else sb.Append("; game sun visibility - (no TOD sky registered)");
            }
            catch (Exception e) { sb.Append("; sun visibility read failed (").Append(e.GetType().Name).Append(')'); }
            sb.Append("; sun steps ");
            if (!RtSunSteps.Hooked) sb.Append("not hooked");
            else
            {
                sb.Append(RtSunSteps.Steps.ToString(Inv)).Append(" (jumps ").Append(RtSunSteps.Jumps.ToString(Inv)).Append(", resets ").Append(RtSunSteps.Resets.ToString(Inv)).Append(", sun-only resets ").Append(RtSunSteps.SunResets.ToString(Inv))
                  .Append(RtFrameExt.SunResetAvailable ? " (DLL resets the sun history alone)" : " (DLL without sun-history-reset: full reset on jumps)").Append(')');
                if (full && RtSunSteps.Steps > 0)
                    sb.Append(", last ").Append(F(RtSunSteps.LastDeg, "0.0000")).Append(" deg, ").Append(RtSunSteps.LastInterval < 0f ? "-" : F(RtSunSteps.LastInterval, "0.00")).Append(" s after the one before");
            }
            sb.Append("; clouds ").Append(RtClouds.Active ? "on" : RtClouds.Why);
            if (full && RtClouds.Active)
            {
                Vector4 c = RtFrameExt.CloudRow;
                sb.Append(" (cookie ").Append(RtClouds.Size.ToString(Inv)).Append("x").Append(RtClouds.Size.ToString(Inv)).Append(", 1/size ").Append(F(c.y, "0.000000"))
                  .Append(", offset ").Append(F(c.z, "0.000")).Append(' ').Append(F(c.w, "0.000")).Append(", copies ").Append(RtClouds.Copies.ToString(Inv)).Append(')');
            }
            if (full) sb.Append("; frame ext ").Append(RtFrameExt.Sent.ToString(Inv)).Append(" sent, last rc ").Append(RtFrameExt.LastRc == int.MinValue ? "-" : RtFrameExt.LastRc.ToString(Inv))
                        .Append(", bits 0x").Append(RtFrameExt.Flags.ToString("x", Inv));
        }

        // ------------------------------------------------------------------ [exposure] (1.4)
        // The FPS camera's Prism exposure (its settings, whether it follows another camera's adaptation), EnvironmentManager's
        // indoor / outdoor exposure offset, and PPv2 AutoExposure in the camera's volume profile. Allocates: a few lines per raid.
        private static void ExposureLine(string why)
        {
            try
            {
                var sb = new StringBuilder(512);
                sb.Append("[exposure] ").Append(why).Append(": ");
                Camera cam = RtFrame.FpsCam != null ? RtFrame.FpsCam : RtFrame.Cam;
                PrismEffects pr = cam != null ? cam.GetComponent<PrismEffects>() : null;
                if (pr == null) sb.Append("Prism none");
                else sb.Append("Prism ").Append(pr.enabled ? "on" : "off").Append(", exposure ").Append(pr.useExposure ? "on" : "off")
                       .Append(" (middle grey ").Append(F(pr.exposureMiddleGrey, "0.###")).Append(", limits ").Append(F(pr.exposureLowerLimit, "0.##"))
                       .Append("..").Append(F(pr.exposureUpperLimit, "0.##")).Append(", speed ").Append(F(pr.exposureSpeed, "0.##"))
                       .Append(pr.m_MasterEffectExposure != null ? ", follows another camera's adaptation" : "").Append(')');
                EnvironmentManager em = EnvironmentManager.Instance;
                if (em != null) sb.Append("; environment ").Append(em.Environment).Append(", Prism exposure offset ").Append(F(em.PrismExposureOffset, "0.###"))
                                  .Append(" speed ").Append(F(em.PrismExposureSpeed, "0.###"));
                else sb.Append("; environment manager none");
                AutoExposure ae = null;
                if (CameraManager.Exist)
                {
                    PostProcessVolume v = CameraManager.Instance._postProcessVolume;
                    if (v != null && v.profile != null) v.profile.TryGetSettings(out ae);
                }
                if (ae == null) sb.Append("; PPv2 AutoExposure none");
                else sb.Append("; PPv2 AutoExposure ").Append(ae.active && ae.enabled.value ? "on" : "off").Append(" (luminance ").Append(F(ae.minLuminance.value, "0.##"))
                       .Append("..").Append(F(ae.maxLuminance.value, "0.##")).Append(" EV, key ").Append(F(ae.keyValue.value, "0.###")).Append(", ").Append(ae.eyeAdaptation.value)
                       .Append(" up ").Append(F(ae.speedUp.value, "0.##")).Append(" down ").Append(F(ae.speedDown.value, "0.##")).Append(')');
                sb.Append("; ray tracing ").Append(RtModule.AbActive ? "on" : "off (compare key)");
                RtModule.Log(sb.ToString());
            }
            catch (Exception e) { RtModule.Log("[exposure] read failed (RT not affected): " + e.GetType().Name + ": " + e.Message); }
        }

        private static void Sh(StringBuilder sb, bool full)
        {
            Vector4[] v = RtAmbient.Sh;
            int age = RtAmbient.SetShFrame < 0 ? -1 : Time.frameCount - RtAmbient.SetShFrame;
            sb.Append("; SH: postfix ").Append(RtAmbient.Patched ? "on" : "off")
              .Append(", last SetSH ").Append(age < 0 ? "never" : age.ToString(Inv) + " frame(s) ago")
              .Append(" (").Append(RtAmbient.SetShCalls.ToString(Inv)).Append(" calls), source ").Append(RtAmbient.ShFromGlobals ? "globals readback" : "SetSH argument")
              .Append(", ").Append(RtAmbient.ShNonZero() ? "ok" : "ZERO")
              .Append(", SHAr ").Append(V4(v[0])).Append(" SHAg ").Append(V4(v[1])).Append(" SHAb ").Append(V4(v[2]));
            if (!full) return;
            Vector3 up = new Vector3(v[0].y + v[0].w - v[6].x, v[1].y + v[1].w - v[6].y, v[2].y + v[2].w - v[6].z);
            Vector3 dn = new Vector3(v[0].w - v[0].y - v[6].x, v[1].w - v[1].y - v[6].y, v[2].w - v[2].y - v[6].z);
            sb.Append(", SH9 (linear) up ").Append(V3(up)).Append(" down ").Append(V3(dn));
            if (RtConfig.GammaFrame) sb.Append(" (the game's ambient x albedo, gamma: up ").Append(V3(Gam(up))).Append(" down ").Append(V3(Gam(dn))).Append(')');
            float diff = RtAmbient.GlobalsDiff();
            sb.Append(", EFT globals ").Append(diff <= 1e-5f ? "match" : "differ by " + F(diff, "0.00000"));
        }

        // Unity's LinearToGammaSpace, as WriteScreenAmbient applies it to SH9
        private static float Gam(float v) => Mathf.Max(1.055f * Mathf.Pow(Mathf.Max(v, 1e-10f), 0.41666667f) - 0.055f, 0f);
        private static Vector3 Gam(Vector3 c) => new Vector3(Gam(c.x), Gam(c.y), Gam(c.z));

        // Once per raid (first RT frame): every directional light of the scene. FindObjectsOfType allocates: once only.
        private static void Census(StringBuilder sb)
        {
            try
            {
                int n = 0;
                sb.Append("; directional lights in the scene: ");
                foreach (Light l in UnityEngine.Object.FindObjectsOfType<Light>())
                {
                    if (l == null || l.type != LightType.Directional) continue;
                    if (n < 6)
                        sb.Append(n == 0 ? "" : ", ").Append('\'').Append(l.name).Append("' ").Append(l.isActiveAndEnabled ? "on" : "off")
                          .Append(" I ").Append(F(l.intensity, "0.00")).Append(' ').Append(l.shadows.ToString())
                          .Append(ReferenceEquals(l, RtFrame.Sun) ? " (chosen)" : "");
                    n++;
                }
                sb.Append(n == 0 ? "none switched on" : " (" + n.ToString(Inv) + " switched on)");
            }
            catch (Exception e) { sb.Append("; light count failed (").Append(e.GetType().Name).Append(')'); }
        }

        // ------------------------------------------------------------------ [stats]
        private static void Stats(string kind, float now)
        {
            StringBuilder sb = _sb;
            sb.Length = 0;
            RtStats s = RtOverlayInfo.Stats;
            float fps = _winTime > 0f ? _winFrames / _winTime : 0f;
            float ms = _winFrames > 0 ? _winTime * 1000f / _winFrames : 0f;
            sb.Append("[stats] kind=").Append(kind)
              .Append(" t=").Append(F(now, "0.0"))
              .Append(" raid_s=").Append(F(now - _raidT0, "0.0"))
              .Append(" map=").Append(Token(_raidMap))
              .Append(" size=").Append(s.width.ToString(Inv)).Append('x').Append(s.height.ToString(Inv))
              .Append(" fps=").Append(F(fps, "0.0"))
              .Append(" frame_ms=").Append(F(ms, "0.00"))
              .Append(" worst_ms=").Append(F(_winWorst * 1000f, "0.0"))
              .Append(" window_s=").Append(F(_winTime, "0.0"))
              .Append(" window_frames=").Append(_winFrames.ToString(Inv));
            _winTime = 0f; _winWorst = 0f; _winFrames = 0;
            RtHitch.AppendStats(sb);

            float[] last = s.gpuMs, avg = s.gpuMsAvg;
            bool have = last != null && avg != null && last.Length > WaitEnd && avg.Length > WaitEnd;
            for (int i = 0; i < Stage.Length; i++) { sb.Append(" gpu_").Append(Stage[i]).Append('='); Ms(sb, have, last, avg, i); }
            sb.Append(" gpu_total="); Ms(sb, have, last, avg, StageTotal);
            sb.Append(" wait_copyin="); Ms(sb, have, last, avg, CopyIn);
            sb.Append(" wait_sun="); Ms(sb, have, last, avg, WaitSun);
            sb.Append(" wait_end="); Ms(sb, have, last, avg, WaitEnd);
            sb.Append(" gpu_scene_update="); Ms(sb, have && last.Length > SceneUpdate && avg.Length > SceneUpdate, last, avg, SceneUpdate);   // "-" until it runs
            sb.Append(" gpu_refl_trace="); Ms(sb, have && last.Length > RtNative.StageRrRefl, last, avg, RtNative.StageTraceRefl);
            sb.Append(" gpu_rr_refl="); Ms(sb, have && last.Length > RtNative.StageRrRefl, last, avg, RtNative.StageRrRefl);         // only when reflections are denoised separately
            sb.Append(" gpu_direct="); Ms(sb, have && last.Length > RtNative.StageDirect, last, avg, RtNative.StageDirect);           // light shadows (trace + filter)
            sb.Append(" gpu_shafts="); Ms(sb, have && last.Length > RtNative.StageTraceShafts, last, avg, RtNative.StageTraceShafts); // light shafts (maps + march), lamps + sun
            sb.Append(" sunshafts=").Append(RtSunShafts.StatsToken());   // on / the off reason / - (no sun-shafts in the DLL)
            sb.Append(" clouds=").Append(RtClouds.StatsToken())          // 1.4: on / the off reason / - (no cloud-shadows in the DLL)
              .Append(" sun_steps=").Append(RtSunSteps.Hooked ? RtSunSteps.Steps.ToString(Inv) : "-")
              .Append(" sun_jumps=").Append(RtSunSteps.Hooked ? RtSunSteps.Jumps.ToString(Inv) : "-")
              .Append(" ext=").Append(RtFrameExt.LastRc == int.MinValue ? "-" : RtFrameExt.LastRc.ToString(Inv))
              .Append(" refl_rough=").Append(RtReflRough.StatsToken())   // d / s / h = DFG / semi-gloss SO / haze bits sent, - none
              .Append(" sunpbr=").Append(RtSunPbr.StatsToken());          // sun / F0 / foliage / refl spec bytes sent (or why off)
            sb.Append(" render_thread_ms=").Append(F(s.renderThreadMs, "0.00"))
              .Append(" native_frames=").Append(s.framesRendered.ToString(Inv))
              .Append(" vram_used_mb=").Append(s.vramBudgetMB > 0f ? F(s.vramUsedMB, "0") : "-")
              .Append(" vram_budget_mb=").Append(s.vramBudgetMB > 0f ? F(s.vramBudgetMB, "0") : "-")
              .Append(" scene_mb=").Append(F(s.sceneMB, "0"))
              .Append(" rr_mb=").Append(F(s.rrMB, "0"))
              .Append(" textures_mb=").Append(F(s.texturesMB, "0"))
              .Append(" build_peak_mb=").Append(F(s.peakBuildMB, "0"))
              .Append(" status=").Append(RtHost.Status.ToString(Inv));
            if (RtOverlayInfo.FsrRunning)   // FSR 4 upscaling: GPU ms of the upscale dispatch / the whole D3D11 span
                sb.Append(" fsr_gpu=").Append(RtOverlayInfo.FsrDispatchMs < 0f ? "-" : F(RtOverlayInfo.FsrDispatchMs, "0.00"))
                  .Append('/').Append(RtOverlayInfo.FsrSpanMs < 0f ? "-" : F(RtOverlayInfo.FsrSpanMs, "0.00"));

            Light l = RtFrame.Sun;
            int age = RtAmbient.SetShFrame < 0 ? -1 : Time.frameCount - RtAmbient.SetShFrame;
            sb.Append(" sun=").Append(l == null ? "none" : RtFrame.SunLit(l) ? "lit" : "unlit")
              .Append(" sun_w=").Append(RtFrame.SentSunW < 0f ? "-" : F(RtFrame.SentSunW, "0"))
              .Append(" sun_intensity=").Append(l == null ? "-" : F(l.intensity, "0.000"))
              .Append(" sh=").Append(RtAmbient.ShNonZero() ? "ok" : "zero")
              .Append(" sh_age=").Append(age < 0 ? "-" : age.ToString(Inv))
              .Append(" sh_src=").Append(RtAmbient.ShFromGlobals ? "globals" : "setsh")
              .Append(" view=").Append(RtConfig.DebugView != null ? RtConfig.DebugView.Value.ToString(Inv) : "-")
              .Append(" gi=").Append(On(RtConfig.Gi))
              .Append(" sun_shadows=").Append(On(RtConfig.Sun))
              .Append(" checkerboard=").Append(On(RtConfig.Checkerboard))
              .Append(" no_denoiser=").Append(On(RtConfig.NoDenoiser))
              .Append(" sky_scale=").Append(RtConfig.SkyScale != null ? F(RtConfig.SkyScale.Value, "0.###") : "-")
              .Append(" bounces=").Append(RtConfig.GiBounces != null ? RtConfig.GiBounces.Value.ToString(Inv) : "-")
              .Append(" hit_sky_scale=").Append(RtConfig.HitSkyScale != null ? F(RtConfig.HitSkyScale.Value, "0.###") : "-")
              .Append(" ab=").Append(RtModule.AbActive ? "on" : "off");
            RtPost.AppendStats(sb);   // post_timer / post_frames / post_dropped / post_total_ms / post_stages
            RtModule.Log(sb.ToString());
            RtModule.Log(RtReflections.RainLine());   // rain: rain intensity, wetting, puddle level, the game's / our reflection intensity
        }

        private static void Ms(StringBuilder sb, bool have, float[] last, float[] avg, int i)
        {
            if (!have) { sb.Append("-/-"); return; }
            sb.Append(last[i] < 0f ? "-" : F(last[i], "0.00")).Append('/').Append(avg[i] < 0f ? "-" : F(avg[i], "0.00"));
        }

        // ------------------------------------------------------------------ format helpers
        private static string On(BepInEx.Configuration.ConfigEntry<bool> e) => e == null ? "-" : e.Value ? "on" : "off";
        private static string F(float v, string fmt) => v.ToString(fmt, Inv);
        private static string V3(Vector3 v) => "(" + F(v.x, "0.000") + ", " + F(v.y, "0.000") + ", " + F(v.z, "0.000") + ")";
        private static string V4(Vector4 v) => "(" + F(v.x, "0.0000") + ", " + F(v.y, "0.0000") + ", " + F(v.z, "0.0000") + ", " + F(v.w, "0.0000") + ")";
        private static string C(Color c) => "(" + F(c.r, "0.000") + ", " + F(c.g, "0.000") + ", " + F(c.b, "0.000") + ")";

        private static string Token(string s)
        {
            if (string.IsNullOrEmpty(s)) return "-";
            char[] a = s.ToCharArray();
            for (int i = 0; i < a.Length; i++) if (char.IsWhiteSpace(a[i]) || a[i] == '=') a[i] = '_';
            return new string(a);
        }

        private static string PathOf(Transform t)
        {
            if (t == null) return "?";
            string p = t.name;
            int n = 0;
            for (Transform x = t.parent; x != null; x = x.parent)
            {
                if (++n > 8) { p = ".../" + p; break; }
                p = x.name + "/" + p;
            }
            return p;
        }
    }
}
