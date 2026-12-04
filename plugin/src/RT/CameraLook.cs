// CameraLook.cs - camera stage (1.5): the settings of our own camera stage and the per-frame RtCameraParams (ToastRT.h)
// built from them, the game's Prism values and the TOD light.
//
// Units: the game's frame is gamma-encoded; native decodes it with 2.2 and works in linear light. The game exposes its frame
// mean to Prism's middle grey (0.23 outdoors, 0.14 indoors, smoothed by EnvironmentManager) with an upper exposure limit of
// 0.9 (both in buffer units): in linear units the target is grey^2.2 and the limit is 0.9^2.2. "Interior darkening" keeps a
// share of the game's indoor step (1 = the game's 0.14, 0 = none) as a geometric blend of the two greys. The dark-scene boost
// raises the limit by whole photographic stops (log2 in linear units), only by day (smoothstep over the sun's elevation
// -6..+6 degrees); NVG / thermal never reach this code (the game's path runs there).
// Tuning (day, night and fog captures):
//   - the boost is for interiors: full where the game itself says indoors (its middle grey 0.14 = indoor share 1), OutdoorBoostShare
//     of it outdoors (Game colour: all of it). +1 stop everywhere put a day scene at 1.7-2.1x the game's brightness because the game
//     sits at its 0.9 cap outdoors too; the default 0.5 stop gives 1.05-1.17 Neutral / 0.99-1.06 Game (target 1.0-1.3), interiors
//     1.6 / 1.06;
//   - the middle grey comes from EnvironmentManager.PrismExposureOffset (what Prism itself reads every frame): while our stage runs,
//     PrismEffects.exposureMiddleGrey is not updated (Prism assigns it inside OnRenderImageInternal, which we skip), so the indoor
//     share stayed at its value from the last game-path frame (a day log showed "indoor 1.00" outdoors after spawning indoors);
//   - toe norm (ToeLo..ToeHi stops of luminance, camera.hlsl): dark saturated colours keep the grey curve's luminance (brightness
//     vs the game 0.88 -> 1.04 on the same frames); GameSat re-derived with it; glow 0.02 (0.03 put a wide veil of sky light into dark scenes).
// White balance (Neutral colour only): partial von Kries in CAT02 cone space from the TOD illuminant (sun colour x intensity
// x visibility + ambient colour, both decoded with 2.2; a 2 s frame-rate-independent mean) to D65, degree D = setting x
// (1 - indoor share) x day factor, the matrix scaled so the illuminant keeps its luminance.
// Main thread; no allocation per frame (the matrix scratch is static).
using System;
using BepInEx.Configuration;
using UnityEngine;

namespace ToastRT
{
    internal enum CameraColour { Neutral, Game }

    internal static class CameraLook
    {
        internal const string Section = Redstone.Sections.Rt + "10. Camera and light";   // section 10 (Camera and light), shared by several files
        // Calibration:
        // Calib = the log-mean meter (20..85 % window, PctLo/PctHi) against the game's arithmetic gamma mean on a sky-free day scene
        // (0.92; scenes with sky differ on purpose: the exposure no longer lets the sky darken the ground as much). The day capture
        // frames cannot set it (half sky, and the game sits at its 0.9 exposure limit there): kept. GameSat = mid-tone chroma of the
        // hue-preserving curve matched to the game's per-channel Filmic + B&F + Jason at the game's own exposure. Re-derived
        // on the real Prism input (Prism input of the day 'off' captures, 4 frames, + 5 synthetic scenes; the model checked against
        // the game's own Prism output to 0.001 code): 1.065 (1.079 was synthetic + 2 interiors; 1.116 came from the final output, a
        // pre-sky render-size buffer, wrong input).
        // Re-derived with the toe norm on the 'off' captures (Prism input, Prism validated): first day scene 1.095 (3 views x 2
        // frames + 5 synthetic), second 1.119 (2 views); without the toe norm it was 1.091 / 1.094. 1.10 = weighted to the first.
        internal const float Calib = 0.92f, GameSat = 1.10f;
        internal const float GreyOutdoor = 0.23f, GreyIndoor = 0.14f, Gamma = 2.2f;
        internal const float EvMin = -16f, PctLo = 0.20f, PctHi = 0.85f,   // window: sky pan 20 % sky -0.55 stop (game -1.63)
                              CentreSigma = 0.4f, CentreFloor = 0.25f, WhiteStart = 0.6f;
        internal const float WbSmoothSeconds = 2f;
        // Share of the dark-scene boost outdoors (indoor share 0). Neutral 0.6: 1.05-1.17x the game's day brightness at boost 0.5.
        // Game colour 1: without the game's BloomAndFlares veil its Filmic + LUT needs the whole +0.5 stop to sit at the game's
        // own brightness (0.99-1.06; with 0.6 it was 0.90-0.94).
        internal const float OutdoorBoostShare = 0.6f, OutdoorBoostShareGame = 1f;
        internal const float ToeLo = -5f, ToeHi = -1f;          // toe norm, stops of luminance from targetLin (RtCameraParams.toeNorm)
        internal const float DefaultBoost = 0.5f, DefaultGlow = 0.02f;   // first 1.5 defaults: 1 / 0.03
        /// The neutral curve: (stops from the target targetLin, display code) pairs, stops ascending (12 points).
        internal static readonly float[] NeutralPoints =
        {
            -14f, 0.026f, -10f, 0.03f, -7f, 0.042f, -4f, 0.104f, -2f, 0.25f, 0f, 0.53f, 1f, 0.725f, 2f, 0.835f, 3.5f, 0.915f, 5f, 0.958f, 7f, 0.986f, 10f, 1f,   // toe never below the game's own black (Filmic + Jason: code 0.026-0.030 at -14..-10 stops)
        };

