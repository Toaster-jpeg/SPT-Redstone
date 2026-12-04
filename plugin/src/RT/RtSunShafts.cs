// RtSunShafts.cs - sun shafts: single scattering of the sun in the air, drawn by ToastRT from a ray-traced sun visibility map and
// a half / quarter resolution march, added into the game's own volumetric buffer through the light-shaft path (RtShafts). Needs a
// ToastRT.dll that announces "sun-shafts" (and "light-shafts", which owns the shared texture and the add); without them nothing
// here sends a row or a bit.
//
// Per frame (FPS camera only):
//   1. RtCamera.OnPreCull, after RtShafts.SafePreCull (which ran the one readiness test of the add: the game's volumetric
//      renderer on, Half or Quarter resolution, its volume buffer at the expected size, the BlitAdd material): Gather reads the
//      inputs (setting, the sun light RtFrame chose, TOD night / sun elevation, the game's _Density, weather fog, the camera's
//      indoor state), Decide applies the off rules and the fades and prepares the row. FrameFlags then carries RT_FF_LIGHTS.
//   2. RtCamera.Fill, after RtAreaShadows.SafeFill and RtShafts.SafeFill: the row is kept when it fits the 256-row budget
//      (RtShafts.Fit already left one row for it; the lamp-shaft rows are trimmed first), and the frame constants get
//      lights.w bit 29, reserved0.z bits 8..15 (the word, ORed in: bits 0..7 and 16..31 untouched) and knobs.w bits 20..21 (the
//      game buffer's resolution code, also with 0 lamp-shaft rows).
//   3. RtLamps.Submit appends the row after the lamp-shaft rows (index RtShaftFirst() + lamp-shaft rows).
//   4. RtShafts.RecordAdd adds shared texture 8 into the game's volume buffer when lamp rows or this row were sent.
// Off (no row, no bit): no feature word, setting Off (Low preset), strength 0, Labs / hideout / underground rows, the game's
// volumetric renderer off (thermal vision), at Full resolution or not ready, no sun light, night (TOD IsNight: the light is the
// moon), fully overcast (sun intensity 0), sun elevation below 1 deg. Fades: elevation 1 -> 6 deg (smoothstep), 0.5 s on a toggle
// or a quality change (fade out, switch, fade in), camera indoor weight smoothed linearly over 0.5 s.
// Any exception switches the feature off for the rest of the raid with one log line. No GC allocation per frame on the steady
// path (struct inputs, constant strings); no scene search; main thread a few field reads (well under 0.1 ms).
// Pure functions (presets, word, packing, densities, fades, decision, row, budget) are covered by test/SunShaftsTest.cs.
using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using BepInEx.Configuration;
using EFT.Weather;
using UnityEngine;

namespace ToastRT
{
    /// <summary>"Sun shafts" setting values (RT: 3. Sun).</summary>
    internal enum RtSunShaftQuality { Off = 0, Medium = 1, High = 2 }

    internal static class RtSunShafts
    {
        internal const uint LightfSunShaft = RtNative.LightfSunShaft, LightsWBit = RtNative.LightsWSunShaft, WordMask = RtNative.SunShaftWordMask,
                            Cookie = RtNative.SunShaftCookie;
        internal const int MapShift = RtNative.SunShaftMapShift, RefreshShift = RtNative.SunShaftRefreshShift, StepsShift = RtNative.SunShaftStepsShift;
        internal const int ResBitsShift = RtNative.KnobsWShaftResShift;   // knobs.w bits 20..21: the game buffer's resolution code
        internal const float FadeSeconds = 0.5f, IndoorSeconds = 0.5f;
        internal const float ElevOffDeg = 1f, ElevFullDeg = 6f;
        internal const float PhaseG = 0.5f, SoftCap = 0.12f, DTop = 300f;
        // Scattering per metre at strength 1 (the native march's extinction is 0.02 of it). Indoor dust 0.5 = the game's own
        // VolumetricLight ScatteringCoef default (same in-scatter convention as its lamp beams): a sunlit window shaft adds
        // about 0.02-0.05 gamma at its peak. Outdoor haze 0.0015 (x the game's height falloff) keeps a clear day near zero;
        // weather fog raises it x (1 + 4 fogW), under the "no grey veil" limit of the image check.
        internal const float SigmaIn0 = 0.5f, SigmaOut0 = 0.0015f, FogOutFactor = 4f;
        internal const float StrengthMax = 3f;
        internal const double VramMarginMB = 300.0, HighMapMB = 16.0;   // the down-size rule: free video memory below margin + the 2048² map
        internal const float WeatherReadSeconds = 0.25f;
        internal const int CensusFrame = 60;                            // frames into the raid before the census (the game's _Density is set)

