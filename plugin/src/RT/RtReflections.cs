// Ray-traced reflections, denoised by FSR Ray Regeneration. Settings section "RT: 9. Reflections".
// What the game draws: AmbientLight's "Custom Ambient" pass (shader Hidden/WriteScreenAmbient) adds a reflection term = its
// own sky-only cubemap (AmbientLight.CubeRT = _MyGlobalReflectionProbe) x Fresnel x occlusion x _ReflectionIntensity x
// (1 - indoor); PPv2 SSR (a player setting) adds screen-space reflections later.
// With ray tracing: the native side subtracts that cubemap term exactly per pixel (same cube, same formula) and adds the
// ray-traced, denoised reflection with the game's own weighting, for surfaces smoother than the cut-off (rougher surfaces keep
// the game's reflection).
// Per frame (RtCamera.PreRender, after RtSubmitFrame) one RtReflParams per slot: the cube's native pointer (GetNativeTexturePtr
// only when the RenderTexture changes), the _ReflectionIntensity the game's pass used this frame (from its
// MaterialPropertyBlock), the intensity used for the traced reflection (1 when the player has SSR on, as the game then does),
// and the global _ReflectionBottomShade.
// "Replace game SSR" (default on; 1.5.3): while ray tracing is on (the RT module up with ray-traced reflections on), the game's
// SSR is blocked at its source: a CameraManager.SetSSR prefix hands the game "Off", so the game itself switches PPv2 SSR off in
// the FPS camera's volume AND the optic camera's own volume (OpticCameraManager.SetSSR) and sets its "SSRenabled" global to 0.
// The SSR row in Settings > Graphics is greyed out (GraphicsSettingsTab.Show postfix); the player's saved SSR value is never
// written and applies again when the block ends (re-applied once through CameraManager.SetSSR, only on a change).
// Before 1.5.3 only the FPS camera's profile was switched off every frame: while aiming, the optic camera's volume (its own
// profile, SSR at the player's setting) put PPv2 SSR back on top of the ray-traced reflections and the main view went darker
// outside the scope (capture 2026-12-05: our composite unchanged, the frame darker only after it; game SSR off fixed it).
// The game then uses its no-SSR intensity in its own pass, which the native side subtracts exactly; the traced reflection uses
// intensity 1 (the game's SSR-on value, the tested look), whatever the blocked setting says.
// Specular occlusion ("Specular occlusion", default on at every preset: no measurable cost): where the game's
// reflection stays (rough surfaces, or all of it with ray-traced reflections off) the native composite darkens it where the
// sky cannot be seen, from the ray-traced bounce light and corner shading (shaders/Refl.hlsli RtSpecOcc). It needs the same
// record (the cube and the game's intensity), so the record is also sent with ray-traced reflections off; knobs z / w carry
// the strength and the open ratio as float bits (ToastRT.h RtReflParams). Older ToastRT.dll versions ignore both.
// Rain: the game writes wetness, puddles and ripple normals into the G-buffer before we copy it,
// so wet surfaces already get traced reflections. Three adjustments follow the rain: the roughness fade band widens with the
// rain intensity (wet-drop gloss moves pixels across the cut-off), knobs.y carries the "Rain ripple detail" strength (ripple
// detail put back after the denoiser) and the "no character proxies in near-mirror reflections" bit, and the [rain] diagnostic
// line. knobs.y is only sent to a ToastRT.dll that announces the "rain-ripples" feature (before 1.2 it was the cube mip of
// missed rays, and every caller sent 0).
// No allocations per frame; main thread only.
using System;
using BepInEx.Configuration;
using EFT.CameraControl;
using EFT.Settings.Graphics;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;

namespace ToastRT
{
    internal static class RtReflections
    {
        internal const string S9 = Redstone.Sections.Rt + "9. Reflections";
        internal enum Quality { FollowPreset = 0, Low = 1, Medium = 2, High = 3, Max = 4 }
        internal static ConfigEntry<bool> Enable, ReplaceSsr, SpecOcc;
        internal static ConfigEntry<Quality> QualityLevel;
        internal static ConfigEntry<float> Strength, RayLength, SpecOccStrength, RippleDetail;
        internal const float SpecOccOpenRatio = 0.8f;   // bounce light / the game's sky light at or above this = an open spot (no change)
        internal const float FadeWidth = 0.1f;   // perceptual roughness range below the cut-off over which the traced reflection fades into the game's (dry)
        internal const float FadeWidthRain = 0.1f;   // RAIN: added to FadeWidth at full rain intensity (FadeWidthNow)
        // Low / Medium / High / Max: rays per pixel and the roughness cut-off (perceptual roughness 1 - smoothness)
        private static readonly int[] RaysOf = { 1, 1, 1, 2 };
        private static readonly float[] CutOf = { 0.3f, 0.5f, 0.6f, 0.75f };