        internal static ConfigEntry<bool> Stage, Dither, Hold, Verify;
        internal static ConfigEntry<CameraColour> Colour;
        internal static ConfigEntry<float> Glow, Boost, Interior, TauBright, TauDark, WhiteBalance, Vignette;

        /// <summary>Section "RT: 10. Camera and light" (from RtConfig.Bind).</summary>
        internal static void Bind(ConfigFile c)
        {
            Stage = c.Bind(Section, "Camera stage", true, D(
                "Our own camera instead of the game's: exposure that adapts both ways (never brighter at night), a soft lens glow around " +
                "bright lights instead of a haze over everything bright, lamps and sunsets keep their colour, no colour banding. Night " +
                "vision, thermal, menus and the hideout keep the game's camera. Only on your PC (Fika: others not affected).", 100));
            Colour = c.Bind(Section, "Camera colour", CameraColour.Neutral, D(
                "Neutral (photographic): colours as a camera would record them, with a gentle white balance. Game: the game's own colour filter " +
                "(its yellow-green 'Instagram' look) on top of our camera.", 99));
            Glow = c.Bind(Section, "Camera: lens glow", DefaultGlow, D(
                "How much light the lens spreads around bright sources (the sun, lamps, fire). It only moves light, it adds none. 0 = off.", 98,
                new AcceptableValueRange<float>(0f, 0.1f)));
            // New key (the old "Camera: dark-scene boost (stops)" applied everywhere and defaulted to 1; saved values of it stay unused)
            Boost = c.Bind(Section, "Camera: dark-scene boost, interiors (stops)", DefaultBoost, D(
                "By day, dark interiors may be brightened up to this many photographic stops over the game's limit (1 = twice as bright); " +
                "outdoors " + (OutdoorBoostShare * 100f).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " % of it in Neutral colour, all of it in Game colour " +
                "(which has no haze of its own to lift shadows). Never at night. " +
                "0 = the game's limit (it can only darken).", 97, new AcceptableValueRange<float>(0f, 1f)));
            Interior = c.Bind(Section, "Camera: interior darkening (share of the game step)", 0.5f, D(
                "The game exposes interiors darker than outdoors on purpose. 1 = the game's full step, 0.5 = half of it, 0 = none.", 96,
                new AcceptableValueRange<float>(0f, 1f)));
            TauBright = c.Bind(Section, "Camera: adaptation to brighter light (s)", 0.4f, D(
                "How fast the picture darkens when you step into bright light (time constant in seconds; the same at any frame rate).", 95,
                new AcceptableValueRange<float>(0.05f, 5f)));
            TauDark = c.Bind(Section, "Camera: adaptation to darker scenes (s)", 1.2f, D(
                "How fast the picture brightens when you step into a darker place (time constant in seconds; the same at any frame rate).", 94,
                new AcceptableValueRange<float>(0.05f, 5f)));
            WhiteBalance = c.Bind(Section, "Camera: white balance", 0.6f, D(
                "Neutral colour only: how much the camera corrects the colour of the daylight (1 = fully neutral, 0 = none). Sunsets stay warm " +
                "below 1; interiors and nights are not corrected.", 93, new AcceptableValueRange<float>(0f, 1f)));
            Vignette = c.Bind(Section, "Camera: vignette", 0.4f, D(
                "Natural corner darkening of a lens, following the field of view (weaker when aiming). 0 = off.", 92,
                new AcceptableValueRange<float>(0f, 2f)));
            Dither = c.Bind(Section, "Camera: dither", true, D(
                "Invisible fine noise against colour bands in night skies, fog and dark gradients.", 91));
            Hold = c.Bind(Section, "Camera: hold exposure", false, D(
                "For comparisons: the exposure stays where it is now. Turn off for play.", 90));
            Verify = c.Bind(Section, "Camera: verify D3D11 state (debug)", false, D(   // off by default: the first test raid ran 10 396 checks, 0 differences
                "Checks after every frame that the camera stage left the game's graphics state exactly as it was (about 30 microseconds); on " +
                "a difference it turns itself off for the session and logs why. For debugging; the first test raid found no difference.", 89));
        }