        // why no row this frame (stats, census; On = a row)
        internal const int On = 0, OffFeature = 1, OffSetting = 2, OffError = 3, OffMap = 4, OffRenderer = 5, OffNoSun = 6, OffNight = 7,
                           OffOvercast = 8, OffLowSun = 9, OffFading = 10, OffBudget = 11, ReasonCount = 12;
        internal static readonly string[] ReasonName =
        {
            "on", "no sun-shafts in ToastRT.dll", "setting off", "off after an error", "map (Labs / hideout / underground)",
            "the game's volumetric renderer not ready (off, thermal vision, Full resolution)", "no sun light", "night (moon)",
            "fully overcast (sun intensity 0)", "sun below 1 deg", "fading", "no room in the 256-row budget",
        };
        internal static readonly string[] ReasonToken =
        {
            "on", "nofeature", "setting", "error", "map", "renderer", "nosun", "night", "overcast", "lowsun", "fading", "budget",
        };

        internal static ConfigEntry<RtSunShaftQuality> Quality;
        internal static ConfigEntry<float> Strength;
        internal static ConfigEntry<bool> AtNight;

        /// <summary>Section "RT: 3. Sun" (RtConfig.Bind, before the presets: "Sun shafts" is a preset row).</summary>
        internal static void Bind(ConfigFile c)
        {
            int o = 500;
            ConfigDescription D(string t, AcceptableValueBase r = null) => new ConfigDescription(t, r, new Redstone.ConfigurationManagerAttributes { Order = o-- });
            // the section constant at every call: the member check reads each Bind's section and key as string literals
            Quality = c.Bind(RtConfig.S3, "Sun shafts", RtSunShaftQuality.Medium, D(
                "Soft beams of sunlight through windows, doorways and trees, cut by walls and leaves. Off by night and when fully overcast. " +
                "Set by the Quality preset: Low Off, Medium Medium, High and Max High (sharper, about 0.2 ms more)."));
            Strength = c.Bind(RtConfig.S3, "Sun shaft strength", 1f, D(
                "How much dust and haze the sun shafts light up (1 = default, 0 = none). Higher values make the beams brighter. No cost.",
                new AcceptableValueRange<float>(0f, StrengthMax)));
            AtNight = c.Bind(RtConfig.S3, "Sun shafts at night (moon)", false, D(
                "Reserved for a later version (moonlight shafts); does nothing yet."));
        }

        // ============================================================================================ pure functions (tests)
        /// <summary>Map size / refresh / steps codes and extents of a quality (1 Medium, 2 High). High after a video memory warning
        /// keeps its refresh and steps but uses the Medium map (1024², 48 m).</summary>
        internal static void PresetOf(int quality, bool vramLow, out int mapCode, out int refreshCode, out int stepsCode, out float halfExtent, out float range)
        {
            if (quality >= 2)
            {
                refreshCode = 0; stepsCode = 6;   // R = 1, 32 steps
                if (vramLow) { mapCode = 0; halfExtent = 48f; range = 48f; }
                else { mapCode = 1; halfExtent = 64f; range = 64f; }
                return;
            }
            mapCode = 0; refreshCode = 1; stepsCode = 4; halfExtent = 48f; range = 48f;   // 1024², R = 2, 24 steps
        }

        /// <summary>Map size of a map code (0 = 1024, 1 = 2048, 2 = 512), refresh period (frames) and step count.</summary>
        internal static int MapSize(int mapCode) => mapCode == 1 ? 2048 : mapCode == 2 ? 512 : 1024;
        internal static int RefreshFrames(int refreshCode) => 1 << (refreshCode & 3);
        internal static int Steps(int stepsCode) => 8 + 4 * (stepsCode & 15);

        /// <summary>The sun-shaft word at its place in reserved0.z (bits 8-9 map, 10-11 refresh, 12-15 steps).</summary>
        internal static uint Word(int mapCode, int refreshCode, int stepsCode) =>
            ((uint)(mapCode & 3) << MapShift) | ((uint)(refreshCode & 3) << RefreshShift) | ((uint)(stepsCode & 15) << StepsShift);

