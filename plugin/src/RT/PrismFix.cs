// PrismFix.cs - (since 1.5) three fixes to the game's own exposure (PrismEffects), which stays the camera
// stage on the game path (menus, NVG, thermal, and in raids until our camera pass replaces it; then as its fallback).
//
// Game facts (decompiled PrismEffects):
//   - HandleExposure meters into a temporary of source.width/2 x source.width/2: a SQUARE target (1720 x 1720 at 3440 x 1440, 2.4x
//     the pixels of the real half-size image). The mean it ends with is the same (the blit stretches the image), so the fix is pure
//     bandwidth: the second size argument becomes source.height/2 (transpiler: the second Texture.get_width before the
//     GetTemporary call is replaced by MeterHeight, which still answers the width when the fix is off).
//   - Adaptation: pass 4 blends the metered mean into the 1x1 adaptation texture with alpha = saturate(_ExposureSpeed x 0.0125)
//     PER FRAME (speed from EnvironmentManager every frame: 2 outdoors, 4 indoors). At 144 fps it adapts 2.4x faster than at 60.
//     The fix keeps the game's 60 fps feel at every frame rate: alpha(dt) = 1 - (1 - alpha60)^(60 dt), written as the material's
//     _ExposureSpeed after the game's UpdateShaderValues (the field exposureSpeed is left alone, so nothing compounds). The
//     frame-time step uses Time.unscaledDeltaTime clamped to MaxDt (a load hitch does not jump the exposure). With frame generation
//     Prism runs per rendered frame and dt is the rendered frame time, as it should be.
//   - _ExposureUpperLimit is 0.9 in raids: Prism can only darken (dark rooms and dusk get a constant x0.9). "Exposure: dark-scene
//     boost (stops)" (default 0 = the game) raises it by 2^(stops / 2.2) (the frame is gamma-encoded: one photographic stop is
//     2^(1/2.2) in buffer units; x1.8 = 2.2 stops), only by day (TOD) and never under night vision or thermal
//     (night stays the game's night).
// Settings: "RT: 10. Camera and light" > "Exposure fixes (meter size, same speed at any frame rate)" (default on), "Exposure: dark-scene
// boost (stops)" (default 0). Main thread (Prism's OnRenderImage); no allocation on a steady frame.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    internal static class PrismFix
    {
        internal const float AlphaPerSpeed = 0.0125f;   // pass 4: alpha = saturate(speed x 0.0125) per frame (the game's shader)
        internal const float CalibFps = 60f;            // the game's feel is kept at this frame rate
        internal const float MaxDt = 0.1f;              // longest frame step counted (s)
        internal const float GammaStops = 2.2f;         // buffer units per photographic stop (gamma frame)

        internal static ConfigEntry<bool> Fixes;
        internal static ConfigEntry<float> BoostStops;
        internal static bool MeterPatched, SpeedPatched;
        /// Frames whose material speed / upper limit we rewrote (RtDiag, log).
        internal static long SpeedFrames, BoostFrames;
        private static int _idSpeed = -1, _idUpper = -1;
        private static int _loggedW, _loggedH;
        private static bool _boostLogged;

        /// <summary>Section "RT: 10. Camera and light" (RtConfig.Bind addendum).</summary>
        internal static void Bind(ConfigFile c)
        {
            Fixes = c.Bind(WeatherLook.Section, "Exposure fixes (meter size, same speed at any frame rate)", true, new ConfigDescription(
                "The game's eye adaptation (how fast the picture darkens or brightens when the light changes) runs faster the higher your " +
                "frame rate: twice as fast at 120 fps as at 60. On: it adapts at the game's 60 fps speed at any frame rate, and its light " +
                "meter reads a correctly sized image (less work, same result). No visible change at 60 fps.", null,
                new Redstone.ConfigurationManagerAttributes { Order = 60 }));
            BoostStops = c.Bind(WeatherLook.Section, "Exposure: dark-scene boost (stops)", 0f, new ConfigDescription(
                "The game's eye adaptation can only darken the picture, never brighten a dark room. Above 0, dark scenes by day may be " +
                "brightened up to this many photographic stops (1 = twice as bright). Never at night, with night vision or thermal. " +
                "0 = the game's exposure.", new AcceptableValueRange<float>(0f, 2.2f),
                new Redstone.ConfigurationManagerAttributes { Order = 59 }));
        }

        /// <summary>RtModule start (addendum): the transpiler on HandleExposure and the postfix on UpdateShaderValues. Never throws.</summary>
        internal static void Install(Harmony h, Action<string> warn)
        {
            try
            {
                var target = AccessTools.DeclaredMethod(typeof(PrismEffects), nameof(PrismEffects.HandleExposure), new[] { typeof(RenderTexture), typeof(RenderTextureFormat) });
                if (target == null) throw new MissingMethodException("PrismEffects", "HandleExposure(RenderTexture, RenderTextureFormat)");
                h.Patch(target, transpiler: new HarmonyMethod(AccessTools.Method(typeof(PrismFix), nameof(MeterTranspiler))));
            }
            catch (Exception e) { warn?.Invoke("[exposure] Prism meter fix not installed (" + e.Message + "): the game's square meter target stays"); }
            try
            {
                var target = AccessTools.DeclaredMethod(typeof(PrismEffects), nameof(PrismEffects.UpdateShaderValues), Type.EmptyTypes);
                if (target == null) throw new MissingMethodException("PrismEffects", "UpdateShaderValues");
                h.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(PrismFix), nameof(AfterShaderValues))));
                SpeedPatched = true;
            }
            catch (Exception e) { SpeedPatched = false; warn?.Invoke("[exposure] Prism adaptation fix not installed (" + e.Message + "): the game's frame-rate dependent speed stays"); }
            RtModule.Log("[exposure] Prism fixes: meter target " + (MeterPatched ? "width/2 x height/2 (game: width/2 x width/2)" : "NOT patched (IL pattern not found)")
                         + ", adaptation " + (SpeedPatched ? "at the game's 60 fps speed at any frame rate" : "NOT patched") + "; 'Exposure fixes' "
                         + (RtFrame.B(Fixes, true) ? "on" : "off") + ", dark-scene boost " + BoostNow().ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " stop(s)");
        }

        // HandleExposure starts: ldarg.1 callvirt get_width ldc.i4.2 div ldarg.1 callvirt get_width ldc.i4.2 div ... GetTemporary(int,int,int,fmt).
        // The second get_width (the height argument) becomes a call of MeterHeight(Texture).
        private static IEnumerable<CodeInstruction> MeterTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            MethodInfo getWidth = AccessTools.PropertyGetter(typeof(Texture), nameof(Texture.width));
            MethodInfo temp = AccessTools.Method(typeof(RenderTexture), nameof(RenderTexture.GetTemporary), new[] { typeof(int), typeof(int), typeof(int), typeof(RenderTextureFormat) });
            MethodInfo ours = AccessTools.Method(typeof(PrismFix), nameof(MeterHeight));
            int seen = 0, at = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (temp != null && list[i].Calls(temp)) break;   // only the first GetTemporary's arguments
                if (getWidth != null && list[i].Calls(getWidth) && ++seen == 2) { at = i; break; }
            }
            if (at < 0 || ours == null) { MeterPatched = false; return list; }
            list[at].opcode = OpCodes.Call;   // in place: the instruction keeps its labels and blocks
            list[at].operand = ours;
            MeterPatched = true;
            return list;
        }

        /// <summary>The meter target's height before the halving (called from the patched HandleExposure in place of the second
        /// source.width): the real height with the fixes on, else the width (the game's square). Never throws.</summary>
        internal static int MeterHeight(Texture source)
        {
            if (source == null) return 0;
            int w = source.width;
            if (!RtFrame.B(Fixes, true)) return w;
            int h = source.height;
            if (h <= 0) return w;
            if (w != _loggedW || h != _loggedH)
            {
                _loggedW = w; _loggedH = h;
                RtModule.Log("[exposure] Prism meter target " + (w / 2) + "x" + (h / 2) + " (game: " + (w / 2) + "x" + (w / 2) + ", "
                             + (100.0 - 100.0 * h / Math.Max(w, 1)).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " % fewer texels, same mean)");
            }
            return h;
        }

        // Postfix on PrismEffects.UpdateShaderValues (OnRenderImageInternal, every frame Prism runs). Never throws.
        private static void AfterShaderValues(PrismEffects __instance)
        {
            try
            {
                if (__instance == null || !__instance.useExposure) return;
                if (_idSpeed < 0) { _idSpeed = Shader.PropertyToID("_ExposureSpeed"); _idUpper = Shader.PropertyToID("_ExposureUpperLimit"); }
                if (RtFrame.B(Fixes, true) && __instance.m_Material2 != null)
                {
                    __instance.m_Material2.SetFloat(_idSpeed, SpeedForFrame(__instance.exposureSpeed, Time.unscaledDeltaTime));
                    SpeedFrames++;
                }
                float stops = BoostNow();
                if (stops > 0f && BoostAllowed())
                {
                    float up = UpperLimit(__instance.exposureUpperLimit, stops);
                    if (__instance.m_Material != null) __instance.m_Material.SetFloat(_idUpper, up);
                    if (__instance.m_Material2 != null) __instance.m_Material2.SetFloat(_idUpper, up);
                    BoostFrames++;
                    if (!_boostLogged)
                    {
                        _boostLogged = true;
                        var inv = System.Globalization.CultureInfo.InvariantCulture;
                        RtModule.Log("[exposure] dark-scene boost active: Prism upper limit " + __instance.exposureUpperLimit.ToString("0.###", inv) + " -> " + up.ToString("0.###", inv)
                                     + " (" + stops.ToString("0.##", inv) + " stop(s), by day, no night vision / thermal)");
                    }
                }
            }
            catch (Exception) { }
        }

        private static float BoostNow() { float s = BoostStops != null ? BoostStops.Value : 0f; return float.IsNaN(s) ? 0f : Mathf.Clamp(s, 0f, 2.2f); }

        // By day (TOD), without night vision on the FPS camera or main-camera thermal.
        private static bool BoostAllowed()
        {
            try
            {
                if (!TOD_Sky.Instantiated) return false;
                TOD_Sky s = TOD_Sky.Instance;
                if (s == null || !s.IsDay) return false;
                if (EFT.CameraControl.CameraManager.Exist)
                {
                    var nv = EFT.CameraControl.CameraManager.Instance.NightVision;
                    if (nv != null && nv.On) return false;
                    // the FPS camera's thermal view: enabled AND On (EnvironmentManager.IsMainThermalVisionOn reads On only)
                    if (RtScope.ThermalOn(EFT.CameraControl.CameraManager.Instance.ThermalVision)) return false;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>Pure (offline test): the material speed that gives, over a frame of dt seconds, the blend the game gives per frame
        /// at CalibFps: alpha60 = saturate(speed x 0.0125), alpha(dt) = 1 - (1 - alpha60)^(CalibFps dt), returned as alpha / 0.0125.
        /// dt is clamped to (0, MaxDt]; speed &lt;= 0 or alpha60 >= 1 are returned unchanged (no / instant adaptation).</summary>
        internal static float SpeedForFrame(float speed, float dt)
        {
            if (!(speed > 0f)) return speed;
            float a60 = Mathf.Clamp01(speed * AlphaPerSpeed);
            if (a60 >= 1f) return speed;
            double t = dt > 0f && !float.IsNaN(dt) ? Math.Min(dt, MaxDt) : 1.0 / CalibFps;
            double a = 1.0 - Math.Pow(1.0 - a60, CalibFps * t);
            return (float)(a / AlphaPerSpeed);
        }

        /// <summary>Pure: the game's upper exposure limit raised by "stops" photographic stops (gamma frame: x 2^(stops / 2.2)).</summary>
        internal static float UpperLimit(float game, float stops) =>
            !(stops > 0f) || float.IsNaN(game) ? game : game * (float)Math.Pow(2.0, Math.Min(stops, 2.2f) / GammaStops);
    }
}
