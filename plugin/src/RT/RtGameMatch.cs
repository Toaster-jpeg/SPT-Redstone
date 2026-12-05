// "Game match": a brightness bound applied in the composite (composite.hlsl). Per pixel, the image with ray tracing is kept
// within [darkest, brightest] x the game's own lighting of that pixel (the game's ambient, estimated from its SH and indoor
// mask), with a soft knee; contact shadows (RT AO) are applied after the bound. Tint moves the added light toward the game's
// ambient colour. Sent in RtFrameConstants.reserved1 = (strength, darkest, brightest, tint); strength 0 disables the bound.
// Needs the game's indoor texture, which RtLamps copies while this is on.
//
// Lighting look (1.5): "RT: 10. Camera and light > Lighting look" = Game / Balanced / Realistic (default Realistic).
//   Game      = the bound above, bit for bit the 1.4 picture (RT_CF_LOOK clear).
//   Balanced / Realistic = GameMatch.hlsli: RT_CF_LOOK (+ RT_CF_LOOK_FLOOR) in mode.x and reserved1 as four f16 pairs
//     (lo half = environment, hi half = characters): x (strength | linear sum), y darkest, z brightest, w tint.
//     Environment: the look's band (tables below) and the linear sum of our light; characters and hands (the 1.4
//     stencil mask t26, RT_EXT_LOOK_GUARD) always keep the "Game match" band above with the gamma sum. Readability floor
//     (default on): where the game's own picture is dark, the band becomes [1, 1.20] (never darker than the game's fill).
//   The look runs only on the main view, only with the DLL word "lighting-look", and only on frames whose character mask was
//   written (RtStencilMask is wanted while the look is on); otherwise the frame gets the Game look (never the look unguarded).
//   The scope view (RtScopeCamera) always gets the Game look: it has no character mask.
//
// Fog ease (1.5): in fog the look eases toward the Game band. Measured on fog captures (10:00, weather fog 0.035):
//   Realistic came out too dark (final picture 0.80 / 0.69 of the Game look; pre-post 0.84 / 0.79). Cause: in fog
//   the game's own colour in shade is about 2.4x brighter (Customs covered pixels: in.color median 0.050 vs 0.020 on the clear
//   day, same SH and sun colour), so a third of the covered pixels pass the readability floor's "lit" threshold and get
//   Realistic's darkest 0.10, while our GI there is the clear-day GI (the fog's diffuse sky light is not in it); TOD fog and
//   Prism come after the composite and stretch that shade difference further (the shade sits in the tonemap toe). Rule:
//   h = smoothstep(HazeFogClear, HazeFogFull, weather fog) x "Lighting look: in fog, ease toward the Game look"; the environment band
//   (darkest only upward, brightest, tint, linear sum) moves toward the Game band by h. The readability floor stays. Fog 0.004
//   (NoFog, nearly every SPT raid) gives h = 0: constants bit-identical to the look without the ease; Faint fog 0.015 about 0.5;
//   Fog 0.035 and above 1 (pair model on the fog captures: brightness pinned 1.16 / 1.14, final-display estimate 1.04 / 1.03). Keyed on the weather's fog
//   (WeatherCurve.Fog, what the bots read), not on TOD GlobalDensity, so it also holds with "Weather: Game".
// Overcast ease (1.5.3 RAINSTAB): the same ease when the day is overcast. Found in 1.5.3 testing (Customs, cloudiness 0.63,
//   rain 0.29, fog 0.0013 -> fog ease 0): the picture was too dark in overcast rain. With no direct sun all light is the sky's: the game's
//   sun light is at intensity 0 from cloudiness 0.4 (TOD Fogginess 1; with "Weather: Follow weather" the sun shines between
//   clouds up to 0.3, WeatherLook.SunFogginess), so the look's deep shade (Realistic darkest 0.10) has no sunlit contrast to
//   sit against and the whole picture goes dark. Weight o = smoothstep(CloudFullSun 0.3, CloudNoSun 0.4, WeatherCurve.Cloudiness)
//   x a day ramp on the sun's height (sin elevation -0.10 .. +0.05: the look at night, N1, is not touched; no jump at dusk),
//   x "Lighting look: when overcast, ease toward the Game look" (default 1). The ease weight is max(fog, overcast).
//   Clear and partly cloudy days (cloudiness <= 0.3) give o = 0: constants bit-identical to 1.5.2.
using BepInEx.Configuration;
using EFT.Weather;
using UnityEngine;