        /// <summary>reserved0.z with the word ORed in: bits 0..7 (hint mode) and 16..31 (area records) untouched.</summary>
        internal static uint Reserved0Z(uint z0, uint word) => (z0 & ~WordMask) | (word & WordMask);

        /// <summary>lights.w with bit 29 (one sun-shaft row follows the lamp-shaft rows); every other bit untouched.</summary>
        internal static uint LightsW(uint w0) => w0 | LightsWBit;

        /// <summary>knobs.w with bits 20..21 = the game buffer's resolution code (0 half, 1 quarter); every other bit untouched.</summary>
        internal static uint KnobsW(uint w0, int resCode) => (w0 & ~(3u << ResBitsShift)) | ((uint)(resCode & 3) << ResBitsShift);

        /// <summary>The weather fog weight as WeatherController.method_4 computes it: Clamp01(Fog x FogMultyplyer(sun height) - 0.001),
        /// at least 0.001.</summary>
        internal static float FogW(float fog, float multiplier) => Mathf.Max(Mathf.Clamp01(fog * multiplier - 0.001f), 0.001f);

        internal static float SigmaIn(float strength, float fogW) => SigmaIn0 * Mathf.Max(strength, 0f) * (1f + Mathf.Clamp01(fogW));
        internal static float SigmaOut(float strength, float fogW) => SigmaOut0 * Mathf.Max(strength, 0f) * (1f + FogOutFactor * Mathf.Clamp01(fogW));

        /// <summary>Sun elevation in degrees from the y of a unit vector toward the sun.</summary>
        internal static float ElevationDeg(float towardSunY) => Mathf.Asin(Mathf.Clamp(towardSunY, -1f, 1f)) * Mathf.Rad2Deg;

        /// <summary>Elevation fade: 0 at and below 1 deg, 1 from 6 deg, smoothstep between.</summary>
        internal static float ElevationFade(float elevDeg)
        {
            float t = Mathf.Clamp01((elevDeg - ElevOffDeg) / (ElevFullDeg - ElevOffDeg));
            return t * t * (3f - 2f * t);
        }

        /// <summary>The game's ZeroLevel from _Density.y (= camY - ZeroLevel) and the camera height it was written with.</summary>
        internal static float ZeroLevel(float camY, float densityY) => camY - densityY;

        /// <summary>A linear step of x toward the target at 1 / seconds per second.</summary>
        internal static float Toward(float x, float target, float dt, float seconds)
        {
            float k = seconds > 0f ? Mathf.Max(dt, 0f) / seconds : 1f;
            return x < target ? Mathf.Min(target, x + k) : Mathf.Max(target, x - k);
        }

        /// <summary>The toggle fade: a quality change fades out with the old quality, switches at 0 and fades in with the new one;
        /// Off stays at 0. Invariant: active == Off means fade == 0.</summary>
        internal static void StepToggle(ref float fade, ref int active, int want, float dt)
        {
            if (want != active)
            {
                if (active == 0 || fade <= 0f) { active = want; fade = 0f; }
                else { fade = Toward(fade, 0f, dt, FadeSeconds); if (fade <= 0f) active = want; }
            }
            if (want == active && active != 0) fade = Toward(fade, 1f, dt, FadeSeconds);
            if (active == 0) fade = 0f;
        }

        /// <summary>No sun shafts on The Lab (underground), in the hideout and on the calibration rows without sun or with the
        /// underground flag.</summary>
        internal static bool MapOff(string map, bool inHideout, bool rowNoSun, bool rowUnderground) =>
            inHideout || rowNoSun || rowUnderground || string.Equals(map, "laboratory", StringComparison.OrdinalIgnoreCase);

        /// <summary>The 256-row budget: the sun row (index otherRows + lampRows) fits when that index is below 256.</summary>
        internal static bool Fits(int otherRows, int lampRows) => otherRows >= 0 && lampRows >= 0 && otherRows + lampRows < RtNative.MaxLights;

        /// <summary>Video memory too low for the 2048² map (free below the margin + 16 MB); unknown budget = not low.</summary>
        internal static bool VramLow(float budgetMB, float usedMB) => budgetMB > 0f && budgetMB - usedMB < VramMarginMB + HighMapMB;

