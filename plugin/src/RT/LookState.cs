// LookState.cs - what the game's picture stage is doing, as JSON, for the look test tools
// (LookDebug: capture extras state.json, the blind A/B vote.json) and the S4 diagnostic lines ("[look] S4 ..." once per
// raid). Log / file only: nothing here changes what the game or RT draws.
//   Collect(...)        one JSON object of everything readable at once: time of day and sun, weather (raid curve and debug override),
//                       the four fogs (TOD scattering, MBOIT, Unity/PPv2, Prism), clouds + sun cookie, Prism exposure / tonemap /
//                       LUT / bloom, the other camera post effects (Vintage LUT, Sharpen weather desaturation, GradingPostFX),
//                       PPv2 AutoExposure, the game's picture settings (PostFx tab + related graphics settings), season, wet
//                       globals, the full sky SH (L0-L2), scope mask, our own state (preset, compare key, FSR 4, frame generation).
//   Readbacks           (AsyncGPUReadback, only when asked): Prism's 1x1 adaptation texture, the sun's cloud cookie (statistics of
//                       the r channel = 1 lit), the six faces of the game's sky reflection cube (AmbientLight.CubeRT).
//   LookMath         pure functions (no Unity engine calls), tested offline by test/LookToolsTest.cs.
// Game facts used (decompiled 0.16.9.5): WeatherController.method_4 (fog = clamp01(curve.Fog x FogMultyplyer(sunY)
// - 0.001), >= 0.001; ControlScattering writes TOD_Scattering.GlobalDensity only while WeatherDebug is enabled), PrismEffects
// (HandleExposure: 1x1 ARGB32 adaptation texture; OnRenderImageInternal copies EnvironmentManager.PrismExposureSpeed / Offset
// into exposureSpeed / exposureMiddleGrey every frame; exposure factor = clamp(middleGrey / adapted, lower, upper)),
// CloudController.OnPreRenderCamera (clouds are prepared for MainCamera, OpticCamera and any camera with an AmbientLight: the
// cube camera of AmbientLight is one), LevelSettings.SunShaftsIntensity / SunShaftsDensity (no reader in the game code).
// Main thread only. Never throws (every collector writes "error" into its own object instead).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Comfort.Common;
using EFT;
using EFT.EnvironmentEffect;
using EFT.Weather;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace ToastRT
{
    internal static class LookState
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // ------------------------------------------------------------------ the whole state as one JSON object
        /// <summary>{"format": ..., "tod": {...}, ...} for state.json / the host part of capture.json. Allocates (once per use).</summary>
        internal static string Collect(string why)
        {
            var w = new Jw(new StringBuilder(8192));
            w.Begin();
            w.S("format", "redstone-look-state/1");
            w.S("why", why);
            w.S("utc", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", Inv));
            w.S("map", RtScene.Map ?? "");
            w.I("unity_frame", SafeFrame());
            w.B("raid_started", RtScene.RaidStarted());
            Camera cam = MainCam();
            Guard(w, () => Summary(w, cam));   // scalars at the root, found first by a key search
            Section(w, "tod", Tod);
            Section(w, "weather", Weather);
            w.Obj("fog_state"); Guard(w, () => Fog(w, cam)); w.End();
            Section(w, "cloud_layer", Clouds);
            w.Obj("prism"); Guard(w, () => Prism(w, cam)); w.End();
            w.Obj("post"); Guard(w, () => Post(w, cam)); w.End();
            Section(w, "game_settings", GameSettings);
            Section(w, "season_state", Season);
            Section(w, "wet", Wet);
            Section(w, "sky_sh", Sh);
            Section(w, "scope", Scope);
            Section(w, "ours", Ours);
            Section(w, "pins", LookDebug.PinsJson);
            w.End();
            return w.ToString();
        }

        /// <summary>The root scalars a reader finds by key name anywhere in the document,
        /// breadth first: they must sit at the root so no nested key of the same name (tod.fogginess, ...) is found first.
        /// cloud = the game's normalised cloudiness (cloudiness + 1) / 2, 0 clear .. 1 overcast; cloudiness = the raw -1..1 value;
        /// fog / weather_fog = the weather curve's fog (0.004 none .. 0.075 heavy); GlobalDensity = the TOD fog the player sees;
        /// adapted (Prism) is added by the state.json writer from its readback.</summary>
        internal static void Summary(Jw w, Camera cam)
        {
            WeatherController wc = null;
            try { wc = WeatherController.Instance; } catch (Exception) { }
            IWeatherCurve c = wc != null ? wc.WeatherCurve : null;
            if (c != null)
            {
                w.N("cloud", (c.Cloudiness + 1f) * 0.5f); w.N("cloudiness", c.Cloudiness);
                w.N("fog", c.Fog); w.N("weather_fog", c.Fog); w.N("rain", c.Rain);
            }
            else { w.Null("cloud"); w.Null("fog"); w.Null("rain"); }
            w.B("exposure_pinned", LookDebug.ExposurePinned);
            if (TODSkyProvider.IsAvailable && TODSkyProvider.Instance != null)
            {
                ITODSky p = TODSkyProvider.Instance;
                if (p.Cycle != null) w.N("hour", p.Cycle.Hour);
                w.N("sun_elevation_deg", Mathf.Asin(Mathf.Clamp(p.SunDirection.y, -1f, 1f)) * Mathf.Rad2Deg);
            }
            ISeasonsController sc = null;
            try { sc = Seasons.Controller; } catch (Exception) { }
            w.S("season", sc != null ? sc.Season.ToString() : "unknown");
            TOD_Scattering ts = cam != null ? cam.GetComponent<TOD_Scattering>() : null;
            if (ts != null) w.N("GlobalDensity", ts.GlobalDensity); else w.Null("GlobalDensity");
            if (cam != null) w.N("fov", cam.fieldOfView);
            w.S("preset", RtPresets.Current.ToString());
            w.B("fsr", RtOverlayInfo.FsrRunning);
            w.B("fg", Redstone.FG.FgModule.Active);
            try
            {
                if (Singleton<EFT.Settings.SettingsManager>.Instantiated)
                    w.I("brightness", Singleton<EFT.Settings.SettingsManager>.Instance.PostFx.Settings.Brightness.Value);
            }
            catch (Exception) { }
            PrismEffects pr = cam != null ? cam.GetComponent<PrismEffects>() : null;
            if (pr != null)
            {
                w.N("middle_grey", pr.exposureMiddleGrey); w.N("lower", pr.exposureLowerLimit); w.N("upper", pr.exposureUpperLimit); w.N("speed", pr.exposureSpeed);
                w.S("tonemap", pr.useTonemap ? pr.tonemapType.ToString() : "off");
                w.S("lut", pr.useLut ? TexName(pr.threeDLookupTex != null ? (Texture)pr.threeDLookupTex : pr.twoDLookupTex) : "off"); w.N("lut_lerp", pr.lutLerpAmount);
                w.S("lut2", pr.useSecondLut ? TexName(pr.secondaryThreeDLookupTex != null ? (Texture)pr.secondaryThreeDLookupTex : pr.secondaryTwoDLookupTex) : "off"); w.N("lut2_lerp", pr.secondaryLutLerpAmount);
            }
            CC_Vintage v = cam != null ? cam.GetComponent<CC_Vintage>() : null;
            if (v != null) { w.S("vintage_lut", v.enabled ? v.filter.ToString() : "off"); w.N("vintage_amount", v.amount); }
        }

        private static void Section(Jw w, string key, Action<Jw> f)
        {
            w.Obj(key);
            Guard(w, () => f(w));
            w.End();
        }

        /// <summary>Runs a collector; on an exception closes whatever it left open (the document stays valid JSON: the native capture
        /// arm refuses a metaJson that does not parse) and writes "error".</summary>
        internal static void Guard(Jw w, Action a)
        {
            int depth = w.Depth;
            try { a(); }
            catch (Exception e) { w.CloseTo(depth); w.S("error", e.GetType().Name + ": " + e.Message); }
        }

        internal static Camera MainCam()
        {
            try
            {
                if (RtFrame.FpsCam != null) return RtFrame.FpsCam;
                if (RtFrame.Cam != null) return RtFrame.Cam;
                return Camera.main;
            }
            catch (Exception) { return null; }
        }

        private static int SafeFrame() { try { return Time.frameCount; } catch (Exception) { return -1; } }

        // ------------------------------------------------------------------ time of day, sun, sky
        internal static void Tod(Jw w)
        {
            w.B("provider", TODSkyProvider.IsAvailable);
            if (TODSkyProvider.IsAvailable && TODSkyProvider.Instance != null)
            {
                ITODSky p = TODSkyProvider.Instance;
                if (p.Cycle != null) { w.N("hour", p.Cycle.Hour); w.S("sky_date", p.Cycle.DateTime.ToString("yyyy-MM-dd", Inv)); }   // the date the sun is computed for
                Vector3 s = p.SunDirection;
                w.N("sun_elevation_deg", Mathf.Asin(Mathf.Clamp(s.y, -1f, 1f)) * Mathf.Rad2Deg);
                w.V("sun_direction", s);
                if (p.Atmosphere != null) w.N("fogginess", p.Atmosphere.Fogginess);
                w.N("sun_visibility", p.SunVisibility);
                w.N("clear_sky", p.ClearSky);
                TOD_Time t = p.CurrentTime;
                if (t != null && t.GameDateTime != null)
                {
                    w.S("game_date_time", t.GameDateTime.Calculate().ToString("yyyy-MM-ddTHH:mm:ss", Inv));
                    w.N("time_factor", t.GameDateTime.TimeFactor * t.GameDateTime.TimeFactorMod);
                    w.B("game_clock_locked", t.GameDateTime.Locked);
                }
            }
            if (TOD_Sky.Instantiated && TOD_Sky.Instance != null)
            {
                TOD_Sky s = TOD_Sky.Instance;
                w.B("is_day", s.IsDay);
                w.N("lerp", s.LerpValue);
                w.N("sun_zenith_deg", s.SunZenith);
                w.C("tod_sun_light_colour", s.SunLightColor);
                w.C("tod_ambient_colour", s.AmbientColor);
                if (s.Day != null) w.N("day_light_intensity", s.Day.LightIntensity);
                if (s.Night != null) w.N("night_light_intensity", s.Night.LightIntensity);
                if (s.Atmosphere != null)
                {
                    w.Obj("atmosphere");
                    w.N("rayleigh", s.Atmosphere.RayleighMultiplier); w.N("mie", s.Atmosphere.MieMultiplier);
                    w.N("brightness", s.Atmosphere.Brightness); w.N("scattering_brightness", s.Atmosphere.ScatteringBrightness);
                    w.N("contrast", s.Atmosphere.Contrast); w.N("directionality", s.Atmosphere.Directionality); w.N("fogginess", s.Atmosphere.Fogginess);
                    w.End();
                }
                // ATMOSPHERE section 7: which TOD shader variant is live (the material keywords TOD_Sky set from these enums)
                w.S("color_space", s.ColorSpace.ToString()); w.S("color_range", s.ColorRange.ToString());
                w.S("sky_quality", s.SkyQuality.ToString()); w.S("cloud_quality", s.CloudQuality.ToString());
                Material sky = s.Resources != null ? s.Resources.SkyboxMaterial : null;
                if (sky != null) w.S("skybox_keywords", string.Join(" ", sky.shaderKeywords ?? new string[0]));
                Material atm = s.Resources != null ? s.Resources.AtmosphereMaterial : null;
                if (atm != null) w.S("atmosphere_keywords", string.Join(" ", atm.shaderKeywords ?? new string[0]));
            }
            else w.S("tod_sky", "none (TODSkySimple map or not loaded)");
            Light sun = RtFrame.Sun;
            if (sun != null)
            {
                w.Obj("sun_light");
                w.S("name", sun.name); w.B("on", sun.isActiveAndEnabled); w.N("intensity", sun.intensity); w.C("colour", sun.color);
                w.N("shadow_strength", sun.shadowStrength);
                Vector3 d = -sun.transform.forward;
                w.N("elevation_deg", Mathf.Asin(Mathf.Clamp(d.y, -1f, 1f)) * Mathf.Rad2Deg);
                w.End();
            }
        }

        // ------------------------------------------------------------------ weather
        internal static void Weather(Jw w)
        {
            WeatherController wc = WeatherController.Instance;
            w.B("controller", wc != null);
            if (wc == null) return;
            IWeatherCurve c = wc.WeatherCurve;
            WeatherDebug d = wc.WeatherDebug;
            w.B("debug_override", d != null && d.Enabled);
            if (c != null)
            {
                w.N("cloudiness", c.Cloudiness); w.N("fog", c.Fog); w.N("rain", c.Rain); w.N("temperature", c.Temperature);
                w.N("wind", c.Wind.magnitude); w.N("lightning", c.LightningThunderProbability);
                float sunY = wc.SunHeight, mult = wc.FogMultyplyer != null ? wc.FogMultyplyer.Evaluate(sunY) : 1f;
                w.N("sun_height", sunY); w.N("fog_multiplier", mult);
                w.N("fog_after_mapping", LookMath.FogAfterGame(c.Fog, mult));   // the value the MBOIT maps (and the debug branch) get
                w.N("fogginess_from_clouds", LookMath.FogginessOf(c.Cloudiness));
            }
            try { w.N("rain_intensity", RainController.Intensity); w.N("wetting", RainController.Wetting); } catch (Exception) { }
        }

        // ------------------------------------------------------------------ the four fogs
        internal static void Fog(Jw w, Camera cam)
        {
            TOD_Scattering ts = cam != null ? cam.GetComponent<TOD_Scattering>() : null;
            w.Obj("tod_scattering");
            if (ts == null) w.B("present", false);
            else
            {
                w.B("present", true); w.B("enabled", ts.enabled); w.B("mboit_flag", ts.MBOIT);
                w.N("global_density", ts.GlobalDensity); w.N("height_falloff", ts.HeightFalloff); w.N("zero_level", ts.ZeroLevel);
                w.B("from_level_settings", ts.FromLevelSettings);
                // Koschmieder visual range at the camera height (units assumed metres; ATMOSPHERE 2.5)
                w.N("visual_range_m_at_eye", LookMath.VisualRange(ts.GlobalDensity, ts.HeightFalloff, cam != null ? cam.transform.position.y - ts.ZeroLevel : 0f));
                w.N("no_fog_value", 0.004f);
            }
            w.End();
            MBOIT_Scattering mb = cam != null ? cam.GetComponent<MBOIT_Scattering>() : null;
            w.Obj("mboit");
            w.B("present", mb != null);
            if (mb != null) { w.B("enabled", mb.enabled); w.N("global_density", mb.GlobalDensity); w.N("height_falloff", mb.HeightFalloff); }
            try { w.B("windows_manager_active", WindowsManager.InstanceIsActive()); } catch (Exception) { }
            w.End();
            w.Obj("unity_fog");
            w.B("render_settings_fog", RenderSettings.fog); w.S("mode", RenderSettings.fogMode.ToString());
            w.N("density", RenderSettings.fogDensity); w.N("start", RenderSettings.fogStartDistance); w.N("end", RenderSettings.fogEndDistance);
            w.C("colour", RenderSettings.fogColor);
            PostProcessLayer pl = cam != null ? cam.GetComponent<PostProcessLayer>() : null;
            if (pl != null && pl.fog != null) { w.B("ppv2_deferred_fog_enabled", pl.fog.enabled); w.B("ppv2_layer_enabled", pl.enabled); }
            w.End();
            PrismEffects pr = cam != null ? cam.GetComponent<PrismEffects>() : null;
            w.Obj("prism_fog");
            if (pr != null)
            {
                w.B("use_fog", pr.useFog); w.N("intensity", pr.fogIntensity); w.N("start", pr.fogStartPoint); w.N("distance", pr.fogDistance);
                w.N("height", pr.fogHeight); w.B("affect_skybox", pr.fogAffectSkybox);
            }
            else w.B("present", false);
            w.End();
            if (Singleton<LevelSettings>.Instantiated && Singleton<LevelSettings>.Instance != null)
            {
                LevelSettings ls = Singleton<LevelSettings>.Instance;
                w.Obj("level_settings");
                w.N("height_falloff", ls.HeightFalloff); w.N("zero_level", ls.ZeroLevel);
                w.S("fog_mode", ls.fogMode.ToString()); w.N("fog_density", ls.fogDensity); w.N("fog_start", ls.fogStartDistance); w.N("fog_end", ls.fogEndDistance);
                w.N("sun_shafts_intensity", ls.SunShaftsIntensity); w.N("sun_shafts_density", ls.SunShaftsDensity);
                w.S("sun_shafts_readers", "none in the game code (static search of the decompiled game)");
                w.End();
            }
        }

        // ------------------------------------------------------------------ clouds and the sun cookie
        internal static void Clouds(Jw w)
        {
            WeatherController wc = WeatherController.Instance;
            var cc = wc != null ? wc.CloudController : null;
            var cs = cc != null ? cc.Settings : null;
            if (cs != null)
            {
                w.N("shadow_multiplier", cs.ShadowMultiplier); w.C("shadow_tint", cs.ShadowTint); w.N("shadow_size_m", cs.ShadowSize);
                w.S("shadow_resolution", cs.ShadowResolution.ToString()); w.B("cast_shadows", cs.CastShadows);
            }
            else w.B("cloud_controller", false);
            Light sun = RtFrame.Sun;
            Texture ck = sun != null ? sun.cookie : null;
            if (ck == null) { w.S("sun_cookie", "none"); return; }
            w.Obj("sun_cookie");
            w.S("name", ck.name); w.I("width", ck.width); w.I("height", ck.height);
            var rt = ck as RenderTexture;
            if (rt != null) w.S("format", rt.format.ToString());
            w.N("cookie_size_m", sun.cookieSize);
            w.B("ray_tracing_uses_it", RtClouds.Active);
            w.End();
        }

        // ------------------------------------------------------------------ Prism (exposure, tonemap, LUT, bloom)
        internal static void Prism(Jw w, Camera cam)
        {
            PrismEffects pr = cam != null ? cam.GetComponent<PrismEffects>() : null;
            if (pr == null) { w.B("present", false); }
            else
            {
                w.B("present", true); w.B("enabled", pr.enabled);
                w.B("use_exposure", pr.useExposure); w.N("exposure_middle_grey", pr.exposureMiddleGrey);
                w.N("exposure_lower", pr.exposureLowerLimit); w.N("exposure_upper", pr.exposureUpperLimit); w.N("exposure_speed", pr.exposureSpeed);
                w.B("follows_other_camera_adaptation", pr.m_MasterEffectExposure != null);
                RenderTexture ad = pr.AdaptationTexture;
                w.S("adaptation_texture", ad != null ? ad.width + "x" + ad.height + " " + ad.format : "none");
                w.B("use_tonemap", pr.useTonemap); w.S("tonemap_type", pr.tonemapType.ToString());
                w.V("tone_values", pr.toneValues); w.V("secondary_tone_values", pr.secondaryToneValues);
                w.B("use_gamma_correction", pr.useGammaCorrection); w.N("gamma_value", pr.gammaValue);
                w.B("use_lut", pr.useLut); w.S("lut_2d", TexName(pr.twoDLookupTex)); w.S("lut_3d", TexName(pr.threeDLookupTex)); w.N("lut_lerp", pr.lutLerpAmount);
                w.B("use_second_lut", pr.useSecondLut); w.S("second_lut_2d", TexName(pr.secondaryTwoDLookupTex)); w.S("second_lut_3d", TexName(pr.secondaryThreeDLookupTex));
                w.N("second_lut_lerp", pr.secondaryLutLerpAmount);
                w.B("use_bloom", pr.useBloom); w.S("bloom_type", pr.bloomType.ToString()); w.N("bloom_intensity", pr.bloomIntensity); w.N("bloom_threshold", pr.bloomThreshold);
                w.B("use_lens_dirt", pr.useLensDirt);
                w.B("use_vignette", pr.useVignette); w.N("vignette_strength", pr.vignetteStrength); w.N("vignette_start", pr.vignetteStart); w.N("vignette_end", pr.vignetteEnd);
                w.B("use_noise", pr.useNoise); w.B("use_chromatic_aberration", pr.useChromaticAberration); w.B("use_dof", pr.useDof);
                w.B("use_sharpen", pr.useSharpen); w.N("sharpen_amount", pr.sharpenAmount); w.B("use_night_vision", pr.useNightVision);
            }
            EnvironmentManager em = EnvironmentManager.Instance;
            if (em != null)
            {
                w.Obj("environment");
                w.S("environment", em.Environment.ToString()); w.N("prism_exposure_offset", em.PrismExposureOffset); w.N("prism_exposure_speed", em.PrismExposureSpeed);
                w.End();
            }
            else w.S("environment", "none");
        }

        private static string TexName(Texture t) => t == null ? "" : t.name;

        // ------------------------------------------------------------------ the other camera post effects
        internal static void Post(Jw w, Camera cam)
        {
            if (cam == null) { w.S("camera", "none"); return; }
            w.S("camera", cam.name); w.B("hdr", cam.allowHDR); w.I("pixel_width", cam.pixelWidth); w.I("pixel_height", cam.pixelHeight);
            CC_Vintage v = cam.GetComponent<CC_Vintage>();
            if (v != null) { w.Obj("vintage"); w.B("enabled", v.enabled); w.S("filter", v.filter.ToString()); w.N("amount", v.amount); w.S("lut", TexName(v.lookupTexture)); w.End(); }
            CC_Sharpen sh = cam.GetComponent<CC_Sharpen>();
            if (sh != null) { w.Obj("sharpen"); w.B("enabled", sh.enabled); w.N("weather_desaturate", sh.WeatherDesaturate); w.End(); }
            GradingPostFX g = cam.GetComponent<GradingPostFX>();
            if (g != null) w.B("grading_postfx_enabled", g.enabled);
            w.Arr("components");
            foreach (Component k in cam.GetComponents<Component>())
            {
                if (k == null || k is Transform) continue;
                bool en = !(k is Behaviour bh) || bh.enabled;
                w.AS(k.GetType().Name + (en ? "" : "(off)"));
            }
            w.EndArr();
            AutoExposure ae = null;
            if (EFT.CameraControl.CameraManager.Exist)
            {
                PostProcessVolume vol = EFT.CameraControl.CameraManager.Instance._postProcessVolume;
                if (vol != null && vol.profile != null) vol.profile.TryGetSettings(out ae);
            }
            w.Obj("ppv2_auto_exposure");
            w.B("present", ae != null);
            if (ae != null)
            {
                w.B("on", ae.active && ae.enabled.value); w.N("min_ev", ae.minLuminance.value); w.N("max_ev", ae.maxLuminance.value); w.N("key", ae.keyValue.value);
                w.S("adaptation", ae.eyeAdaptation.value.ToString()); w.N("speed_up", ae.speedUp.value); w.N("speed_down", ae.speedDown.value);
            }
            w.End();
        }

        // ------------------------------------------------------------------ the game's picture settings (PostFx tab and related settings)
        internal static void GameSettings(Jw w)
        {
            if (!Singleton<EFT.Settings.SettingsManager>.Instantiated) { w.S("settings", "not loaded"); return; }
            var sm = Singleton<EFT.Settings.SettingsManager>.Instance;
            var px = sm.PostFx.Settings;
            w.Obj("postfx");
            w.B("enabled", px.EnablePostFx.Value); w.I("brightness", px.Brightness.Value); w.I("saturation", px.Saturation.Value);
            w.I("clarity", px.Clarity.Value); w.I("colorfulness", px.Colorfulness.Value); w.I("luma_sharpen", px.LumaSharpen.Value);
            w.I("adaptive_sharpen", px.AdaptiveSharpen.Value); w.S("color_filter", px.ColorFilterType.Value.ToString()); w.I("filter_intensity", px.Intensity.Value);
            w.S("color_blindness", px.ColorBlindnessType.Value.ToString());
            w.End();
            var gs = sm.Graphics.Settings;
            w.Obj("graphics");
            w.B("high_quality_color", gs.HighQualityColor.Value); w.N("sharpen", gs.Sharpen.Value); w.B("noise", gs.Noise.Value);
            w.B("chromatic_aberrations", gs.ChromaticAberrations.Value); w.S("fsr3_mode", gs.FSR3Mode.Value.ToString());
            w.End();
        }

        internal static void Season(Jw w)
        {
            ISeasonsController sc = Seasons.Controller;
            if (sc == null) { w.S("season", "unknown (no seasons controller)"); return; }
            w.S("season", sc.Season.ToString());
            if (sc is SeasonsController full) w.S("status", full.Status.ToString());
        }

        internal static void Wet(Jw w)
        {
            w.N("surface_wet_intensity", Shader.GetGlobalFloat("_SurfaceWetIntensity"));
            w.C("surface_wet_diffuse_colour", Shader.GetGlobalColor("_SurfaceWetDiffuseColor"));
            w.C("surface_wet_spec_colour", Shader.GetGlobalColor("_SurfaceWetSpecColor"));
            w.N("surface_wet_bias", Shader.GetGlobalFloat("_SurfaceWetBias"));
            w.N("surface_wet_factor", Shader.GetGlobalFloat("_SurfaceWetFactor"));
            w.N("water_level", Shader.GetGlobalFloat("_WaterLevel"));
            AmbientLight al = RtLamps.MapAmbient;
            if (al != null && al._reflectionWettingFunc != null)
            {
                w.Arr("reflection_wetting_func");   // [time, value] keys of AmbientLight._reflectionWettingFunc
                foreach (Keyframe k in al._reflectionWettingFunc.keys) { w.AN(k.time); w.AN(k.value); }
                w.EndArr();
            }
        }

        internal static void Sh(Jw w)
        {
            Vector4[] v = RtAmbient.Sh;
            string[] n = { "SHAr", "SHAg", "SHAb", "SHBr", "SHBg", "SHBb", "SHC" };
            for (int i = 0; i < n.Length && i < v.Length; i++) w.V4(n[i], v[i]);
            w.B("non_zero", RtAmbient.ShNonZero());
            w.S("source", RtAmbient.ShFromGlobals ? "globals readback" : "SetSH argument");
        }

        internal static void Scope(Jw w)
        {
            Texture m = Shader.GetGlobalTexture("_ScopeMask");
            w.S("scope_mask", m != null ? m.name + " " + m.width + "x" + m.height : "none");
            bool optic = false;
            foreach (Camera c in Camera.allCameras) if (c != null && c.isActiveAndEnabled && c.CompareTag("OpticCamera")) optic = true;
            w.B("optic_camera_active", optic);
        }

        internal static void Ours(Jw w)
        {
            w.S("plugin_version", Redstone.Plugin.Version);
            w.S("rt_preset", RtPresets.Current.ToString());
            w.B("rt_drawing", RtFrame.Drawing); w.B("rt_compare_on", RtModule.AbActive);
            w.B("fsr4_running", RtOverlayInfo.FsrRunning);
            w.B("frame_generation_loaded", Redstone.FG.FgModule.Active);
            w.S("frame_generation_status", Redstone.FG.FgModule.StatusLine ?? "");
            w.B("gamma_frame", RtConfig.GammaFrame);
            w.I("screen_width", Screen.width); w.I("screen_height", Screen.height);
        }

        // ------------------------------------------------------------------ readbacks (AsyncGPUReadback; callbacks on the main thread)
        /// <summary>Prism's adapted mean (the 1x1 adaptation texture, red / 255) -> done(value, factor) or done(-1, -1). Never throws.</summary>
        internal static void ReadAdaptation(Action<float, float, string> done)
        {
            try
            {
                Camera cam = MainCam();
                PrismEffects pr = cam != null ? cam.GetComponent<PrismEffects>() : null;
                RenderTexture ad = pr != null ? pr.AdaptationTexture : null;
                if (ad == null || !SystemInfo.supportsAsyncGPUReadback) { done(-1f, -1f, ad == null ? "no adaptation texture" : "no GPU readback"); return; }
                float grey = pr.exposureMiddleGrey, lo = pr.exposureLowerLimit, hi = pr.exposureUpperLimit;
                AsyncGPUReadback.Request(ad, 0, TextureFormat.RGBA32, r =>
                {
                    try
                    {
                        if (r.hasError) { done(-1f, -1f, "readback failed"); return; }
                        var d = r.GetData<byte>(0);
                        float a = d.Length >= 1 ? d[0] / 255f : -1f;
                        done(a, LookMath.ExposureFactor(grey, a, lo, hi), "");
                    }
                    catch (Exception e) { done(-1f, -1f, e.GetType().Name); }
                });
            }
            catch (Exception e) { try { done(-1f, -1f, e.GetType().Name + ": " + e.Message); } catch (Exception) { } }
        }

        /// <summary>Statistics of the sun's cloud cookie (r channel, 1 = lit) as a JSON object -> done(json). Never throws.</summary>
        internal static void ReadCookie(Action<string> done)
        {
            try
            {
                Light sun = RtFrame.Sun;
                Texture ck = sun != null ? sun.cookie : null;
                if (ck == null) { done("{\"cookie\":\"none\"}"); return; }
                if (!SystemInfo.supportsAsyncGPUReadback) { done("{\"cookie\":\"no GPU readback\"}"); return; }
                var rt = ck as RenderTexture;
                bool half = rt != null && rt.format == RenderTextureFormat.ARGBHalf;
                string name = ck.name; int cw = ck.width, chh = ck.height;
                Action<AsyncGPUReadbackRequest> cb = r =>
                {
                    try
                    {
                        if (r.hasError) { done("{\"cookie\":\"readback failed\"}"); return; }
                        float[] red;
                        if (half) { var d = r.GetData<ushort>(0); red = new float[d.Length / 4]; for (int i = 0; i < red.Length; i++) red[i] = Mathf.HalfToFloat(d[i * 4]); }
                        else { var d = r.GetData<byte>(0); red = new float[d.Length / 4]; for (int i = 0; i < red.Length; i++) red[i] = d[i * 4] / 255f; }
                        string head = "\"name\":" + RtCapture.Js(name) + ",\"size\":[" + cw + "," + chh + "],\"format\":\"" + (half ? "ARGBHalf" : "RGBA32 (converted)") + "\",";
                        string body = LookMath.CookieStats(red, red.Length);
                        done("{" + head + body.Substring(1));
                    }
                    catch (Exception e) { done("{\"cookie\":\"error " + e.GetType().Name + "\"}"); }
                };
                if (half) AsyncGPUReadback.Request(ck, 0, cb); else AsyncGPUReadback.Request(ck, 0, TextureFormat.RGBA32, cb);
            }
            catch (Exception e) { try { done("{\"cookie\":\"error " + e.GetType().Name + "\"}"); } catch (Exception) { } }
        }

        /// <summary>The six faces of AmbientLight's sky cube (ATMOSPHERE A6d: does it hold clouds, what range): per face mean colour,
        /// luminance mean / max / standard deviation, plus whether the cube camera carries the cloud command buffer. done(json).</summary>
        internal static void ReadCube(Action<string> done)
        {
            try
            {
                AmbientLight al = RtLamps.MapAmbient;
                RenderTexture cube = al != null ? al.CubeRT : null;
                if (cube == null) { done("{\"cube\":\"none\"}"); return; }
                var head = new StringBuilder(512);
                head.Append("\"size\":").Append(cube.width).Append(",\"format\":\"").Append(cube.format).Append("\",\"dimension\":\"").Append(cube.dimension).Append('"');
                Camera cc = al.GetComponent<Camera>();
                if (cc != null)
                {
                    head.Append(",\"cube_camera\":{\"path\":\"").Append(cc.renderingPath).Append("\",\"near\":").Append(F(cc.nearClipPlane)).Append(",\"far\":").Append(F(cc.farClipPlane))
                        .Append(",\"culling_mask\":").Append(cc.cullingMask).Append(",\"buffers\":[");
                    bool first = true;
                    foreach (CameraEvent ev in (CameraEvent[])Enum.GetValues(typeof(CameraEvent)))
                    {
                        CommandBuffer[] bs = cc.GetCommandBuffers(ev);
                        if (bs == null) continue;
                        foreach (CommandBuffer b in bs) { if (!first) head.Append(','); first = false; head.Append(RtCapture.Js(ev + ":" + (b != null ? b.name : "null"))); }
                    }
                    head.Append("]}");
                }
                else head.Append(",\"cube_camera\":null");
                if (cube.dimension != TextureDimension.Cube || cube.format != RenderTextureFormat.ARGBHalf || !SystemInfo.supportsAsyncGPUReadback)
                { done("{" + head + ",\"faces\":\"not read (not an ARGBHalf cube or no GPU readback)\"}"); return; }
                var faces = new string[6];
                int left = 6;
                int n = cube.width;
                for (int f = 0; f < 6; f++)
                {
                    int face = f;
                    AsyncGPUReadback.Request(cube, 0, 0, n, 0, n, face, 1, r =>
                    {
                        try
                        {
                            if (r.hasError) faces[face] = "null";
                            else
                            {
                                var d = r.GetData<ushort>(0);
                                var px = new float[d.Length];
                                for (int i = 0; i < px.Length; i++) px[i] = Mathf.HalfToFloat(d[i]);
                                faces[face] = LookMath.FaceStats(px);
                            }
                        }
                        catch (Exception) { faces[face] = "null"; }
                        if (--left == 0)
                        {
                            var sb = new StringBuilder(2048).Append('{').Append(head).Append(",\"faces\":{");
                            string[] fn = { "+X", "-X", "+Y", "-Y", "+Z", "-Z" };
                            for (int i = 0; i < 6; i++) { if (i > 0) sb.Append(','); sb.Append('"').Append(fn[i]).Append("\":").Append(faces[i] ?? "null"); }
                            done(sb.Append("}}").ToString());
                        }
                    });
                }
            }
            catch (Exception e) { try { done("{\"cube\":\"error " + e.GetType().Name + ": " + RtCapture.Js(e.Message) + "\"}"); } catch (Exception) { } }
        }

        private static string F(float v) => LookMath.Num(v);
    }

    /// <summary>A tiny allocation-light JSON writer (objects, arrays, strings, numbers). Non-finite numbers are written as null.</summary>
    internal sealed class Jw
    {
        private readonly StringBuilder _sb;
        private readonly bool[] _first = new bool[32];
        private readonly char[] _close = new char[32];
        private int _depth = -1;

        /// <summary>Open containers (-1 = none yet / the outer object closed).</summary>
        internal int Depth => _depth;

        /// <summary>Closes open containers until Depth == depth (after an exception inside a collector).</summary>
        internal void CloseTo(int depth)
        {
            while (_depth > depth && _depth >= 0) { _sb.Append(_close[_depth]); _depth--; }
        }

        internal Jw(StringBuilder sb) { _sb = sb; }
        public override string ToString() => _sb.ToString();

        private void Comma()
        {
            if (_depth < 0) return;
            if (_first[_depth]) _first[_depth] = false; else _sb.Append(',');
        }
        private void Key(string k) { Comma(); _sb.Append(RtCapture.Js(k)).Append(':'); }
        private void Open(char c) { _sb.Append(c); if (_depth < _first.Length - 1) { _first[++_depth] = true; _close[_depth] = c == '{' ? '}' : ']'; } }
        private void Close(char c) { _sb.Append(c); if (_depth >= 0) _depth--; }

        internal void Begin() { Comma(); Open('{'); }
        internal void End() => Close('}');
        internal void Obj(string k) { Key(k); Open('{'); }
        internal void Arr(string k) { Key(k); Open('['); }
        internal void EndArr() => Close(']');
        internal void S(string k, string v) { Key(k); _sb.Append(RtCapture.Js(v ?? "")); }
        internal void N(string k, double v) { Key(k); _sb.Append(LookMath.Num(v)); }
        internal void I(string k, long v) { Key(k); _sb.Append(v.ToString(CultureInfo.InvariantCulture)); }
        internal void B(string k, bool v) { Key(k); _sb.Append(v ? "true" : "false"); }
        internal void Null(string k) { Key(k); _sb.Append("null"); }
        internal void Raw(string k, string json) { Key(k); _sb.Append(string.IsNullOrEmpty(json) ? "null" : json); }
        internal void V(string k, Vector3 v) { Key(k); _sb.Append('[').Append(LookMath.Num(v.x)).Append(',').Append(LookMath.Num(v.y)).Append(',').Append(LookMath.Num(v.z)).Append(']'); }
        internal void V4(string k, Vector4 v) { Key(k); _sb.Append('[').Append(LookMath.Num(v.x)).Append(',').Append(LookMath.Num(v.y)).Append(',').Append(LookMath.Num(v.z)).Append(',').Append(LookMath.Num(v.w)).Append(']'); }
        internal void C(string k, Color c) { Key(k); _sb.Append('[').Append(LookMath.Num(c.r)).Append(',').Append(LookMath.Num(c.g)).Append(',').Append(LookMath.Num(c.b)).Append(',').Append(LookMath.Num(c.a)).Append(']'); }
        internal void AS(string v) { Comma(); _sb.Append(RtCapture.Js(v ?? "")); }
        internal void AN(double v) { Comma(); _sb.Append(LookMath.Num(v)); }
    }

    /// <summary>Pure functions of the look tools (no Unity engine calls; test/LookToolsTest.cs).</summary>
    internal static class LookMath
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>JSON number: shortest round-trip form of a float value; NaN / infinity -> null.</summary>
        internal static string Num(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "null";
            float f = (float)v;
            if ((double)f == v || Math.Abs(v) < 1e30) return f.ToString("R", Inv);
            return v.ToString("R", Inv);
        }

        /// <summary>WeatherController.method_4: fog = clamp01(curve fog x FogMultyplyer(sunY) - 0.001), then at least 0.001.</summary>
        internal static float FogAfterGame(float curveFog, float multiplier)
        {
            float f = curveFog * multiplier - 0.001f;
            f = f < 0f ? 0f : f > 1f ? 1f : f;
            return f < 0.001f ? 0.001f : f;
        }

        /// <summary>WeatherController.method_4: TOD fogginess from the cloudiness (0 at <= 0, 1 at >= 0.4).</summary>
        internal static float FogginessOf(float c)
        {
            float a = Clamp01(c / 0.4f), b = Clamp01((c - 0.1f) / 0.3f);
            return a * 0.5f + b * 0.5f;
        }

        /// <summary>Koschmieder visual range 3.912 / beta for the TOD fog's extinction at a height dy above its zero level
        /// (beta = density / (1 + max(0, dy) x falloff), ATMOSPHERE 2.5). Infinity -> -1.</summary>
        internal static float VisualRange(float density, float falloff, float dy)
        {
            float beta = density / (1f + Math.Max(0f, dy) * falloff);
            return beta > 1e-9f ? 3.912f / beta : -1f;
        }

        /// <summary>Prism's exposure factor: clamp(middleGrey / adapted, lower, upper); adapted <= 0 -> the upper limit.</summary>
        internal static float ExposureFactor(float grey, float adapted, float lower, float upper)
        {
            if (!(adapted > 0f)) return upper;
            float k = grey / adapted;
            return k < lower ? lower : k > upper ? upper : k;
        }

        private static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;

        /// <summary>Statistics of the cookie's r channel (1 = lit, 0 = full cloud shadow) as a JSON object: mean, min, max, p10/p50/p90
        /// (256-bin histogram over [0, 1], values clamped), and the shares lit (>= 0.9), half-shadowed (&lt; 0.5) and dark (&lt; 0.1).</summary>
        internal static string CookieStats(float[] r, int n)
        {
            if (r == null || n <= 0) return "{\"texels\":0}";
            if (n > r.Length) n = r.Length;
            var binCounts = new int[256];
            double sum = 0; float minValue = float.MaxValue, maxValue = float.MinValue;
            int litCount = 0, belowHalfCount = 0, darkCount = 0, nonFiniteCount = 0, finiteCount = 0;
            for (int texel = 0; texel < n; texel++)
            {
                float value = r[texel];
                if (float.IsNaN(value) || float.IsInfinity(value)) { nonFiniteCount++; continue; }
                finiteCount++; sum += value;
                if (value < minValue) minValue = value; if (value > maxValue) maxValue = value;
                if (value >= 0.9f) litCount++; if (value < 0.5f) belowHalfCount++; if (value < 0.1f) darkCount++;
                int bin = (int)(Clamp01(value) * 255f + 0.5f);
                binCounts[bin]++;
            }
            var sb = new StringBuilder(256);
            sb.Append("{\"texels\":").Append(finiteCount).Append(",\"non_finite\":").Append(nonFiniteCount);
            if (finiteCount > 0)
            {
                sb.Append(",\"mean\":").Append(Num(sum / finiteCount)).Append(",\"min\":").Append(Num(minValue)).Append(",\"max\":").Append(Num(maxValue))
                  .Append(",\"p10\":").Append(Num(Pct(binCounts, finiteCount, 0.10))).Append(",\"p50\":").Append(Num(Pct(binCounts, finiteCount, 0.50))).Append(",\"p90\":").Append(Num(Pct(binCounts, finiteCount, 0.90)))
                  .Append(",\"share_lit\":").Append(Num((double)litCount / finiteCount)).Append(",\"share_below_half\":").Append(Num((double)belowHalfCount / finiteCount))
                  .Append(",\"share_dark\":").Append(Num((double)darkCount / finiteCount));
            }
            return sb.Append('}').ToString();
        }

        /// <summary>The q-quantile (0..1) of a 256-bin histogram over [0, 1]: the centre value of the bin holding it.</summary>
        internal static double Pct(int[] binCounts, int total, double q)
        {
            if (binCounts == null || total <= 0) return double.NaN;
            double target = q * total;
            long cumulative = 0;
            for (int bin = 0; bin < binCounts.Length; bin++)
            {
                cumulative += binCounts[bin];
                if (cumulative >= target && cumulative > 0) return bin / (double)(binCounts.Length - 1);
            }
            return 1.0;
        }

        /// <summary>One cube face (RGBA floats): mean colour, luminance (Rec. 709) mean / max / standard deviation, non-finite count.</summary>
        internal static string FaceStats(float[] rgba)
        {
            if (rgba == null || rgba.Length < 4) return "null";
            double r = 0, g = 0, b = 0, y = 0, y2 = 0, ymax = double.MinValue; int n = 0, bad = 0;
            for (int i = 0; i + 3 < rgba.Length; i += 4)
            {
                float R = rgba[i], G = rgba[i + 1], B = rgba[i + 2];
                if (float.IsNaN(R + G + B) || float.IsInfinity(R + G + B)) { bad++; continue; }
                double L = 0.2126 * R + 0.7152 * G + 0.0722 * B;
                r += R; g += G; b += B; y += L; y2 += L * L; if (L > ymax) ymax = L; n++;
            }
            if (n == 0) return "{\"texels\":0,\"non_finite\":" + bad + "}";
            double m = y / n, sd = Math.Sqrt(Math.Max(0, y2 / n - m * m));
            return "{\"texels\":" + n + ",\"non_finite\":" + bad + ",\"mean_rgb\":[" + Num(r / n) + "," + Num(g / n) + "," + Num(b / n) + "],\"y_mean\":" + Num(m)
                 + ",\"y_max\":" + Num(ymax) + ",\"y_std\":" + Num(sd) + "}";
        }

        // ------------------------------------------------------------------ test conditions (METHOD section 7)
        /// <summary>The pins of a standard condition: hour (&lt; 0 = not pinned), clouds (&lt; -1 = the raid's), fog (&lt; 0 = the raid's, and
        /// the map's own haze is kept), rain (&lt; 0 = the raid's). Returns false for Off and Custom (the caller uses its own values).</summary>
        internal static bool Condition(TestCondition c, out float hour, out float clouds, out float fog, out float rain)
        {
            hour = -1f; clouds = -2f; fog = -1f; rain = -1f;
            switch (c)
            {
                case TestCondition.D1_10h_Clear: hour = 10f; clouds = -1f; rain = 0f; return true;
                case TestCondition.D2_18h30_LowSun: hour = 18.5f; clouds = -1f; rain = 0f; return true;
                case TestCondition.N1_23h30_Night: hour = 23.5f; clouds = -1f; rain = 0f; return true;
                case TestCondition.F1_10h_Fog: hour = 10f; clouds = -1f; fog = 0.035f; rain = 0f; return true;   // EFogType.Fog (FogTypeExtensions.FOG_VALUE)
                case TestCondition.P1_10h_PartlyCloudy: hour = 10f; clouds = -0.5f; rain = 0f; return true;      // ECloudinessType.PartlyCloudy
                case TestCondition.B1_10h_BrokenClouds: hour = 10f; clouds = 0.2f; rain = 0f; return true;       // HeavyCloudCover: the sun x0.58 + cookie
                default: return false;
            }
        }

        /// <summary>The date at that hour (0 &lt;= hour &lt; 24) of the given day. Called with the game date for the raid clock
        /// and with the sky's own date (TOD_Time.GetTaxonomyTodSkyDate) for TOD_Sky.Cycle, like GameDateTime.CalculateTaxonomyDate.</summary>
        internal static DateTime PinnedDate(DateTime gameNow, float hour)
        {
            double h = hour < 0f ? 0.0 : hour >= 24f ? 23.999 : hour;
            return gameNow.Date.AddHours(h);
        }

        /// <summary>The raid clock when an hour pin ends: as if the pin never happened (game time at the pin + real seconds x factor).</summary>
        internal static DateTime ResumeDate(DateTime gameAtPin, double realSeconds, double factor)
        {
            double s = realSeconds * factor;
            if (double.IsNaN(s) || s < 0) s = 0;
            if (s > 86400.0 * 30) s = 86400.0 * 30;
            return gameAtPin.AddSeconds(s);
        }

        /// <summary>The WeatherDebug.Direction (1 East .. 8 NE, the index into WeatherNode.WindDirections) closest to
        /// the wind vector (x, y); a calm wind (|v| &lt; 1e-4) gives North (2), as WeatherDebug.CopyParams does.</summary>
        internal static int WindDirection(float x, float y)
        {
            if (x * x + y * y < 1e-8f || float.IsNaN(x) || float.IsNaN(y)) return 2;
            int best = 2; float bestDot = float.NegativeInfinity;
            for (int i = 1; i < WindTable.Length; i++)
            {
                float d = WindTable[i][0] * x + WindTable[i][1] * y;
                if (d > bestDot) { bestDot = d; best = i; }
            }
            return best;
        }
        private const float R2 = 0.70710678f;
        private static readonly float[][] WindTable = { new[] { 0.1f, 0.1f }, new[] { -1f, 0f }, new[] { 0f, -1f }, new[] { 1f, 0f }, new[] { 0f, 1f },
                                                        new[] { -R2, R2 }, new[] { R2, R2 }, new[] { R2, -R2 }, new[] { -R2, -R2 } };   // = WeatherNode.WindDirections

        // ------------------------------------------------------------------ A/B sets
        /// <summary>Parses "Section/Key=Value; Key=Value; ..." against the bound keys (known: [section, key] pairs). A key without a
        /// section must be unique among the known keys. Returns [section, key, value] rows, or null with err set.</summary>
        internal static List<string[]> ParseSet(string spec, IList<string[]> known, out string err)
        {
            err = "";
            var rows = new List<string[]>();
            if (string.IsNullOrEmpty(spec) || spec.Trim().Length == 0) return rows;
            foreach (string raw in spec.Split(';'))
            {
                string item = raw.Trim();
                if (item.Length == 0) continue;
                int eq = item.IndexOf('=');
                if (eq <= 0) { err = "'" + item + "': no '=' (use Section/Key=Value or Key=Value)"; return null; }
                string left = item.Substring(0, eq).Trim(), value = item.Substring(eq + 1).Trim();
                string sec = null, key = left;
                // Section/Key: the section is the longest known section that the left side starts with, followed by '/'
                foreach (string[] k in known)
                    if (left.Length > k[0].Length + 1 && left[k[0].Length] == '/' && left.StartsWith(k[0], StringComparison.Ordinal)
                        && (sec == null || k[0].Length > sec.Length)) sec = k[0];
                if (sec != null) key = left.Substring(sec.Length + 1).Trim();
                string[] hit = null; int n = 0;
                foreach (string[] k in known)
                {
                    if (!string.Equals(k[1], key, StringComparison.Ordinal)) continue;
                    if (sec != null && !string.Equals(k[0], sec, StringComparison.Ordinal)) continue;
                    hit = k; n++;
                }
                if (n == 0) { err = "'" + left + "': no such setting"; return null; }
                if (n > 1) { err = "'" + left + "': " + n + " settings have this name; write Section/Key"; return null; }
                foreach (string[] r in rows)
                    if (r[0] == hit[0] && r[1] == hit[1]) { err = "'" + left + "' appears twice"; return null; }
                rows.Add(new[] { hit[0], hit[1], value });
            }
            return rows;
        }

        /// <summary>Which set a hidden label shows: label 1 = A when oneIsA, else B; label 2 the other one.</summary>
        internal static char SetOfLabel(bool oneIsA, int label) => (label == 1) == oneIsA ? 'A' : 'B';

        /// <summary>The label of the view (0..3: 1, 2, 1, 2).</summary>
        internal static int LabelOfView(int view) => view % 2 == 0 ? 1 : 2;

        /// <summary>vote.json "vote" word: "1", "2", "0" (something broke) or "same" (no key).</summary>
        internal static string VoteWord(int v) => v == 1 ? "1" : v == 2 ? "2" : v == 0 ? "0" : "same";
    }

    /// <summary>Standard test conditions (METHOD section 7, plus two cloud conditions for the cloud-cookie measurements).</summary>
    internal enum TestCondition { Off, D1_10h_Clear, D2_18h30_LowSun, N1_23h30_Night, F1_10h_Fog, P1_10h_PartlyCloudy, B1_10h_BrokenClouds, Custom }
}