namespace ToastRT
{
    /// The "Lighting look" choices.
    internal enum RtLightingLook { Game = 0, Balanced = 1, Realistic = 2 }

    internal static class RtGameMatch
    {
        internal static ConfigEntry<float> Strength, Darkest, Brightest, Tint;
        internal static ConfigEntry<bool> IndoorBlend;
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        private struct FloatBits { [System.Runtime.InteropServices.FieldOffset(0)] public float f; [System.Runtime.InteropServices.FieldOffset(0)] public uint u; }
        private static FloatBits _bits;
        private static bool _blurLogged;

        private static ConfigDescription D(string text, AcceptableValueBase range, int order) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = order });

        // ---- Lighting look settings and band tables -------------------------------------------------------------------------
        internal const string SLook = Redstone.Sections.Rt + "10. Camera and light";   // shared section (F12 group "Ray tracing: brightness and look")
        internal static ConfigEntry<RtLightingLook> Look;
        internal static ConfigEntry<bool> ReadabilityFloor;
        internal static ConfigEntry<float> OvDarkest, OvBrightest, OvTint, OvLinear;
        internal static ConfigEntry<float> FogEase, OvercastEase;
        /// The cloudiness (WeatherCurve.Cloudiness) at which the overcast ease starts and is full: the sun's own light between
        /// the clouds goes from full to none over this range (WeatherLook.CloudFullSun / CloudNoSun; the game's TOD Fogginess is 1 from 0.4).
        internal const float OvercastClear = 0.3f, OvercastFull = 0.4f;
        /// sin(sun elevation) over which the overcast ease fades in at dawn and out at dusk (night keeps the look's own shade).
        internal const float OvercastNightY = -0.10f, OvercastDayY = 0.05f;
        /// The weather fog (WeatherCurve.Fog) at which the fog ease starts (the game's NoFog) and is full (the
        /// density of the 150 m fog visibility cap, WeatherLook.DensityCap(); between Faint 0.015 and Fog 0.035).
        internal const float HazeFogClear = 0.004f, HazeFogFull = 0.026f;

        /// One environment band: darkest, brightest, tint, linear sum (0 = the game's gamma sum, 1 = linear).
        internal struct Band
        {
            internal float Lo, Hi, Tint, Linear;
            internal Band(float lo, float hi, float tint, float linear) { Lo = lo; Hi = hi; Tint = tint; Linear = linear; }
        }
        /// Chosen on Customs captures: Balanced halfway, Realistic = our light nearly unbounded where the game's picture is lit
        /// (a trench scene within 3 %, the linear sum within 2 % on lit surfaces), always with the readability floor in dark
        /// places (brightness >= 0.94x vanilla on every capture frame).
        internal static readonly Band BandBalanced = new Band(0.75f, 1.40f, 0.30f, 0.5f);
        internal static readonly Band BandRealistic = new Band(0.10f, 1.70f, 0.10f, 1.0f);

        internal static void Bind(ConfigFile c)
        {
            Strength = c.Bind(RtConfig.S1, "Game match", 1f, D(
                // where RT would be darker or brighter than the band, the indirect light is pulled softly to the band's edge (AO kept)
                "Keeps ray-traced light close to the game's own brightness, so nothing gets much darker or brighter than you are used to " +
                "(corner shading is kept). 1 = on, 0 = off (ray tracing's own brightness). No cost.",
                new AcceptableValueRange<float>(0f, 1f), 30));
            Darkest = c.Bind(RtConfig.S1, "Game match: darkest", 0.92f, D(
                // applied in the composite before tone mapping, so 0.92 ends up at about 0.80 on screen
                "How much darker than the game's own lighting ray tracing may be (0.92 = a little darker).",
                new AcceptableValueRange<float>(0.1f, 1f), 29));
            Brightest = c.Bind(RtConfig.S1, "Game match: brightest", 1.20f, D(
                "How much brighter than the game's own lighting ray tracing may be (1.20 = 20 % brighter).",
                new AcceptableValueRange<float>(1f, 4f), 28));
            Tint = c.Bind(RtConfig.S1, "Game match: tint", 0.5f, D(
                "Colour of the bounce light: 0 = ray tracing's own colours, 1 = the game's ambient colour.",
                new AcceptableValueRange<float>(0f, 1f), 27));
            IndoorBlend = c.Bind(RtConfig.S1, "Game match: indoor blend", true, new ConfigDescription(
                // the reference includes the game's indoor blend toward the sky seen from above, as in its ambient shader
                "Fine-tuning of the brightness match indoors. Leave on.", null,
                new Redstone.ConfigurationManagerAttributes { Order = 26, IsAdvanced = true }));
            BindLook(c);
        }

        /// "RT: 10. Camera and light" rows.
        internal static void BindLook(ConfigFile c)
        {
            Look = c.Bind(SLook, "Lighting look", RtLightingLook.Realistic, new ConfigDescription(
                "How much ray-traced shade and bounce colour shows. Game = as in 1.4. Balanced = in between. Realistic = real shade " +
                "under roofs, vehicles and in alleys, colour bleeding from brick and grass, light that adds up like real light. Players " +
                "keep the game's look and dark places never get darker than the game's own lighting. No cost. The Quality preset " +
                "never changes it.",
                null, new Redstone.ConfigurationManagerAttributes { Order = 300 }));
            ReadabilityFloor = c.Bind(SLook, "Lighting look: keep dark places readable", true, new ConfigDescription(
                // RT_CF_LOOK_FLOOR: where the game's own picture is dark the band becomes [1, 1.20] and the sum stays the game's
                "Balanced / Realistic: where the game's own picture is dark (rooms, night, deep shade) ray tracing never takes away the " +
                "game's own fill light (corner shading stays). Off = the look's band everywhere (can be much darker). Leave on.",
                null, new Redstone.ConfigurationManagerAttributes { Order = 299, IsAdvanced = true }));
            OvDarkest = c.Bind(SLook, "Lighting look: darkest override", -1f, new ConfigDescription(
                "Tuning: overrides the chosen look's darkest ratio for the surroundings (Balanced 0.75, Realistic 0.10). -1 = the look's own value.",
                new AcceptableValueRange<float>(-1f, 1f), new Redstone.ConfigurationManagerAttributes { Order = 298, IsAdvanced = true }));
            OvBrightest = c.Bind(SLook, "Lighting look: brightest override", -1f, new ConfigDescription(
                "Tuning: overrides the chosen look's brightest ratio (Balanced 1.40, Realistic 1.70). -1 = the look's own value.",
                new AcceptableValueRange<float>(-1f, 4f), new Redstone.ConfigurationManagerAttributes { Order = 297, IsAdvanced = true }));
            OvTint = c.Bind(SLook, "Lighting look: tint override", -1f, new ConfigDescription(
                "Tuning: overrides the chosen look's pull toward the game's ambient colour (Balanced 0.30, Realistic 0.10). -1 = the look's own value.",
                new AcceptableValueRange<float>(-1f, 1f), new Redstone.ConfigurationManagerAttributes { Order = 296, IsAdvanced = true }));
            OvLinear = c.Bind(SLook, "Lighting look: linear light sum override", -1f, new ConfigDescription(
                "Tuning: how far our bounce light adds to the game's light like real light (1) instead of in the game's gamma space (0) " +
                "(Balanced 0.5, Realistic 1). -1 = the look's own value.",
                new AcceptableValueRange<float>(-1f, 1f), new Redstone.ConfigurationManagerAttributes { Order = 295, IsAdvanced = true }));
            FogEase = c.Bind(SLook, "Lighting look: in fog, ease toward the Game look", 1f, new ConfigDescription(
                // HazeWeight(WeatherCurve.Fog) x this; the environment band moves toward the Game band (HazeBand)
                "Balanced / Realistic: in foggy weather light comes from all around, so shade is not as deep. 1 = the look eases toward " +
                "the game's own look as the fog thickens (fully in real fog, about half in faint fog; clear weather is not affected), " +
                "0 = the look's own shade in fog too (can be much darker than the game). Leave at 1.",
                new AcceptableValueRange<float>(0f, 1f), new Redstone.ConfigurationManagerAttributes { Order = 294, IsAdvanced = true }));
            OvercastEase = c.Bind(SLook, "Lighting look: when overcast, ease toward the Game look", 1f, new ConfigDescription(
                // RAINSTAB: OvercastWeight(cloudiness, sun height) x this; max with the fog ease
                "Balanced / Realistic: on an overcast day (no direct sun, also in rain) all light comes from the sky, so shade is not as " +
                "deep. 1 = the look eases toward the game's own look as the clouds close (clear and partly cloudy days and nights are " +
                "not affected), 0 = the look's own shade when overcast too (can be much darker than the game). Leave at 1.",
                new AcceptableValueRange<float>(0f, 1f), new Redstone.ConfigurationManagerAttributes { Order = 293, IsAdvanced = true }));
        }

        // ---- the fog ease ------------------------------------------------------------------------------------------------------
        /// Pure: 0 at and below HazeFogClear, 1 at and above HazeFogFull, smoothstep between.
        internal static float HazeWeight(float fog)
        {
            if (float.IsNaN(fog) || float.IsInfinity(fog)) return 0f;
            float t = Mathf.Clamp01((fog - HazeFogClear) / (HazeFogFull - HazeFogClear));
            return t * t * (3f - 2f * t);
        }

        /// Pure: the environment band moved toward the Game band (gameLo / gameHi / gameTint, gamma sum) by h.
        /// Darkest only ever rises (a look darkest above the Game's stays), brightest never below darkest.
        internal static Band HazeBand(Band b, float gameLo, float gameHi, float gameTint, float h)
        {
            h = Mathf.Clamp01(h);
            if (h <= 0f) return b;
            float lo = b.Lo + (Mathf.Max(b.Lo, gameLo) - b.Lo) * h;
            float hi = b.Hi + (gameHi - b.Hi) * h;
            return new Band(lo, Mathf.Max(hi, lo), b.Tint + (gameTint - b.Tint) * h, b.Linear * (1f - h));
        }

        /// Pure (RAINSTAB): the overcast weight: smoothstep(OvercastClear, OvercastFull, cloudiness) x the day ramp on sunY = sin(sun
        /// elevation) (0 at and below OvercastNightY, 1 from OvercastDayY). NaN -> 0.
        internal static float OvercastWeight(float cloudiness, float sunY)
        {
            if (float.IsNaN(cloudiness) || float.IsInfinity(cloudiness) || float.IsNaN(sunY) || float.IsInfinity(sunY)) return 0f;
            float t = Mathf.Clamp01((cloudiness - OvercastClear) / (OvercastFull - OvercastClear));
            float d = Mathf.Clamp01((sunY - OvercastNightY) / (OvercastDayY - OvercastNightY));
            return t * t * (3f - 2f * t) * (d * d * (3f - 2f * d));
        }

        private static int _fogFrame = -1;
        private static float _fog, _haze, _cloud, _overcast, _overcastW;
        /// This frame's overcast weight without the setting (RtWeatherBoost uses it too). 0 outside a raid.
        internal static float OvercastRaw() { HazeNow(); return _overcastW; }
        /// This frame's ease weight: max(HazeWeight(the weather's fog) x the fog setting, OvercastWeight x the overcast setting)
        /// (0 outside a raid / without a weather controller).
        internal static float HazeNow()
        {
            int f = Time.frameCount;
            if (f == _fogFrame) return _haze;
            _fogFrame = f; _fog = 0f; _cloud = 0f; _overcastW = 0f;
            try
            {
                WeatherController wc = WeatherController.Instance;
                IWeatherCurve c = wc != null ? wc.WeatherCurve : null;
                if (c != null)
                {
                    _fog = c.Fog;
                    _cloud = c.Cloudiness;
                    float sunY = TOD_Sky.Instantiated && TOD_Sky.Instance != null ? TOD_Sky.Instance.SunDirection.y : -1f;
                    _overcastW = OvercastWeight(_cloud, sunY);
                }
            }
            catch (System.Exception) { _fog = 0f; _overcastW = 0f; }
            float fog = HazeWeight(_fog) * Mathf.Clamp01(RtFrame.F(FogEase, 1f));
            _overcast = _overcastW * Mathf.Clamp01(RtFrame.F(OvercastEase, 1f));
            _haze = Mathf.Max(fog, _overcast);
            return _haze;
        }
        // ---- end fog ease

        internal static bool On => Strength != null && Strength.Value > 0f;

        // ---- Lighting look state ---------------------------------------------------------------------------------------------
        /// The chosen look (Game without the setting: offline tests and older settings files resolve to the default via Bind).
        internal static RtLightingLook Chosen => Look != null ? Look.Value : RtLightingLook.Game;
        /// The DLL understands RT_CF_LOOK / RT_EXT_LOOK_GUARD.
        internal static bool LookAvailable => RtHost.HasNativeFeature(RtNative.FeatureLightingLook) && RtHost.HasNativeFeature(RtNative.FeatureStencilMask)
                                              && RtHost.HasNativeFeature(RtNative.FeatureFrameExt);
        /// RtStencilMask is wanted (RT_FF_STENCIL at PREWARM) while a look other than Game is chosen and the bound is on.
        internal static bool WantsStencil => Chosen != RtLightingLook.Game && On && LookAvailable && RtCalibMaps.Current.Bound != RtCalibMaps.BoundOff
                                             && RtCalibMaps.Current.Bound != RtCalibMaps.BoundFrame;   // no look on maps without the ambient bound
        /// Set by RtCamera.Fill each frame: the character mask is written this frame (RtStencilMask.Ready).
        internal static bool GuardThisFrame;
        internal static RtLightingLook LastSent = (RtLightingLook)(-1);
        private static string _lastWhy = "";

        /// The environment band of a look, with the advanced overrides (-1 = the look's own value).
        internal static Band BandOf(RtLightingLook look)
        {
            Band b = look == RtLightingLook.Realistic ? BandRealistic : look == RtLightingLook.Balanced ? BandBalanced
                   : new Band(RtFrame.F(Darkest, 0.92f), RtFrame.F(Brightest, 1.2f), RtFrame.F(Tint, 0.5f), 0f);
            float v;
            if ((v = RtFrame.F(OvDarkest, -1f)) >= 0f) b.Lo = v;
            if ((v = RtFrame.F(OvBrightest, -1f)) >= 0f) b.Hi = v;
            if ((v = RtFrame.F(OvTint, -1f)) >= 0f) b.Tint = v;
            if ((v = RtFrame.F(OvLinear, -1f)) >= 0f) b.Linear = v;
            b.Lo = Mathf.Clamp(b.Lo, 0.1f, 1f); b.Hi = Mathf.Max(b.Hi, b.Lo); b.Tint = Mathf.Clamp01(b.Tint); b.Linear = Mathf.Clamp01(b.Linear);
            return b;
        }

        /// IEEE half (round to nearest even), enough for 0..65504; NaN -> 0.
        internal static uint Half(float f)
        {
            if (float.IsNaN(f)) return 0u;
            _bits.f = f;
            uint x = _bits.u, sign = (x >> 16) & 0x8000u;
            int e = (int)((x >> 23) & 0xFF) - 127 + 15;
            uint mant = x & 0x7FFFFFu;
            if (e >= 31) return sign | 0x7BFFu;                       // clamp to the largest finite half
            if (e <= 0)
            {
                if (e < -10) return sign;
                mant |= 0x800000u;
                int shift = 14 - e;
                uint hm = mant >> shift, rem = mant & ((1u << shift) - 1u), half = 1u << (shift - 1);
                if (rem > half || (rem == half && (hm & 1u) != 0u)) hm++;
                return sign | hm;
            }
            uint h = sign | ((uint)e << 10) | (mant >> 13);
            uint r = mant & 0x1FFFu;
            if (r > 0x1000u || (r == 0x1000u && (h & 1u) != 0u)) h++;    // may carry into the exponent: still correct
            return h;
        }
        internal static float HalfToFloat(uint h)
        {
            uint s = (h & 0x8000u) << 16, e = (h >> 10) & 0x1Fu, m = h & 0x3FFu;
            if (e == 0u) { float v = m * (1f / 16777216f); return s != 0 ? -v : v; }
            _bits.u = s | ((e + 112u) << 23) | (m << 13);
            return _bits.f;
        }
        /// Two halves in one float's bits (lo | hi << 16), as GameMatch.hlsli RtLookH reads them.
        internal static float Pack(float lo, float hi) { _bits.u = Half(lo) | (Half(hi) << 16); return _bits.f; }

        /// The look's reserved1 (environment | characters) and mode.x bits. Pure: used by FillConstants and the offline test.
        internal static Vector4 LookReserved1(float strength, Band env, float charLo, float charHi, float charTint)
        {
            float k = Mathf.Clamp01(strength);
            return new Vector4(Pack(k, env.Linear), Pack(env.Lo, Mathf.Clamp(charLo, 0.1f, 1f)), Pack(env.Hi, Mathf.Max(charHi, charLo)),
                               Pack(env.Tint, Mathf.Clamp01(charTint)));
        }

        /// Called by RtCamera.Fill after the other constant writers (RtDynamic zeroes reserved1). scope = the optic camera (view 1).
        internal static void FillConstants(ref RtFrameConstants g) => FillConstants(ref g, false);
        internal static void FillConstants(ref RtFrameConstants g, bool scope)
        {
            float lo = Mathf.Clamp(RtFrame.F(Darkest, 0.92f), 0.1f, 1f), hi = Mathf.Max(RtFrame.F(Brightest, 1.2f), lo);
            RtCalibMaps.Row row = RtCalibMaps.Current;
            g.mode.x &= ~(RtNative.CfLook | RtNative.CfLookFloor);   // set below only for the main view's look
            // ---- frame-relative bound (RT_CF_MATCH_FRAME, RtHideout.ShaderFlags): reserved1 = (strength, 1, brightest, 0),
            // no indoor blend (the reference is the game's own lit colour, not its ambient)
            if (row.Bound == RtCalibMaps.BoundFrame)
            {
                g.reserved0 = new RtUInt4 { x = 0u, y = 0u, z = 0u, w = 0u };
                g.reserved1 = new Vector4(Mathf.Clamp01(RtFrame.F(Strength, 0f)), 1f, Mathf.Max(RtFrame.F(Brightest, 1.2f), 1f), 0f);
                if (!scope) NoteLook(RtLightingLook.Game, "hideout frame bound");
                return;
            }
            // ---- end hideout
            // reserved0.x = asuint(1 / AmbientBlur) of the game's AmbientLight (its indoor blend toward the SH from above);
            // 0 when unknown (no indoor blend in the reference)
            AmbientLight amb = RtLamps.Ambient;
            float blur = amb != null && (IndoorBlend == null || IndoorBlend.Value) ? amb.AmbientBlur : 0f;
            _bits.f = blur > 1.0e-4f ? 1f / blur : 0f;
            g.reserved0 = new RtUInt4 { x = _bits.u, y = 0u, z = 0u, w = 0u };
            if (amb != null && !_blurLogged) { _blurLogged = true; RtModule.Log("[gamematch] AmbientBlur " + blur.ToString("0.###") + " (indoor blend exponent " + _bits.f.ToString("0.###") + ")"); }
            float k = row.Bound == RtCalibMaps.BoundOff ? 0f : Mathf.Clamp01(RtFrame.F(Strength, 0f));   // off on underground maps
            // ---- Lighting look: Balanced / Realistic on the main view, guarded frames only
            RtLightingLook look = Chosen;
            if (!scope)
            {
                string why = look == RtLightingLook.Game ? "chosen" : k <= 0f ? (row.Bound == RtCalibMaps.BoundOff ? "no bound on this map" : "Game match off")
                           : !LookAvailable ? "not in this ToastRT.dll" : !GuardThisFrame ? "character mask not written yet" : null;
                if (why == null)
                {
                    Band env = BandOf(look);
                    float haze = HazeNow();                                                     // fog ease
                    if (haze > 0f) env = HazeBand(env, lo, hi, Mathf.Clamp01(RtFrame.F(Tint, 0.5f)), haze);
                    g.reserved1 = LookReserved1(k, env, lo, hi, RtFrame.F(Tint, 0.5f));
                    g.mode.x |= RtNative.CfLook | (RtFrame.B(ReadabilityFloor, true) ? RtNative.CfLookFloor : 0u);
                    NoteLook(look, null, env, haze);
                    return;
                }
                NoteLook(RtLightingLook.Game, look == RtLightingLook.Game ? null : why);
            }
            // ---- end Lighting look
            g.reserved1 = new Vector4(k, lo, hi, Mathf.Clamp01(RtFrame.F(Tint, 0.5f)));
        }

        /// One log line whenever the look actually sent changes (and why a chosen look is not sent).
        private static int _lastHazeStep = -1;   // the fog ease in 5 % steps (log on change only)
        private static void NoteLook(RtLightingLook sent, string why) => NoteLook(sent, why, BandOf(sent), 0f);
        private static void NoteLook(RtLightingLook sent, string why, Band b, float haze)
        {
            string w = why ?? "";
            int hs = sent == RtLightingLook.Game ? -1 : Mathf.RoundToInt(Mathf.Clamp01(haze) * 20f);
            if (sent == LastSent && w == _lastWhy && hs == _lastHazeStep) return;
            LastSent = sent; _lastWhy = w; _lastHazeStep = hs;
            if (sent == RtLightingLook.Game)
            {
                RtModule.Log("[look] Lighting look sent: Game (the 1.4 game-match band)" + (why != null ? "; '" + Chosen + "' not sent: " + why : ""));
                return;
            }
            RtModule.Log("[look] Lighting look sent: " + sent + (haze > 0f ? " (fog " + _fog.ToString("0.####") + ", cloudiness " + _cloud.ToString("0.##")
                         + (_overcast >= haze && _overcast > 0f ? " overcast" : " fog") + ": eased " + (haze * 100f).ToString("0")
                         + " % toward the Game band)" : "")
                         + ": surroundings darkest " + b.Lo.ToString("0.00") + ", brightest " + b.Hi.ToString("0.00")
                         + ", tint " + b.Tint.ToString("0.00") + ", linear sum " + b.Linear.ToString("0.00") + "; characters keep the Game band ("
                         + RtFrame.F(Darkest, 0.92f).ToString("0.00") + ", " + RtFrame.F(Brightest, 1.2f).ToString("0.00") + ", tint "
                         + RtFrame.F(Tint, 0.5f).ToString("0.00") + "); readability floor " + (RtFrame.B(ReadabilityFloor, true) ? "on" : "OFF"));
        }
    }
}