        /// <summary>The sun-shaft row (ToastRT.h "1.3 sun shafts"): pos = (sigma_in, sigma_out, ZeroLevel), range = march range,
        /// colour = C_sun (the light's colour x intensity, raw gamma) x fade, dir toward the sun, cosOuter = HG g, cosInner =
        /// GlobalDensity, sizeA = HeightFalloff, sizeB = camera indoor weight, boxX = map half extent, boxY = D_top, hardness =
        /// soft cap, cookie = 0x53554E31.</summary>
        internal static RtLightDesc Row(float sigmaIn, float sigmaOut, float zeroLevel, float range, Color sunColor, float fade, Vector3 towardSun,
                                        float globalDensity, float heightFalloff, float iCam, float halfExtent)
        {
            float k = Mathf.Clamp01(fade);
            return new RtLightDesc
            {
                px = sigmaIn, py = sigmaOut, pz = zeroLevel, range = range,
                r = sunColor.r * k, g = sunColor.g * k, b = sunColor.b * k,
                typeFlags = LightfSunShaft,
                dx = towardSun.x, dy = towardSun.y, dz = towardSun.z,
                cosOuter = PhaseG, cosInner = globalDensity,
                sizeA = heightFalloff, sizeB = Mathf.Clamp01(iCam),
                tangentOct = 0u,
                boxX = halfExtent, boxY = DTop, hardness = SoftCap,
                cookie = Cookie,
            };
        }

        /// <summary>Everything a frame's decision reads (Gather fills it from the game; the offline test fills it by hand).</summary>
        internal struct Inputs
        {
            public bool Feature;          // the DLL announces sun-shafts and light-shafts
            public bool Broken;           // off after an error (this raid)
            public int Setting;           // RtSunShaftQuality as int (0 Off, 1 Medium, 2 High)
            public float Strength;
            public bool MapOff;
            public bool AddReady;         // RtShafts' readiness test passed this frame
            public bool HaveSun, Lit, Night;
            public float ElevationDeg;
            public Color SunColor;        // light colour x intensity (raw gamma)
            public Vector3 TowardSun;     // unit vector toward the sun (the light the sun shadows use)
            public bool Indoor;
            public Vector4 Density;       // the game's _Density = (HeightFalloff, camY - ZeroLevel, GlobalDensity, 0)
            public float CamY;            // the camera height _Density was written with
            public float FogW;
            public bool VramLow;
        }

        /// <summary>State that carries over between frames (fades).</summary>
        internal struct State
        {
            public float Toggle;          // 0..1, the on / off and quality-change fade
            public int Active;            // the quality the fade belongs to
            public float ICam;            // camera indoor weight, smoothed
            public bool ICamSet;
        }

        /// <summary>One frame's decision: advances the fades, applies the off rules in order and builds the row and the word.
        /// Returns On (a row) or the off reason. No allocation.</summary>
        internal static int Decide(ref State s, ref Inputs i, float dt, out RtLightDesc row, out uint word)
        {
            row = default(RtLightDesc); word = 0u;
            if (!i.Feature) return OffFeature;
            if (i.Broken) return OffError;
            int want = i.Setting < 0 ? 0 : i.Setting > 2 ? 2 : i.Setting;
            if (!(i.Strength > 0f)) want = 0;
            StepToggle(ref s.Toggle, ref s.Active, want, dt);
            float target = i.Indoor ? 1f : 0f;
            if (!s.ICamSet) { s.ICam = target; s.ICamSet = true; }
            else s.ICam = Toward(s.ICam, target, dt, IndoorSeconds);
            if (s.Active == 0) return OffSetting;
            if (i.MapOff) return OffMap;
            if (!i.AddReady) return OffRenderer;
            if (!i.HaveSun) return OffNoSun;
            if (i.Night) return OffNight;
            if (!i.Lit) return OffOvercast;
            if (!(i.ElevationDeg > ElevOffDeg)) return OffLowSun;
            float fade = s.Toggle * ElevationFade(i.ElevationDeg);
            if (!(fade > 0f)) return OffFading;
            if (!(i.SunColor.r + i.SunColor.g + i.SunColor.b > 0f)) return OffOvercast;
            PresetOf(s.Active, i.VramLow, out int map, out int refresh, out int steps, out float half, out float range);
            float strength = Mathf.Min(i.Strength, StrengthMax);
            row = Row(SigmaIn(strength, i.FogW), SigmaOut(strength, i.FogW), ZeroLevel(i.CamY, i.Density.y), range, i.SunColor, fade, i.TowardSun,
                      i.Density.z, i.Density.x, s.ICam, half);
            word = Word(map, refresh, steps);
            return On;
        }

