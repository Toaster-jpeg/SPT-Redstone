// WeatherLook.cs - 1.5 fog and cloud sun: "Weather: Game / Follow weather" (Follow weather
// by default). Client-side only: Fika syncs the weather from the host, so every player with SPT-Redstone sees the same; players
// without it see the game's thinner fog and dimmer partly cloudy sun.
//
// Fog. Game facts (decompiled EFT.Weather.WeatherController / TOD_Scattering / FogTypeExtensions):
//   the visible height fog of the TOD maps (Customs, Woods, ...) is TOD_Scattering's image effect, density GlobalDensity. The
//   weather writes it only in its debug branch (ControlScattering: `if (WeatherDebug.Enabled) GlobalDensity = fog`); otherwise
//   only the MBOIT fog of the glass maps gets the weather. Measured: GlobalDensity stays at the prefab's 0.004076 in every raid,
//   the game's own "NoFog" value (NoFog 0.004, Faint 0.015, Fog 0.035, Heavy 0.075, Continuous 0.01). The bots, though, read the
//   weather's fog (WeatherCurve.Fog, normalised between 0.004 and 0.01) for their sight. SPT's server draws WeatherCurve.Fog from
//   0.0013 / 0.0018 / 0.002 / 0.004 / 0.006 (winter up to 0.012), so most raids are at or below NoFog and look exactly as today.
//   Follow weather: GlobalDensity = TargetDensity(prefab, WeatherCurve.Fog, rain, snow): the weather fog in the game's own units
//   (its fog-type table IS a GlobalDensity scale: NoFog = the prefab), never below the prefab, plus a small precipitation haze
//   (RainBeta x rain, SnowBeta in winter: heavy rain alone gives ~2 km visibility, Marshall-Palmer), capped so the visibility at
//   eye level never drops below MinVisibilityM (Koschmieder V = 3.912 / beta; at the fog's zero level the shader's height term is
//   1, everywhere above it the visibility is longer). Smoothed with TauSeconds (frame-rate independent), snapped at the first
//   frame of a raid. Postfix on ControlScattering (every LateUpdate). The optic camera copies the density itself
//   (OpticComponentUpdater), our sun shafts and reflection fog read the same GlobalDensity. Maps where TOD_Scattering is disabled
//   (MBOIT, glass maps) already follow the weather: nothing is written there. This setting may thicken the fog;
//   the cap is the readability guard.
// Clouds. Game facts (TOD_Sky.UpdateCelestials, ToDController.Update): cloudiness c (WeatherCurve) gives the
//   overcast amount F = 0.5 InverseLerp(0, 0.4, c) + 0.5 InverseLerp(0.1, 0.4, c) (TOD Fogginess), and the sun's intensity is
//   Day.LightIntensity x clamp01((1 - F)(LerpValue - 0.1) / 0.9) EVERYWHERE, its colour desaturated by (1 - F); the cloud cookie
//   then darkens it again under each cloud. Broken cloud is dimmed twice. Follow weather: the sun's own dimming uses
//   SunFogginess(c) = InverseLerp(0.3, 0.4, c) (never above F): full sun in the gaps up to c 0.3, the game's overcast from 0.4;
//   the cookie alone shades under clouds. Only by day and only while the sun light has a cookie (no cookie = no local cloud
//   shadows: the game's dimming stays). Postfixes on TOD_Sky.UpdateCelestials (intensity) and ToDController.Update (colour).
//   The sky (SH, dome, fog colour) keeps the game's F.
// Main thread only; no allocation on a steady frame (log lines only on changes).
using System;
using BepInEx.Configuration;
using EFT.Weather;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    /// <summary>"Weather" setting values (RT: 10. Camera and light).</summary>
    internal enum WeatherMode { Game = 0, FollowWeather = 1 }

    internal static class WeatherLook
    {
        /// The camera and light settings' section.
        internal const string Section = Redstone.Sections.Rt + "10. Camera and light";

        internal const float Koschmieder = 3.912f;      // V = 3.912 / beta (2 % contrast threshold)
        internal const float MinVisibilityM = 150f;     // fog capped near 150 m visibility
        internal const float RainBeta = 0.002f;         // extinction (1/m) added at rain intensity 1
        internal const float SnowBeta = 0.004f;         // ... in winter (snowfall)
        internal const float TauSeconds = 3f;           // density smoothing
        internal const float CloudFullSun = 0.3f, CloudNoSun = 0.4f;   // SunFogginess ramp (WeatherCurve.Cloudiness)
        internal const float NoFog = 0.004f;            // FogTypeExtensions.NO_FOG_VALUE

        internal static ConfigEntry<WeatherMode> Mode;
        internal static bool FogHooked, SunHooked, ColourHooked;
        /// The density written last (-1 = none) and the prefab's value of the current TOD_Scattering. RtDiag.
        internal static float Density = -1f, PrefabDensity = -1f;

        private static AccessTools.FieldRef<WeatherController, TOD_Scattering> _todRef;
        private static AccessTools.FieldRef<RainController, RainController.AbstractState> _stateRef;
        private static TOD_Scattering _tod;
        private static bool _wrote, _snowFailed;
        private static float _cur, _loggedTarget = -1f, _logAt = -100f, _sunLoggedC = -10f;
        private static bool _toldNoCookie;

        internal static bool Follow => Mode != null && Mode.Value == WeatherMode.FollowWeather;

        /// <summary>Section "RT: 10. Camera and light" (called from RtConfig.Bind).</summary>
        internal static void Bind(ConfigFile c)
        {
            Mode = c.Bind(Section, "Weather", WeatherMode.FollowWeather, new ConfigDescription(
                "FollowWeather: foggy weather looks foggy on every map (the bots already see less in fog), rain and snow haze the air a " +
                "little, and on partly cloudy days the sun is at full strength between the clouds. Fog never gets thicker than about 150 m " +
                "of visibility. Game: the game's own look. Fika: players without SPT-Redstone see the game's thinner fog. No cost.", null,
                new Redstone.ConfigurationManagerAttributes { Order = 100 }));
        }

        /// <summary>RtModule start: the three postfixes. Never throws.</summary>
        internal static void Install(Harmony h, Action<string> warn)
        {
            try
            {
                _todRef = AccessTools.FieldRefAccess<WeatherController, TOD_Scattering>("tod_Scattering_0");
                var target = AccessTools.DeclaredMethod(typeof(WeatherController), nameof(WeatherController.ControlScattering), new[] { typeof(float), typeof(FogRemapRecordV2Result) });
                if (target == null) throw new MissingMethodException("WeatherController", "ControlScattering(float, FogRemapRecordV2Result)");
                h.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(WeatherLook), nameof(AfterScattering))));
                FogHooked = true;
            }
            catch (Exception e) { FogHooked = false; warn?.Invoke("[weather] fog hook not installed (" + e.Message + "): the game's fog stays"); }
            try { _stateRef = AccessTools.FieldRefAccess<RainController, RainController.AbstractState>("_state"); } catch (Exception) { _stateRef = null; }
            try
            {
                var target = AccessTools.DeclaredMethod(typeof(TOD_Sky), nameof(TOD_Sky.UpdateCelestials), Type.EmptyTypes);
                if (target == null) throw new MissingMethodException("TOD_Sky", "UpdateCelestials");
                h.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(WeatherLook), nameof(AfterCelestials))));
                SunHooked = true;
            }
            catch (Exception e) { SunHooked = false; warn?.Invoke("[weather] sun hook not installed (" + e.Message + "): partly cloudy days keep the game's dimming"); }
            try
            {
                var target = AccessTools.DeclaredMethod(typeof(ToDController), nameof(ToDController.Update), Type.EmptyTypes);
                if (target == null) throw new MissingMethodException("ToDController", "Update");
                h.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(WeatherLook), nameof(AfterTodUpdate))));
                ColourHooked = true;
            }
            catch (Exception e) { ColourHooked = false; warn?.Invoke("[weather] sun colour hook not installed (" + e.Message + "): the sun keeps the game's overcast desaturation"); }
            RtModule.Log("[weather] 'Weather' " + (Follow ? "FollowWeather" : "Game") + ": fog hook " + (FogHooked ? "on" : "OFF") + ", sun hooks " + (SunHooked ? "on" : "OFF")
                         + "/" + (ColourHooked ? "on" : "OFF") + "; fog capped at >= " + MinVisibilityM.ToString("0", Inv) + " m visibility (density <= " + DensityCap().ToString("0.#####", Inv) + ")");
        }

        // ================================================================================================ fog
        // Postfix on WeatherController.ControlScattering (WeatherController.LateUpdate, every frame). Never throws.
        private static void AfterScattering(WeatherController __instance)
        {
            try
            {
                TOD_Scattering tod = _todRef != null ? _todRef(__instance) : null;
                if (tod == null) return;
                bool debug = __instance.WeatherDebug != null && __instance.WeatherDebug.Enabled;
                if (!ReferenceEquals(tod, _tod))
                {
                    // a new raid camera: its prefab value is the base (under the weather debug the game wrote the weather into it)
                    _tod = tod; _wrote = false; _loggedTarget = -1f;
                    PrefabDensity = debug ? NoFog : tod.GlobalDensity;
                    _cur = -1f;
                }
                if (!Follow || !tod.enabled)   // Game, or an MBOIT map (the game's MBOIT fog follows the weather already)
                {
                    if (_wrote && !debug) tod.GlobalDensity = PrefabDensity;
                    if (_wrote) RtModule.Log("[weather] fog: the game's density " + PrefabDensity.ToString("0.######", Inv) + " back (" + (!tod.enabled ? "TOD fog off on this map" : "setting Game") + ")");
                    _wrote = false; Density = -1f; _cur = -1f;
                    return;
                }
                IWeatherCurve curve = __instance.WeatherCurve;
                float fog = curve != null ? curve.Fog : 0f;
                float rain = RainNow();
                bool snow = SnowNow(__instance.RainController);
                float target = TargetDensity(PrefabDensity, fog, rain, snow);
                _cur = _cur < 0f ? target : Smooth(_cur, target, Time.unscaledDeltaTime, TauSeconds);
                tod.GlobalDensity = _cur;
                Density = _cur;
                _wrote = true;
                float now = Time.unscaledTime;
                if (_loggedTarget < 0f || (Math.Abs(target - _loggedTarget) > 0.2f * _loggedTarget && now - _logAt > 30f))
                {
                    _loggedTarget = target; _logAt = now;
                    RtModule.Log("[weather] fog follows the weather: curve fog " + fog.ToString("0.####", Inv) + " (NoFog " + NoFog.ToString("0.###", Inv) + ", bots read this value), rain "
                                 + rain.ToString("0.##", Inv) + (snow ? " (snow)" : "") + " -> TOD GlobalDensity " + target.ToString("0.######", Inv) + " (game " + PrefabDensity.ToString("0.######", Inv)
                                 + "); visibility " + VisibilityM(target).ToString("0", Inv) + " m (game " + VisibilityM(PrefabDensity).ToString("0", Inv) + " m, never below "
                                 + MinVisibilityM.ToString("0", Inv) + " m)");
                }
            }
            catch (Exception) { }
        }

        private static float RainNow() { try { float r = RainController.Intensity; return float.IsNaN(r) ? 0f : Mathf.Clamp01(r); } catch (Exception) { return 0f; } }

        private static bool SnowNow(RainController rc)
        {
            if (_snowFailed || _stateRef == null || rc == null) return false;
            try
            {
                RainController.AbstractState st = _stateRef(rc);
                if (st == null) return false;
                RainController.ERainControllerStatus s = st.Status;
                return s == RainController.ERainControllerStatus.Winter || s == RainController.ERainControllerStatus.WinterStorm || s == RainController.ERainControllerStatus.WinterStormReconnect;
            }
            catch (Exception) { _snowFailed = true; return false; }
        }

        /// <summary>Pure (offline test): the TOD GlobalDensity for the weather: max(prefab, curve fog) + the precipitation haze, at
        /// most DensityCap() (the 150 m visibility cap) unless the prefab itself is denser; never below the prefab. A non-finite
        /// input gives the prefab.</summary>
        internal static float TargetDensity(float prefab, float curveFog, float rainAmount, bool snow)
        {
            if (float.IsNaN(prefab) || float.IsInfinity(prefab) || prefab < 0f) prefab = NoFog;
            if (float.IsNaN(curveFog) || float.IsInfinity(curveFog) || float.IsNaN(rainAmount) || float.IsInfinity(rainAmount)) return prefab;
            float d = Math.Max(prefab, curveFog) + Mathf.Clamp01(rainAmount) * (snow ? SnowBeta : RainBeta);
            d = Math.Min(d, Math.Max(DensityCap(), prefab));
            return Math.Max(d, prefab);
        }

        /// <summary>Pure: the largest density the setting writes: Koschmieder at MinVisibilityM (eye at the fog's zero level).</summary>
        internal static float DensityCap() => Koschmieder / MinVisibilityM;

        /// <summary>Pure: horizontal visibility (m) at the fog's zero level for a density (Koschmieder).</summary>
        internal static float VisibilityM(float density) => density > 0f ? Koschmieder / density : float.PositiveInfinity;

        /// <summary>Pure: TOD_Scattering's fog factor 1 - exp(-tau) for a horizontal ray of length d (m) at height h above the fog's
        /// zero level (tau = min(10, d x D / (1 + max(0, h) x falloff))). Used by the offline cap test.</summary>
        internal static float FogFactor(float density, float heightFalloff, float h, float d) =>
            1f - (float)Math.Exp(-Math.Min(10.0, d * density / (1.0 + Math.Max(0f, h) * heightFalloff)));

        /// <summary>Pure: frame-rate independent exponential approach of cur to target with time constant tau (dt clamped 0..1 s).</summary>
        internal static float Smooth(float cur, float target, float dt, float tau)
        {
            if (float.IsNaN(cur) || float.IsInfinity(cur)) return target;
            float t = float.IsNaN(dt) ? 0f : Mathf.Clamp(dt, 0f, 1f);
            if (!(tau > 0f)) return target;
            return cur + (target - cur) * (float)(1.0 - Math.Exp(-t / tau));
        }

        // ================================================================================================ sun
        /// <summary>Pure (offline test): the game's overcast amount (TOD Fogginess) from WeatherCurve.Cloudiness
        /// (WeatherController.method_4).</summary>
        internal static float GameFogginess(float c) => Mathf.Clamp01(Mathf.InverseLerp(0f, 0.4f, c) * 0.5f + Mathf.InverseLerp(0.1f, 0.4f, c) * 0.5f);

        /// <summary>Pure: the sun's own dimming under Follow weather: 0 up to CloudFullSun, 1 from CloudNoSun, never above the
        /// game's overcast amount F (so never darker than the game).</summary>
        internal static float SunFogginess(float c, float gameF)
        {
            if (float.IsNaN(c) || float.IsNaN(gameF)) return gameF;
            return Math.Min(Mathf.InverseLerp(CloudFullSun, CloudNoSun, c), Mathf.Clamp01(gameF));
        }

        /// <summary>Pure: TOD_Sky's day intensity with an overcast amount f: Lerp(0, dayIntensity, clamp01((1 - f)(lerp - 0.1) / 0.9)).</summary>
        internal static float DayIntensity(float dayIntensity, float lerpValue, float f) =>
            Mathf.Lerp(0f, dayIntensity, Mathf.Clamp01((1f - f) * (lerpValue - 0.1f) / 0.9f));

        // The sun light, its cloudiness and the game's F when Follow weather may change it this frame; false otherwise.
        private static bool SunCase(TOD_Sky s, out Light light, out float c, out float f)
        {
            light = null; c = 0f; f = 0f;
            if (!Follow || s == null || !s.IsDay || s.Atmosphere == null || s.Components == null) return false;
            light = s.Components.LightSource;
            WeatherController wc = WeatherController.Instance;
            if (light == null || wc == null || wc.WeatherCurve == null) return false;
            if (light.cookie == null)
            {
                if (!_toldNoCookie) { _toldNoCookie = true; RtModule.Log("[weather] sun: no cloud-shadow cookie on the sun light: partly cloudy days keep the game's dimming"); }
                return false;
            }
            c = wc.WeatherCurve.Cloudiness;
            f = s.Atmosphere.Fogginess;
            return SunFogginess(c, f) < f;   // nothing to change on clear (f 0) or overcast (c >= 0.4) days
        }

        // Postfix on TOD_Sky.UpdateCelestials (TOD_Sky.LateUpdate): the day intensity with the sun's own dimming. Never throws.
        private static void AfterCelestials(TOD_Sky __instance)
        {
            try
            {
                if (!SunCase(__instance, out Light light, out float c, out float f)) return;
                float sf = SunFogginess(c, f);
                float game = light.intensity;
                float ours = DayIntensity(__instance.Day.LightIntensity, __instance.LerpValue, sf);
                light.intensity = ours;
                if (Math.Abs(c - _sunLoggedC) > 0.05f)
                {
                    _sunLoggedC = c;
                    RtModule.Log("[weather] sun follows the clouds: cloudiness " + c.ToString("0.##", Inv) + ", the game's overcast " + f.ToString("0.##", Inv) + " dims the sun everywhere to "
                                 + game.ToString("0.###", Inv) + "; between clouds now " + ours.ToString("0.###", Inv) + " (sun dimming " + sf.ToString("0.##", Inv)
                                 + "), the cloud shadows darken under each cloud");
                }
            }
            catch (Exception) { }
        }

        // Postfix on ToDController.Update (WeatherController.LateUpdate): the sun colour's overcast desaturation with the same
        // dimming. Never throws.
        private static void AfterTodUpdate(ToDController __instance)
        {
            try
            {
                if (!TOD_Sky.Instantiated) return;
                TOD_Sky s = TOD_Sky.Instance;
                if (!SunCase(s, out Light light, out float c, out float f) || __instance.LightColor == null) return;
                float y = s.SunDirection.y;
                light.color = ToDController.SaturateColor(__instance.LightColor.Evaluate(y * 0.5f + 0.5f), 1f - SunFogginess(c, f));
            }
            catch (Exception) { }
        }

        private static System.Globalization.CultureInfo Inv => System.Globalization.CultureInfo.InvariantCulture;
    }
}