        private static ConfigDescription D(string text, int order, AcceptableValueBase range = null) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = order });

        internal static bool On => Stage != null && Stage.Value;
        internal static bool GameColour => Colour != null && Colour.Value == CameraColour.Game;
        private static float V(ConfigEntry<float> e, float def, float lo, float hi)
        {
            float v = e != null ? e.Value : def;
            return float.IsNaN(v) ? def : Mathf.Clamp(v, lo, hi);
        }

        // ------------------------------------------------------------------ pure parts (offline test by reflection)
        /// <summary>0 at night, 1 by day: smoothstep over the sun's elevation -6..+6 degrees.</summary>
        internal static float DayFactor(float sunElevationDeg)
        {
            if (float.IsNaN(sunElevationDeg)) return 0f;
            float t = Mathf.Clamp01((sunElevationDeg + 6f) / 12f);
            return t * t * (3f - 2f * t);
        }

        /// <summary>Share of "indoors" from the game's smoothed middle grey: 0 at 0.23 (outdoor), 1 at 0.14 (indoor).</summary>
        internal static float IndoorShare(float mg) =>
            float.IsNaN(mg) || mg <= 0f ? 0f : Mathf.Clamp01((GreyOutdoor - mg) / (GreyOutdoor - GreyIndoor));

        /// <summary>Linear target of the metered key: (0.23 (mg / 0.23)^interior)^2.2; mg &lt;= 0 / NaN = 0.23.</summary>
        internal static float TargetLin(float mg, float interior)
        {
            if (float.IsNaN(mg) || mg <= 0f) mg = GreyOutdoor;
            if (float.IsNaN(interior)) interior = 0f;
            interior = Mathf.Clamp01(interior);
            double g = GreyOutdoor * Math.Pow(mg / GreyOutdoor, interior);
            return (float)Math.Pow(g, Gamma);
        }

        /// <summary>log2 of the upper exposure: the game's limit in linear units (upper^2.2) + boost (clamped 0..1 stop) x day x
        /// (outdoorShare + (1 - outdoorShare) x indoor share) (full boost indoors, outdoorShare of it outdoors).</summary>
        internal static float EvMax(float upperLimit, float boostStops, float day, float indoor, float outdoorShare)
        {
            if (float.IsNaN(upperLimit) || upperLimit <= 0f) upperLimit = 0.9f;
            if (float.IsNaN(boostStops)) boostStops = 0f;
            if (float.IsNaN(day)) day = 0f;
            if (float.IsNaN(indoor)) indoor = 0f;
            if (float.IsNaN(outdoorShare)) outdoorShare = OutdoorBoostShare;
            outdoorShare = Mathf.Clamp01(outdoorShare);
            float share = outdoorShare + (1f - outdoorShare) * Mathf.Clamp01(indoor);
            return (float)(Gamma * Math.Log(upperLimit, 2.0)) + Mathf.Clamp01(boostStops) * Mathf.Clamp01(day) * share;
        }

        /// <summary>The game's smoothed middle grey as Prism reads it every frame (EnvironmentManager.PrismExposureOffset);
        /// PrismEffects.exposureMiddleGrey only when there is no EnvironmentManager (it is stale while our stage runs).</summary>
        internal static float MiddleGrey(PrismEffects prism)
        {
            try
            {
                var em = EFT.EnvironmentEffect.EnvironmentManager.Instance;
                if (em != null) { float g = em.PrismExposureOffset; if (g > 0f && !float.IsNaN(g)) return g; }
            }
            catch (Exception) { }
            return prism != null ? prism.exposureMiddleGrey : GreyOutdoor;
        }

        /// <summary>tan(half field of view) horizontal / vertical from the camera's vertical fov (degrees) and aspect.</summary>
        internal static void VignetteTans(float fovDeg, float aspect, out float tanX, out float tanY)
        {
            if (float.IsNaN(fovDeg) || fovDeg <= 0f || fovDeg >= 179f) fovDeg = 60f;
            if (float.IsNaN(aspect) || aspect <= 0f) aspect = 16f / 9f;
            tanY = (float)Math.Tan(fovDeg * 0.5 * Math.PI / 180.0);
            tanX = tanY * aspect;
        }

        // linear Rec.709 RGB <-> XYZ (D65), CAT02
        private static readonly double[] RgbToXyz = { 0.4124564, 0.3575761, 0.1804375, 0.2126729, 0.7151522, 0.0721750, 0.0193339, 0.1191920, 0.9503041 };
        private static readonly double[] Cat02 = { 0.7328, 0.4296, -0.1624, -0.7036, 1.6975, 0.0061, 0.0030, 0.0136, 0.9834 };
        private static readonly double[] XyzToRgb = Inv3(RgbToXyz), Cat02Inv = Inv3(Cat02);   // exact inverses (identity round trip)

        private static double[] Inv3(double[] m)
        {
            double a = m[0], b = m[1], c = m[2], d = m[3], e = m[4], f = m[5], g = m[6], h = m[7], i = m[8];
            double A = e * i - f * h, B = -(d * i - f * g), C = d * h - e * g, det = a * A + b * B + c * C;
            return new[] { A / det, -(b * i - c * h) / det, (b * f - c * e) / det, B / det, (a * i - c * g) / det, -(a * f - c * d) / det,
                           C / det, -(a * h - b * g) / det, (a * e - b * d) / det };
        }
        private static readonly double[] _a = new double[9], _b = new double[9];

        private static void Mul(double[] x, double[] y, double[] o)   // o = x y (o may not alias x or y)
        {
            for (int r = 0; r < 3; r++)
                for (int c = 0; c < 3; c++)
                    o[r * 3 + c] = x[r * 3] * y[c] + x[r * 3 + 1] * y[3 + c] + x[r * 3 + 2] * y[6 + c];
        }

        /// <summary>White balance matrix (row-major 3x3 into m9, linear Rec.709 RGB) adapting the illuminant (r, g, b) to D65 with
        /// degree d (0 = identity, 1 = full von Kries in CAT02), scaled so the illuminant keeps its luminance. False (and identity)
        /// for an invalid illuminant. No allocation.</summary>
        internal static bool WbMatrix(double r, double g, double b, double d, double[] m9)
        {
            for (int i = 0; i < 9; i++) m9[i] = i % 4 == 0 ? 1.0 : 0.0;
            if (double.IsNaN(d) || d <= 0.0) return true;
            if (d > 1.0) d = 1.0;
            if (!(r >= 0.0 && g >= 0.0 && b >= 0.0) || double.IsInfinity(r + g + b)) return false;
            double y = 0.2126729 * r + 0.7151522 * g + 0.0721750 * b;
            if (!(y > 1e-9)) return false;
            r /= y; g /= y; b /= y;
            // cone responses of the (Y = 1) illuminant and of D65 white (RGB 1, 1, 1)
            double X = RgbToXyz[0] * r + RgbToXyz[1] * g + RgbToXyz[2] * b, Y = RgbToXyz[3] * r + RgbToXyz[4] * g + RgbToXyz[5] * b, Z = RgbToXyz[6] * r + RgbToXyz[7] * g + RgbToXyz[8] * b;
            double Xd = RgbToXyz[0] + RgbToXyz[1] + RgbToXyz[2], Yd = RgbToXyz[3] + RgbToXyz[4] + RgbToXyz[5], Zd = RgbToXyz[6] + RgbToXyz[7] + RgbToXyz[8];
            double gain0 = 0, gain1 = 0, gain2 = 0;
            for (int i = 0; i < 3; i++)
            {
                double lw = Cat02[i * 3] * X + Cat02[i * 3 + 1] * Y + Cat02[i * 3 + 2] * Z;
                double ld = Cat02[i * 3] * Xd + Cat02[i * 3 + 1] * Yd + Cat02[i * 3 + 2] * Zd;
                if (!(lw > 1e-9)) { for (int k = 0; k < 9; k++) m9[k] = k % 4 == 0 ? 1.0 : 0.0; return false; }
                double gn = d * (ld / lw) + (1.0 - d);
                if (i == 0) gain0 = gn; else if (i == 1) gain1 = gn; else gain2 = gn;
            }
            // M = XyzToRgb Cat02Inv diag(gain) Cat02 RgbToXyz
            for (int i = 0; i < 9; i++) _a[i] = Cat02[i] * (i < 3 ? gain0 : i < 6 ? gain1 : gain2);
            Mul(_a, RgbToXyz, _b);        // diag Cat02 RgbToXyz
            Mul(Cat02Inv, _b, _a);
            Mul(XyzToRgb, _a, m9);
            // keep the luminance of the illuminant
            double ro = m9[0] * r + m9[1] * g + m9[2] * b, go = m9[3] * r + m9[4] * g + m9[5] * b, bo = m9[6] * r + m9[7] * g + m9[8] * b;
            double yo = 0.2126729 * ro + 0.7151522 * go + 0.0721750 * bo;
            if (!(yo > 1e-9)) { for (int k = 0; k < 9; k++) m9[k] = k % 4 == 0 ? 1.0 : 0.0; return false; }
            double s = 1.0 / yo;   // the illuminant was normalised to Y = 1
            for (int i = 0; i < 9; i++) m9[i] *= s;
            return true;
        }

        // ------------------------------------------------------------------ per frame
        private static readonly double[] _wb = { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
        private static double _illR = -1, _illG, _illB;   // smoothed illuminant (Y = 1); _illR < 0 = none yet
        internal static float DayNow = 1f, IndoorNow;      // log / tests
        internal static bool WbValid;

        /// <summary>Main thread, every frame (PrismHooks.Tick): day factor and the smoothed TOD illuminant. Never throws.</summary>
        internal static void Tick(float dt)
        {
            try
            {
                float elev = 90f, sunW = 0f;
                double r = 0, g = 0, b = 0;
                bool have = false;
                if (TOD_Sky.Instantiated)
                {
                    TOD_Sky s = TOD_Sky.Instance;
                    if (s != null)
                    {
                        elev = 90f - s.SunZenith;
                        float vis = 1f;
                        try { if (TODSkyProvider.Instance != null) vis = Mathf.Clamp01(TODSkyProvider.Instance.SunVisibility); } catch (Exception) { }
                        Light l = s.Components != null ? s.Components.LightSource : null;
                        sunW = s.IsNight || l == null ? 0f : Mathf.Max(0f, l.intensity) * vis;
                        Color sc = s.SunLightColor, ac = s.AmbientColor;
                        r = sunW * Math.Pow(Math.Max(0f, sc.r), Gamma) + Math.Pow(Math.Max(0f, ac.r), Gamma);
                        g = sunW * Math.Pow(Math.Max(0f, sc.g), Gamma) + Math.Pow(Math.Max(0f, ac.g), Gamma);
                        b = sunW * Math.Pow(Math.Max(0f, sc.b), Gamma) + Math.Pow(Math.Max(0f, ac.b), Gamma);
                        double y = 0.2126729 * r + 0.7151522 * g + 0.0721750 * b;
                        if (y > 1e-9 && !double.IsNaN(y) && !double.IsInfinity(y)) { r /= y; g /= y; b /= y; have = true; }
                    }
                }
                DayNow = DayFactor(elev);
                if (!have) return;
                if (_illR < 0) { _illR = r; _illG = g; _illB = b; return; }
                double a = 1.0 - Math.Exp(-Math.Max(0f, Math.Min(dt, 0.1f)) / WbSmoothSeconds);
                _illR += (r - _illR) * a; _illG += (g - _illG) * a; _illB += (b - _illB) * a;
            }
            catch (Exception) { }
        }

        internal static void ResetIlluminant() { _illR = -1; }

        /// <summary>Fills p for this frame (everything except texLut, which PrismHooks sets). No allocation.</summary>
        internal static void Build(ref PrismHooks.RtCameraParams p, PrismEffects prism, Camera cam, float dt, bool reset, float lutAmount)
        {
            p.structSize = PrismHooks.CameraParamsSize;
            bool game = GameColour;
            p.flags = (Hold != null && Hold.Value ? PrismHooks.CamHold : 0u) | (reset ? PrismHooks.CamReset : 0u);
            p.dt = float.IsNaN(dt) ? 0f : Mathf.Clamp(dt, 0f, 0.1f);
            p.frameIndex = (uint)Time.frameCount;
            p.colour = game ? 1u : 0u;
            p.lutAmount = game ? Mathf.Clamp01(lutAmount) : 0f;
            float mg = MiddleGrey(prism);   // not the stale Prism field
            IndoorNow = IndoorShare(mg);
            p.targetLin = TargetLin(mg, V(Interior, 0.5f, 0f, 1f));
            p.calib = Calib;
            p.evMin = EvMin;
            p.evMax = EvMax(prism != null ? prism.exposureUpperLimit : 0.9f, V(Boost, DefaultBoost, 0f, 1f), DayNow, IndoorNow, game ? OutdoorBoostShareGame : OutdoorBoostShare);
            p.tauBright = V(TauBright, 0.4f, 0.05f, 5f);
            p.tauDark = V(TauDark, 1.2f, 0.05f, 5f);
            p.pctLo = PctLo; p.pctHi = PctHi;
            p.centreSigma = CentreSigma; p.centreFloor = CentreFloor;
            p.evFixed = 0f;
            p.glow = V(Glow, DefaultGlow, 0f, 0.1f);
            // white balance: Neutral colour, by day, outdoors
            double dEff = game ? 0.0 : V(WhiteBalance, 0.6f, 0f, 1f) * (1f - IndoorNow) * DayNow;
            WbValid = _illR >= 0 && WbMatrix(_illR, _illG, _illB, dEff, _wb);
            if (!WbValid) WbMatrix(1, 1, 1, 0, _wb);
            p.wb0 = (float)_wb[0]; p.wb1 = (float)_wb[1]; p.wb2 = (float)_wb[2]; p.wb3 = 0f;
            p.wb4 = (float)_wb[3]; p.wb5 = (float)_wb[4]; p.wb6 = (float)_wb[5]; p.wb7 = 0f;
            p.wb8 = (float)_wb[6]; p.wb9 = (float)_wb[7]; p.wb10 = (float)_wb[8]; p.wb11 = 0f;
            p.sat = game ? GameSat : 1f;
            p.whiteStart = WhiteStart;
            float fov = cam != null ? cam.fieldOfView : 60f, aspect = cam != null ? cam.aspect : 16f / 9f;
            VignetteTans(fov, aspect, out p.vigTanX, out p.vigTanY);
            p.vigPow = V(Vignette, 0.4f, 0f, 2f);
            p.ditherLsb = Dither == null || Dither.Value ? 1f : 0f;
            Vector3 tv = prism != null ? prism.toneValues : new Vector3(7f, 0.3f, 0.3f), sv = prism != null ? prism.secondaryToneValues : new Vector3(-0.05f, 0.25f, 0f);
            p.game0 = tv.x; p.game1 = tv.y; p.game2 = tv.z; p.game3 = sv.x; p.game4 = sv.y; p.game5 = sv.z;
            float[] n = NeutralPoints;
            p.n0 = n[0]; p.n1 = n[1]; p.n2 = n[2]; p.n3 = n[3]; p.n4 = n[4]; p.n5 = n[5]; p.n6 = n[6]; p.n7 = n[7];
            p.n8 = n[8]; p.n9 = n[9]; p.n10 = n[10]; p.n11 = n[11]; p.n12 = n[12]; p.n13 = n[13]; p.n14 = n[14]; p.n15 = n[15];
            p.n16 = n[16]; p.n17 = n[17]; p.n18 = n[18]; p.n19 = n[19]; p.n20 = n[20]; p.n21 = n[21]; p.n22 = n[22]; p.n23 = n[23];
            p.neutralCount = (uint)(n.Length / 2);
            p.toeLo = ToeLo; p.toeHi = ToeHi;   // both colour modes
            p.reserved2 = 0;
        }
    }
}