        /// <summary>The frame constants of a sent row: lights.w bit 29, reserved0.z bits 8..15 = word, knobs.w bits 20..21 = the
        /// game buffer's resolution code. Run after RtDynamicLights.FillHint, RtAreaShadows.SafeFill and RtShafts.SafeFill.</summary>
        internal static void Pack(ref RtFrameConstants g, uint word, int resCode)
        {
            g.lights.w = LightsW(g.lights.w);
            g.reserved0.z = Reserved0Z(g.reserved0.z, word);
            g.knobs.w = KnobsW(g.knobs.w, resCode);
        }

        // ============================================================================================ state
        private static State _s;
        private static Inputs _in;
        private static RtLightDesc _row;
        private static uint _word;
        private static int _reason = OffFeature;
        internal static bool Wanted;      // PreCull decided a row (RT_FF_LIGHTS; RtShafts.Fit leaves a row for it)
        internal static bool RowSent;     // Fill packed the row (RtLamps.Submit appends it, RtShafts.RecordAdd adds the texture)
        internal static bool Broken;
        private static float _lastTime = -1f, _lastWeather = -100f;
        private static float _camYPrev; private static bool _haveCamY;
        private static float _fog, _fogMul = 1f, _sunHeight, _cloud, _fogginess;   // the weather inputs (census)
        private static bool _vramChecked, _vramLow;
        private static int _raidFrames;
        private static bool _censusDone;
        private static int _densityId = -1;

        // stats (10 s)
        private static readonly int[] _stReason = new int[ReasonCount];
        private static int _stFrames, _stSent;
        private static long _stTicks;
        private static float _lastLog = -100f;
        private static int _loggedReason = -1;

        private static bool Feature => RtHost.NativeSunShafts && RtHost.NativeLightShafts;

        /// <summary>RtShafts' readiness test runs for the sun too while this is true (cheap: settings and the feature word).</summary>
        internal static bool WantsAdd => Feature && !Broken && Quality != null && Quality.Value != RtSunShaftQuality.Off && RtFrame.F(Strength, 1f) > 0f;

        /// <summary>RT_FF_LIGHTS: the native side reads the light rows only with it.</summary>
        internal static uint FrameFlags() => Wanted || RowSent ? RtNative.FfLights : 0u;

        // ============================================================================================ guarded entry points
        /// <summary>RtCamera.OnPreCull, after RtShafts.SafePreCull: inputs, off rules, fades, this frame's row.</summary>
        internal static void SafePreCull(Camera cam)
        {
            Wanted = false; RowSent = false;
            if (!Feature) { _reason = OffFeature; return; }
            try { PreCull(cam); }
            catch (Exception e) { Fault("PreCull", e); }
        }

        /// <summary>RtCamera.Fill, after RtShafts.SafeFill: the budget, then lights.w / reserved0.z / knobs.w.</summary>
        internal static void SafeFill(ref RtFrameConstants g)
        {
            RowSent = false;
            if (!Wanted || Broken) return;
            try
            {
                long t0 = Stopwatch.GetTimestamp();
                int other = RtShafts.OtherRows(ref g);
                if (!Fits(other, RtShafts.RowCount)) { Wanted = false; _reason = OffBudget; _stReason[OffBudget]++; }
                else
                {
                    Pack(ref g, _word, RtShafts.ResCode);
                    RowSent = true;
                    _stSent++;
                }
                _stTicks += Stopwatch.GetTimestamp() - t0;
            }
            catch (Exception e) { Fault("Fill", e); RowSent = false; }
        }

        /// <summary>RtLamps.Submit: the row at desc[start] (right after the lamp-shaft rows); returns 1 or 0.</summary>
        internal static int CopyRow(RtLightDesc[] desc, int start)
        {
            if (!RowSent || desc == null || start < 0 || start >= desc.Length) return 0;
            desc[start] = _row;
            return 1;
        }

        /// <summary>RtShafts.EndFrame (OnPostRender and the PreRender paths that record nothing).</summary>
        internal static void EndFrame() { Wanted = false; RowSent = false; }

        /// <summary>RtShafts.Reset (detach, RT off, A/B): no row; the next start fades in again.</summary>
        internal static void Reset()
        {
            Wanted = false; RowSent = false;
            _s = default(State);
            _lastTime = -1f; _haveCamY = false;
        }