        private static int _order;
        private static ConfigDescription D(string text, AcceptableValueBase range = null) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = _order-- });

        internal static void Bind(ConfigFile c)
        {
            _order = 300;
            Enable = c.Bind(S9, "Ray-traced reflections", true, D(
                "Real reflections of the surroundings on smooth surfaces (wet floors, puddles, polished stone, metal) in place of the " +
                "game's sky-only reflections. Rough surfaces keep the game's own. Costs some frames; a change causes a short hitch."));
            QualityLevel = c.Bind(S9, "Reflection quality", Quality.FollowPreset, D(
                // Low = roughness below 0.3, Medium 0.5, High 0.6, Max 0.75 with 2 rays per pixel; Custom preset counts as Medium
                "Which surfaces get reflections: Low = only mirror-like ones, Medium and High = more of them, Max = also glossy ones, with less grain. " +
                "FollowPreset = the ray tracing Quality preset's level. More surfaces = more cost."));
            Strength = c.Bind(S9, "Reflection strength", 1f, D(
                // 1 = the game's own reflection weighting (Fresnel, the material's occlusion, rain wetness); only the reflected picture is traced
                "How strong reflections are (1 = as strong as the game's own). No cost.", new AcceptableValueRange<float>(0f, 2f)));
            RayLength = c.Bind(S9, "Reflection ray length (m)", 200f, D(
                "How far reflections reach; anything further reflects the sky.", new AcceptableValueRange<float>(10f, 1000f)));
            ReplaceSsr = c.Bind(S9, "Replace game SSR", true, D(
                "Ray-traced reflections replace the game's SSR: while ray tracing is on, SSR is off and its row in Settings > Graphics " +
                "is greyed out (with SSR on top, the picture around a scope went dark while aiming). Your SSR setting is kept and " +
                "applies again when ray tracing is off. Leave on."));
            // a preset row (on at every preset); the strength is a look setting (no preset row)
            SpecOcc = c.Bind(S9, "Specular occlusion", true, D(
                "Removes the game's sky reflection where the sky can't be seen: under tables and overhangs, in corners, covered spots " +
                "and rooms the game treats as outdoors. Open areas stay as they are. Works with or without ray-traced reflections. No cost."));
            SpecOccStrength = c.Bind(S9, "Specular occlusion strength", 1f, D(
                "How much of the hidden sky reflection is removed (1 = all of it, 0 = none).", new AcceptableValueRange<float>(0f, 1f)));
            // RAIN: a look setting, no preset row. Sent in RtReflParams.knobs.y bits 0..15 (ToastRT.h).
            RippleDetail = c.Bind(S9, "Rain ripple detail", 1f, D(
                "How much of the rain ripples in puddles is kept in ray-traced reflections (the denoiser alone smooths them out). " +
                "1 = full, 0 = off. Only while it rains; small cost (well under 0.1 ms).", new AcceptableValueRange<float>(0f, 1f)));
        }

        /// <summary>0 Low .. 3 Max: the reflection quality in effect (Follow preset: the RT preset, Custom = Medium).</summary>
        internal static int Level()
        {
            Quality q = QualityLevel != null ? QualityLevel.Value : Quality.FollowPreset;
            if (q != Quality.FollowPreset) return Math.Max(0, Math.Min(3, (int)q - 1));
            RtPreset p = RtPresets.Current;
            return p == RtPreset.Custom ? 1 : Math.Max(0, Math.Min(3, (int)p));
        }
        internal static int RaysNow => RaysOf[Level()];
        internal static float CutoffNow => CutOf[Level()];

        internal static bool Wanted => RtFrame.B(Enable, true);
        /// <summary>Specular occlusion wanted (needs the GI, which it reads).</summary>
        internal static bool SpecOccWanted => RtFrame.B(SpecOcc, true) && RtFrame.F(SpecOccStrength, 1f) > 0f && RtFrame.B(RtConfig.Gi, true);
        /// <summary>The composite needs the game's indoor mask (the game's reflection term is x (1 - indoor)).</summary>
        internal static bool NeedIndoor => Wanted || SpecOccWanted;
        internal static uint FrameFlags() => Wanted ? RtNative.FfRefl : 0u;
        internal static uint ShaderFlags() => Wanted && !RtCalibMaps.Current.NoReflections ? RtNative.CfRefl : 0u;   // off in the hideout rows (the context stays: no hitch)

        // ------------------------------------------------------------------ per frame
        private static RtReflParams _p;
        private static AmbientLight _amb;
        private static float _nextAmbFind;
        private static RenderTexture _cube;
        private static IntPtr _cubePtr;
        private static AccessTools.FieldRef<AmbientLight, MaterialPropertyBlock> _block;
        private static bool _blockTried, _missLogged, _okLogged;
        private static int IdIntensity = -1, IdBottom = -1;   // Shader.PropertyToID on first use (not in the type initializer: offline tests)
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        private struct FloatBits { [System.Runtime.InteropServices.FieldOffset(0)] public float f; [System.Runtime.InteropServices.FieldOffset(0)] public uint u; }
        private static uint Bits(float f) { FloatBits b = default(FloatBits); b.f = f; return b.u; }

        /// <summary>Called by RtCamera.PreRender after RtSubmitFrame. Submits this slot's record (the native side turns
        /// reflections off for the frame when it has none or the cube is missing). Also sent for specular occlusion alone.</summary>
        internal static void Submit(int slot)
        {
            try
            {
                bool rays = Wanted && (RtFrame.Ctx & RtNative.FfRefl) != 0, so = SpecOccWanted;
                if (RtCalibMaps.Current.NoReflections) rays = so = false;   // no game cubemap to subtract in the hideout (no record = off)
                ApplySsrIfChanged();
                if (!rays && !so) return;
                AmbientLight amb = FindAmbient();
                IntPtr cube = CubePtr(amb);
                MaterialPropertyBlock block = Block(amb);
                if (cube == IntPtr.Zero || block == null)
                {
                    if (!_missLogged) { _missLogged = true; RtModule.Log("[refl] no game reflection cubemap / ambient block yet (" + (amb == null ? "no AmbientLight" : cube == IntPtr.Zero ? "CubeRT not created" : "no _screenAmbientBlock") + "): reflections wait"); }
                    return;
                }
                if (IdIntensity < 0) { IdIntensity = Shader.PropertyToID("_ReflectionIntensity"); IdBottom = Shader.PropertyToID("_ReflectionBottomShade"); }
                bool userSsr = SsrBlocked() || PlayerSsr();   // blocked: the traced reflection keeps the SSR-on intensity (1)
                float gameI = block.GetFloat(IdIntensity);
                float rain = RainNow();         // RAIN: 0 dry .. 1 full rain
                _p.structSize = 64;
                _p.texCube = cube;
                _p.refl = new Vector4(Mathf.Clamp(RtFrame.F(Strength, 1f), 0f, 2f), CutoffNow, FadeWidthNow(rain),
                                      RtFrame.F(RayLength, 200f));
                _p.game = new Vector4(gameI, userSsr ? 1f : gameI, Shader.GetGlobalFloat(IdBottom), RtFrame.F(RtConfig.GiMaxDistance, 300f));
                _p.knobs = new RtUInt4 { x = (uint)RtWeatherBoost.Refl(RaysNow) /* 1.5.3: Overcast: more rays */, y = RainWord(RtHost.NativeRain, rain), z = so ? Bits(Mathf.Clamp01(RtFrame.F(SpecOccStrength, 1f))) : 0u, w = Bits(SpecOccOpenRatio) };
                int rc = RtNative.RtSubmitReflection(slot, ref _p);
                _lastGameI = gameI; _lastOurI = _p.game.y; _lastUserSsr = userSsr; _lastFade = _p.refl.z; _lastWord = _p.knobs.y;
                if (!_okLogged) { _okLogged = true; RtModule.Log("[refl] first record: cube " + _cube.width + "^2 " + _cube.format + ", game intensity " + gameI.ToString("0.###") + ", player SSR " + (userSsr ? "on" : "off") + ", bottom shade " + _p.game.z.ToString("0.###") + ", ray-traced reflections " + (rays ? "on" : "off") + ", specular occlusion " + (so ? RtFrame.F(SpecOccStrength, 1f).ToString("0.##") : "off") + ", rc " + rc); LogGameCurve(amb, userSsr); }
            }
            catch (Exception e) { RtModule.Log("[refl] submit failed: " + e.Message); }
        }

        private static AmbientLight FindAmbient()
        {
            AmbientLight a = RtLamps.Ambient;
            if (a == null) a = RtLamps.MapAmbient;   // 1.4: the scene read's census (no whole-scene search in the first ray-traced frame)
            if (a != null) { _amb = a; return a; }
            if (_amb != null) return _amb;
            float now = Time.unscaledTime;
            if (now < _nextAmbFind) return null;
            _nextAmbFind = now + 5f;
            _amb = UnityEngine.Object.FindObjectOfType<AmbientLight>();   // every 5 s only while none is known
            return _amb;
        }

        private static IntPtr CubePtr(AmbientLight amb)
        {
            if (amb == null) return IntPtr.Zero;
            RenderTexture rt = amb.CubeRT;
            if (rt == null || !rt.IsCreated()) return IntPtr.Zero;
            if (rt != _cube || _cubePtr == IntPtr.Zero) { _cube = rt; _cubePtr = rt.GetNativeTexturePtr(); }   // GetNativeTexturePtr syncs with the render thread: only on change
            return _cubePtr;
        }

        private static MaterialPropertyBlock Block(AmbientLight amb)
        {
            if (amb == null) return null;
            if (!_blockTried)
            {
                _blockTried = true;
                try { _block = AccessTools.FieldRefAccess<AmbientLight, MaterialPropertyBlock>("_screenAmbientBlock"); }
                catch (Exception e) { _block = null; RtModule.Log("[refl] AmbientLight._screenAmbientBlock not found (" + e.Message + "): reflections off"); }
            }
            return _block != null ? _block(amb) : null;
        }

        /// <summary>Raid end / module off: forget the game objects (the next raid's AmbientLight has its own cube) and give SSR back.</summary>
        internal static void Reset()
        {
            ApplySsrIfChanged();   // a fault / RT off ends the block (only when the state changes)
            _amb = null; _cube = null; _cubePtr = IntPtr.Zero; _missLogged = false; _okLogged = false;
            _lastGameI = _lastOurI = _lastFade = -1f; _lastWord = 0u; _rippleGate = 0f;
        }

        // ------------------------------------------------------------------ RAIN
        // The game's rain state: RainController.Intensity (WeatherCurve.Rain, also _RainIntensity) and Wetting (builds up over about
        // 60 s of full rain, dries more slowly; drives the Hidden/Wet pass and the game's no-SSR reflection curve). Static
        // properties of RainController; read in try/catch (its type initializer needs the engine, e.g. in the offline tests).
        /// <summary>Near-mirror reflection rays leave characters out only while they are capsule proxies (Low preset, "Real shapes:
        /// other characters" off, or a DLL without skinned characters). Real shapes share RT_MASK_CHARACTER with the capsules, so
        /// with them the bit is off and characters show in mirror puddles with their real shape.</summary>
        internal static bool SkipCharactersInMirrors => !RtSkin.RealOthersInUse;
        internal const uint RainSkipCharBit = 1u << 16;        // ToastRT.h RT_REFL_RAIN_SKIP_CHAR
        private static bool _rainFailed;
        private static float _lastGameI = -1f, _lastOurI = -1f, _lastFade = -1f;
        private static bool _lastUserSsr;
        private static uint _lastWord;
        private static int IdWater = -1, IdSurfWet = -1;

        /// <summary>The game's rain intensity 0..1 (0 when unreadable).</summary>
        internal static float RainNow()
        {
            if (_rainFailed) return 0f;
            try { return Mathf.Clamp01(RainController.Intensity); }
            catch (Exception e) { _rainFailed = true; RtModule.Log("[rain] RainController not readable (" + e.GetType().Name + "): fade band stays dry"); return 0f; }
        }
        /// <summary>The roughness fade band: 0.1 dry, up to 0.2 in full rain (wet-drop gloss then moves fewer pixels across it).</summary>
        internal static float FadeWidthNow(float rain) => FadeWidth + FadeWidthRain * Mathf.Clamp01(rain);
        /// <summary>RtReflParams.knobs.y: bits 0..15 = ripple detail strength as unorm16, bit 16 = no character proxies in
        /// near-mirror reflections. 0 for a DLL without the "rain-ripples" feature (there the field is the miss-ray cube mip).
        /// The strength is "Rain ripple detail" x a gate that follows the rain: the game draws ripples (RippleController.Intensity
        /// = the rain intensity) only while it rains; the gate is full from rain 0.2 on and moves over about half a second.
        /// (Measured on the GPU with a synthetic rain scene: the denoiser keeps only ~15 % of the ripple detail, still or animated, so the
        /// gate does not depend on whether the game's ripple animation runs, RainController.IsCameraUnderRain.)</summary>
        internal static uint RainWord(bool native, float rain)
        {
            if (!native) return 0u;
            float target = Mathf.Clamp01(rain * 5f);
            _rippleGate = Mathf.MoveTowards(_rippleGate, target, Time.unscaledDeltaTime * 2f);
            uint w = (uint)Mathf.RoundToInt(Mathf.Clamp01(RtFrame.F(RippleDetail, 1f) * _rippleGate) * 65535f);
            return w | (SkipCharactersInMirrors ? RainSkipCharBit : 0u);
        }
        private static float _rippleGate;

        /// <summary>Once per raid with the first record: the game's wetness curve and the base intensity it scales.</summary>
        private static void LogGameCurve(AmbientLight amb, bool userSsr)
        {
            try
            {
                var sb = new System.Text.StringBuilder(160);
                sb.Append("[rain] game reflection curve (no-SSR intensity = curve(Wetting) x ").Append(amb.ReflectionIntensity.ToString("0.###"))
                  .Append("): keys");
                AnimationCurve c = amb._reflectionWettingFunc;
                Keyframe[] k = c != null ? c.keys : null;
                if (k == null || k.Length == 0) sb.Append(" none");
                else for (int i = 0; i < k.Length && i < 8; i++) sb.Append(' ').Append('(').Append(k[i].time.ToString("0.###")).Append(", ").Append(k[i].value.ToString("0.###")).Append(')');
                sb.Append("; player SSR ").Append(userSsr ? "on (the game uses intensity 1)" : "off")
                  .Append("; ToastRT rain features ").Append(RtHost.NativeRain ? "yes" : "no (older DLL)");
                RtModule.Log(sb.ToString());
            }
            catch (Exception e) { RtModule.Log("[rain] game reflection curve not readable: " + e.Message); }
        }

        /// <summary>RtDiag's 10 s [rain] line (log only).</summary>
        internal static string RainLine()
        {
            float inten = -1f, wet = -1f;
            if (!_rainFailed) { try { inten = RainController.Intensity; wet = RainController.Wetting; } catch (Exception) { } }
            if (IdWater < 0) { IdWater = Shader.PropertyToID("_WaterLevel"); IdSurfWet = Shader.PropertyToID("_SurfaceWetIntensity"); }
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            Func<float, string> f = v => v < 0f ? "-" : v.ToString("0.###", inv);
            return "[rain] intensity=" + f(inten) + " wetting=" + f(wet)
                 + " water_level=" + f(Shader.GetGlobalFloat(IdWater)) + " surface_wet=" + f(Shader.GetGlobalFloat(IdSurfWet))
                 + " game_i=" + f(_lastGameI) + " our_i=" + f(_lastOurI) + " ssr_user=" + (_lastUserSsr ? "on" : "off")
                 + " fade=" + f(_lastFade) + " ripple=" + ((_lastWord & 0xFFFFu) / 65535f).ToString("0.##", inv)
                 + " ripple_gate=" + _rippleGate.ToString("0.##", inv) + " under_rain=" + UnderRainWord()
                 + " skip_char=" + ((_lastWord & RainSkipCharBit) != 0 ? "on" : "off");
        }
        private static string UnderRainWord() { if (_rainFailed) return "-"; try { return RainController.IsCameraUnderRain ? "yes" : "no"; } catch (Exception) { return "-"; } }
        // ------------------------------------------------------------------ end RAIN

        // ------------------------------------------------------------------ the game's SSR (blocked while ray tracing is on)
        private static int _ssrApplied = -1;   // the block state the game's SetSSR last ran with: -1 unknown, 0 open, 1 blocked
        private static bool _menuLogged;

        /// SSR is blocked while the RT module is up, "Replace game SSR" is on and ray-traced reflections are on (session settings,
        /// not per frame). A fault / native fatal (RtModule.Up false) ends it.
        internal static bool SsrBlocked() => RtModule.Up && RtFrame.B(ReplaceSsr, true) && Wanted;

        /// The player's saved SSR choice (Settings > Graphics), never written by the mod.
        private static bool PlayerSsr()
        {
            try { var sm = Comfort.Common.Singleton<EFT.Settings.SettingsManager>.Instance; return sm != null && sm.Graphics.Settings.SSR.Value > ESSRMode.Off; }
            catch (Exception) { return false; }
        }

        /// CameraManager.SetSSR prefix: while blocked the game is handed "Off" (it then switches SSR off in the FPS and the optic
        /// camera's volumes and sets SSRenabled = 0 itself). The saved setting is not touched.
        private static void SetSsrPrefix(ref ESSRMode ssrMode)
        {
            try
            {
                bool blocked = SsrBlocked();
                _ssrApplied = blocked ? 1 : 0;
                if (blocked) ssrMode = ESSRMode.Off;
            }
            catch (Exception) { }
        }

        /// Settings > Graphics: the SSR row is greyed out while blocked (GraphicsSettingsTab.Show postfix).
        private static void GraphicsShowPostfix(EFT.UI.Settings.GraphicsSettingsTab __instance)
        {
            try
            {
                if (__instance == null || __instance._screenSpaceReflections == null) return;
                bool blocked = SsrBlocked();
                __instance._screenSpaceReflections.Interactable = !blocked;
                if (blocked && !_menuLogged) { _menuLogged = true; RtModule.Log("[refl] Settings > Graphics: SSR greyed out (ray-traced reflections replace it while ray tracing is on)"); }
            }
            catch (Exception) { }
        }

        /// Re-runs the game's own SetSSR with the saved setting once when the block state changes (RT up / off, a setting change);
        /// nothing on a steady frame. Before the FPS camera exists the game applies it itself when it creates the camera.
        internal static void ApplySsrIfChanged()
        {
            try
            {
                int now = SsrBlocked() ? 1 : 0;
                if (now == _ssrApplied || !CameraManager.Exist || CameraManager.Instance.Camera == null) return;
                var sm = Comfort.Common.Singleton<EFT.Settings.SettingsManager>.Instance;
                if (sm == null) return;
                ESSRMode saved = sm.Graphics.Settings.SSR.Value;
                CameraManager.Instance.SetSSR(saved);   // the prefix sets _ssrApplied
                RtModule.Log(now == 1 ? "[refl] game SSR blocked while ray tracing is on (saved setting " + saved + " kept)"
                                      : "[refl] game SSR back to the saved setting (" + saved + ")");
            }
            catch (Exception e) { RtModule.Log("[refl] SSR re-apply failed: " + e.Message); }
        }

        internal static void Install(Harmony h, Action<string> warn)
        {
            try
            {
                var m = AccessTools.DeclaredMethod(typeof(CameraManager), nameof(CameraManager.SetSSR), new[] { typeof(ESSRMode) });
                if (m == null) throw new MissingMethodException("CameraManager.SetSSR(ESSRMode)");
                h.Patch(m, prefix: new HarmonyMethod(typeof(RtReflections), nameof(SetSsrPrefix)));
            }
            catch (Exception e) { warn("[refl] CameraManager.SetSSR prefix not installed (" + e.Message + "): the game's SSR is not blocked while ray tracing is on"); }
            try
            {
                var s = AccessTools.Method(typeof(EFT.UI.Settings.GraphicsSettingsTab), "Show", new[] { typeof(EFT.Settings.Graphics.GraphicsSettingsGroup), typeof(bool) });
                if (s == null) throw new MissingMethodException("GraphicsSettingsTab.Show");
                h.Patch(s, postfix: new HarmonyMethod(typeof(RtReflections), nameof(GraphicsShowPostfix)));
            }
            catch (Exception e) { warn("[refl] GraphicsSettingsTab.Show postfix not installed (" + e.Message + "): the SSR row is not greyed out"); }
        }
    }
}