        /// <summary>RtShafts.EndRaid: census again next raid, an error is forgotten, the video memory check runs again.</summary>
        internal static void EndRaid()
        {
            Reset();
            Broken = false;
            _censusDone = false; _raidFrames = 0;
            _vramChecked = false; _vramLow = false;
            _lastWeather = -100f; _loggedReason = -1;
        }

        private static void Fault(string where, Exception e)
        {
            Wanted = false; RowSent = false;
            if (Broken) return;
            Broken = true;
            _reason = OffError;
            RtModule.Log("[sunshafts] error in " + where + ", sun shafts off for this raid: " + e);
        }

        // ============================================================================================ per frame
        private static void PreCull(Camera cam)
        {
            long t0 = Stopwatch.GetTimestamp();
            float now = Time.unscaledTime, dt = _lastTime < 0f ? 0f : Mathf.Min(now - _lastTime, 0.25f);
            _lastTime = now;
            _raidFrames++;
            Gather(cam, now);
            _reason = Decide(ref _s, ref _in, dt, out _row, out _word);
            Wanted = _reason == On;
            if (cam != null) { _camYPrev = cam.transform.position.y; _haveCamY = true; }
            if (!_censusDone && _raidFrames >= CensusFrame && !string.IsNullOrEmpty(RtScene.Map)) { _censusDone = true; Census(); }
            _stFrames++;
            if (!Wanted) _stReason[_reason]++;   // sent rows are counted in Fill (after the budget)
            _stTicks += Stopwatch.GetTimestamp() - t0;
            StatsTick(now);
        }

        /// <summary>The inputs of this frame: field reads only (no search); the weather four times per second.</summary>
        private static void Gather(Camera cam, float now)
        {
            ref Inputs i = ref _in;
            i.Feature = Feature;
            i.Broken = Broken;
            i.Setting = Quality != null ? (int)Quality.Value : 0;
            i.Strength = RtFrame.F(Strength, 1f);
            RtCalibMaps.Row cr = RtCalibMaps.Current;
            i.MapOff = MapOff(RtScene.Map, RtHideout.InHideout, cr.NoSun, cr.Underground);
            i.AddReady = RtShafts.AddReadyNow;

            Light sun = RtFrame.Sun;
            i.HaveSun = sun != null;
            i.Lit = i.HaveSun && RtFrame.SunLit(sun);
            if (i.HaveSun)
            {
                i.SunColor = sun.color * sun.intensity;   // the game's _LightColor (raw gamma, like the lamp-shaft rows)
                i.TowardSun = -sun.transform.forward;     // the direction the ray-traced sun shadows use (RtCamera sunDir)
            }
            else { i.SunColor = Color.black; i.TowardSun = Vector3.up; }
            i.Night = false;
            i.ElevationDeg = ElevationDeg(i.TowardSun.y);
            if (TOD_Sky.Instantiated)
            {
                TOD_Sky s = TOD_Sky.Instance;
                if (s != null)
                {
                    i.Night = s.IsNight;                               // the light is the moon
                    i.ElevationDeg = ElevationDeg(s.SunDirection.y);   // the real sun (the light itself stops at a minimum height)
                }
            }

            var em = EnvironmentManagerBase.Instance as EFT.EnvironmentEffect.EnvironmentManager;
            i.Indoor = em != null && em.Environment == global::EnvironmentType.Indoor;

            if (_densityId == -1) _densityId = Shader.PropertyToID("_Density");
            i.Density = Shader.GetGlobalVector(_densityId);
            i.CamY = _haveCamY ? _camYPrev : cam != null ? cam.transform.position.y : 0f;   // _Density was written with last frame's camera

            if (now - _lastWeather >= WeatherReadSeconds) { _lastWeather = now; ReadWeather(); }
            i.FogW = FogW(_fog, _fogMul);

            if (!_vramChecked && i.Setting >= 2)
            {
                RtStats st = RtOverlayInfo.Stats;
                if (st.vramBudgetMB > 0f)
                {
                    _vramChecked = true;
                    _vramLow = VramLow(st.vramBudgetMB, st.vramUsedMB);
                    if (_vramLow) RtModule.Log("[sunshafts] video memory is low (" + (st.vramBudgetMB - st.vramUsedMB).ToString("0", CultureInfo.InvariantCulture)
                                                + " MB free): High uses the Medium sun map (1024, 48 m) for this raid");
                }
            }
            i.VramLow = _vramLow;
        }

        private static void ReadWeather()
        {
            WeatherController wc = WeatherController.Instance;
            if (wc != null)
            {
                IWeatherCurve c = wc.WeatherCurve;
                if (c != null) { _fog = c.Fog; _cloud = c.Cloudiness; }
                _sunHeight = wc.SunHeight;
                _fogMul = wc.FogMultyplyer != null ? wc.FogMultyplyer.Evaluate(_sunHeight) : 1f;
            }
            else { _fog = 0f; _fogMul = 1f; _cloud = 0f; }
            _fogginess = -1f;
            if (TOD_Sky.Instantiated)
            {
                TOD_Sky s = TOD_Sky.Instance;
                if (s != null && s.Atmosphere != null) _fogginess = s.Atmosphere.Fogginess;
            }
        }

        // ============================================================================================ log
        private static string Inv(float v, string f) => v.ToString(f, CultureInfo.InvariantCulture);

        /// <summary>Once per raid, CensusFrame frames in: the game's inputs and the decision (one line, invariant numbers).</summary>
        internal static string CensusLine(string map, ref Inputs i, ref State s, int reason, float fog, float fogMul, float sunHeight, float fogginess, float cloud)
        {
            PresetOf(s.Active != 0 ? s.Active : i.Setting, i.VramLow, out int mc, out int rc, out int sc, out float half, out float range);
            var sb = new StringBuilder(640);
            sb.Append("[sunshafts] census: map ").Append(string.IsNullOrEmpty(map) ? "-" : map)
              .Append("; _Density (HeightFalloff ").Append(Inv(i.Density.x, "0.######")).Append(", camY-ZeroLevel ").Append(Inv(i.Density.y, "0.###"))
              .Append(", GlobalDensity ").Append(Inv(i.Density.z, "0.######")).Append(") ZeroLevel ").Append(Inv(ZeroLevel(i.CamY, i.Density.y), "0.###"))
              .Append("; weather fog ").Append(Inv(i.FogW, "0.####")).Append(" (curve fog ").Append(Inv(fog, "0.####")).Append(" x FogMultyplyer ").Append(Inv(fogMul, "0.###"))
              .Append(" at sun height ").Append(Inv(sunHeight, "0.###")).Append(")")
              .Append("; TOD fogginess ").Append(fogginess < 0f ? "-" : Inv(fogginess, "0.###")).Append(", cloudiness ").Append(Inv(cloud, "0.###"))
              .Append("; sun elevation ").Append(Inv(i.ElevationDeg, "0.0")).Append(" deg, colour (").Append(Inv(i.SunColor.r, "0.###")).Append(", ")
              .Append(Inv(i.SunColor.g, "0.###")).Append(", ").Append(Inv(i.SunColor.b, "0.###")).Append(") ").Append(i.HaveSun ? (i.Lit ? "lit" : "unlit") : "no light")
              .Append(", IsNight ").Append(i.Night ? "yes" : "no")
              .Append("; indoor ").Append(i.Indoor ? "yes" : "no").Append(" (I_cam ").Append(Inv(s.ICam, "0.##")).Append(')')
              .Append("; setting ").Append(((RtSunShaftQuality)Mathf.Clamp(i.Setting, 0, 2)).ToString()).Append(" (preset ").Append(RtPresets.Current.ToString()).Append(')')
              .Append(s.Active == 0 && i.Setting <= 0 ? "" : ", map " + MapSize(mc) + ", refresh every " + RefreshFrames(rc) + " frame(s), " + Steps(sc) + " steps, "
                      + Inv(half, "0") + " m" + (i.VramLow ? " (video memory low)" : ""))
              .Append("; strength ").Append(Inv(i.Strength, "0.00"))
              .Append("; sigma in ").Append(Inv(SigmaIn(i.Strength, i.FogW), "0.#####")).Append(", out ").Append(Inv(SigmaOut(i.Strength, i.FogW), "0.#####"))
              .Append("; state ").Append(reason == On ? "on" : "off: " + ReasonName[reason]);
            return sb.ToString();
        }

        private static void Census()
        {
            try { RtModule.Log(CensusLine(RtScene.Map, ref _in, ref _s, _reason, _fog, _fogMul, _sunHeight, _fogginess, _cloud)); }
            catch (Exception e) { RtModule.Log("[sunshafts] census failed: " + e.Message); }
        }

        /// <summary>The [stats] token: on, the off reason, or - without the feature.</summary>
        internal static string StatsToken() => Feature ? ReasonToken[_reason] : "-";

        private static void StatsTick(float now)
        {
            if (now - _lastLog < 10f) return;
            _lastLog = now;
            if (_stSent > 0)
            {
                double ms = _stFrames > 0 ? _stTicks * 1000.0 / Stopwatch.Frequency / _stFrames : 0.0;
                PresetOf(_s.Active, _in.VramLow, out int mc, out int rc, out int sc, out float half, out float range);
                var sb = new StringBuilder(320);   // once per 10 s
                sb.Append("[shafts] sun: ").Append(_stFrames).Append(" frames, row sent ").Append(_stSent);
                bool any = false;
                for (int k = 1; k < ReasonCount; k++)
                    if (_stReason[k] > 0) { sb.Append(any ? ", " : " (off: ").Append(ReasonToken[k]).Append(' ').Append(_stReason[k]); any = true; }
                if (any) sb.Append(')');
                sb.Append("; fade ").Append(Inv(_s.Toggle, "0.00")).Append(", elevation ").Append(Inv(_in.ElevationDeg, "0.0")).Append(" deg, I_cam ").Append(Inv(_s.ICam, "0.00"))
                  .Append(", fogW ").Append(Inv(_in.FogW, "0.###")).Append(", strength ").Append(Inv(_in.Strength, "0.00"))
                  .Append("; ").Append(((RtSunShaftQuality)_s.Active).ToString()).Append(" (map ").Append(MapSize(mc)).Append(", refresh ").Append(RefreshFrames(rc))
                  .Append(", ").Append(Steps(sc)).Append(" steps, ").Append(Inv(half, "0")).Append(" m)")
                  .Append("; main thread ").Append(ms.ToString("0.000", CultureInfo.InvariantCulture)).Append(" ms per frame");
                RtModule.Log(sb.ToString());
                _loggedReason = On;
            }
            else if (_stFrames > 0 && _reason != _loggedReason && _reason != OffFeature)
            {
                _loggedReason = _reason;   // each reason once, when it changes
                RtModule.Log("[shafts] sun: not running: " + ReasonName[_reason]);
            }
            _stFrames = _stSent = 0;
            for (int k = 0; k < ReasonCount; k++) _stReason[k] = 0;
            _stTicks = 0;
        }

        // ============================================================================================ offline test
        /// <summary>Offline test (test/SunShaftsTest.cs, Mono, no Unity): `frames` frames of Decide + Fits + Pack + CopyRow with
        /// changing weather, sun and indoor state. Returns bytes allocated, ms per frame and rows sent.</summary>
        internal static string OfflineBench(int frames)
        {
            var desc = new RtLightDesc[RtNative.MaxLights];
            var st = new State();
            var inp = new Inputs
            {
                Feature = true, Setting = 2, Strength = 1f, AddReady = true, HaveSun = true, Lit = true, ElevationDeg = 30f,
                SunColor = new Color(1f, 0.95f, 0.9f), TowardSun = new Vector3(0.3f, 0.5f, 0.81f).normalized,
                Density = new Vector4(0.001f, 10f, 0.002f, 0f), CamY = 12f, FogW = 0.1f,
            };
            var g = new RtFrameConstants();
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            int sent = 0;
            for (int f = 0; f < frames; f++)
            {
                inp.Indoor = (f / 40) % 2 == 0;
                inp.ElevationDeg = 3f + (f % 200) * 0.05f;
                inp.Night = (f % 1000) > 980;
                inp.Setting = (f / 300) % 3;
                inp.FogW = (f % 50) * 0.02f;
                RtLightDesc row; uint word;
                int r = Decide(ref st, ref inp, 0.016f, out row, out word);
                if (r != On || !Fits(f % 300, f % 17)) continue;
                g.reserved0.z = (uint)(f & 0xFF) | 0x00230000u;
                g.lights.w = (uint)f & 0xFFu;
                g.knobs.w = 0x200u;
                Pack(ref g, word, f & 1);
                desc[(f % 300 + f % 17) & 0xFF] = row;
                sent++;
            }
            long ticks = Stopwatch.GetTimestamp() - t0;
            long alloc = GC.GetAllocatedBytesForCurrentThread() - a0;
            return "alloc=" + alloc + " ms=" + (ticks * 1000.0 / Stopwatch.Frequency / Math.Max(frames, 1)).ToString("0.00000", CultureInfo.InvariantCulture) + " rows=" + sent;
        }
    }
}
