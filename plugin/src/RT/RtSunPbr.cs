// RtSunPbr.cs - (since 1.5) linear sun shading and surface sheen.
// "RT: 10. Camera and light > Sun and surface detail" Off / Half / Full (default Half), plus four advanced on/off rows and the
// foliage strength. The DLL (feature word "sun-pbr", shaders/SunRelight.hlsli) does:
//   Linear   the game's sun term is taken out of the lit picture exactly (its own formula, with the sun's final shadow mask) and
//            a physically based sun term is added in linear light: round forms and terrain relief shade like under a real sun
//            (a surface at 60 deg to the sun shows 73 % instead of 50 %), shadows are not touched at all.
//   Sheen    surface sheen: every non-metal reflects at least 2 % (dark props stop looking inky); our reflections and the sun's
//            highlight use it. Never on players (character mask).
//   Foliage  foliage seen against the sun glows (sun light through thin leaves). Never on players.
//   RoughRefl rough reflections (rough metal, semi-gloss paint, wet rough ground) take the colour of their surroundings from our
//            ray-traced bounce light instead of the grey sky.
// Data path:
//   E2 (RtCamera.PreCull, the sun's AfterScreenspaceMask buffer, after our shadow blit): RecordMaskCopy = Blit CurrentActive (the
//      sun's final screen-space mask: the game's PCF mask x our ray-traced shadow) -> owned R8 RT, CopyTexture -> RT_SHARED_SUN_MASK
//      (13, created at PREWARM with RT_FF_SUN_MASK; the game's own ShadowMaskExtractor copies the same mask the same way).
//   Fill (RtCamera): RT_FF_SUN_MASK on frames whose E2 copied the mask; Frame() puts the words into the RtFrameExt tail
//      (cb 1008 gSunPbr: x = UNORM8 strengths Linear | Sheen << 8 | Foliage k << 16 | RoughRefl << 24, yzw = asuint of the game's
//      _LightColor = sun.color x sun.intensity) and the bits RT_EXT_SUNPBR (+ RT_EXT_SUNPBR_FD).
//   Native zeroes Linear / Foliage without this frame's mask and Sheen / Foliage without this frame's character mask (the
//   stencil is wanted while those are on), and picks CSCompositeSun only when a word is left. Main view only (the scope view keeps
//   the game's sun, as the lighting look does).
// Cloud cookie: the game's sun multiplies its cloud cookie (DIRECTIONAL_COOKIE); the DLL reads it from RtClouds' copy (t25). When
// the sun has a cookie but RtClouds is not copying it ("Cloud shadows in ray tracing" off), Linear / Foliage stay off that frame
// (the subtraction would be wrong under clouds).
// Main thread only; no allocation per frame.
using System;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    /// "Sun and surface detail" strength (0 / 0.5 / 1).
    internal enum RtSunDetail { Off = 0, Half = 1, Full = 2 }

    internal static class RtSunPbr
    {
        internal const string Feature = "sun-pbr";                       // ToastRT.h RT_FEATURE_SUN_PBR
        internal const uint ExtSunPbr = 0x800, ExtSunPbrFd = 0x1000;     // RT_EXT_SUNPBR, RT_EXT_SUNPBR_FD
        internal const uint ExtSunPbrMask = ExtSunPbr | ExtSunPbrFd;
        internal const uint FfSunMask = 0x8000;                          // RT_FF_SUN_MASK (PREWARM + frame flags)
        internal const int SharedSunMask = 13;                           // RT_SHARED_SUN_MASK
        internal const int DebugView = 43;                               // RT_DEBUG_SUNPBR

        internal static ConfigEntry<RtSunDetail> Level;
        internal static ConfigEntry<bool> Linear, Sheen, Foliage, RoughRefl, RimOff;
        internal static ConfigEntry<float> FoliageK;

        /// Diagnostics: the words of the last frame (0 = off) and why the sun part is off.
        internal static uint LastWord;
        internal static string Why = "not started";
        private static bool _toldError, _toldCookie;
        private static uint _loggedWord = uint.MaxValue;
        private static string _loggedWhy = "";
        private static float _logAt;

        private static ConfigDescription D(string text, AcceptableValueBase range, int order, bool adv) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = order, IsAdvanced = adv });

        internal static void Bind(ConfigFile c)
        {
            string s = RtGameMatch.SLook;
            Level = c.Bind(s, "Sun and surface detail", RtSunDetail.Half, new ConfigDescription(
                "Sunlight shades round shapes, faces and the ground like a real sun, every surface gets its natural faint sheen, leaves " +
                "glow when you look toward the sun and rough metal takes the colour of its surroundings. Shadows are never made darker " +
                "and players keep their look. Off = the game's sun, Half = in between, Full = physically based. About 0.1-0.2 ms. " +
                "Quality preset: Off at Low, Half above.",
                null, new Redstone.ConfigurationManagerAttributes { Order = 280 }));
            // 1.5.1 had it off by default (it darkened sunlit foliage and ground; RtPresets.DefaultsOff151). 1.5.2: fixed (SUNSHADE: trees
            // and grass keep the game's sun shading), on by default again; a file that the 1.5.1 switch had turned off is switched back
            // on once (RtPresets.Defaults152)
            Linear = c.Bind(s, "Sun detail: real sun shading", true, D(
                "Part of \"Sun and surface detail\": the sun lights surfaces as real light does (soft roll-off on round forms instead " +
                "of the game's hard edge). Sunlit trees and grass look as in the game. Off = the game's sun shading.", null, 279, true));
            Sheen = c.Bind(s, "Sun detail: surface sheen", true, D(
                "Part of \"Sun and surface detail\": every non-metal reflects at least a little (2 %), so dark walls and props get " +
                "the faint sheen real surfaces have instead of looking ink-black. Not on players.", null, 278, true));
            Foliage = c.Bind(s, "Sun detail: leaves glow against the sun", true, D(
                "Part of \"Sun and surface detail\": leaves and grass between you and a low sun glow green-yellow (sun light " +
                "through thin leaves). Not on players. Costs a little in forests.", null, 277, true));
            FoliageK = c.Bind(s, "Sun detail: leaf glow strength", 0.6f, D(
                "How much sun light passes through leaves at \"Full\" (Half takes half of it). 0.6 = as thin real leaves.",
                new AcceptableValueRange<float>(0f, 1f), 276, true));
            RoughRefl = c.Bind(s, "Sun detail: rough reflections from surroundings", true, D(
                "Part of \"Sun and surface detail\": rough metal, semi-gloss paint and wet rough ground reflect the colour and " +
                "brightness of their surroundings (from ray-traced bounce light) instead of the grey sky.", null, 275, true));
            RimOff = c.Bind(s, "Sun detail: remove the game rim brightening", false, D(
                "Tuning: the game brightens every prop toward its edges whatever the light (a baked rim). On = the sun shading " +
                "divides an average rim out. Off = keep the game's rims (the default).", null, 274, true));
        }

        /// The DLL understands the words (and the mask texture).
        internal static bool Available => RtHost.HasNativeFeature(Feature) && RtHost.HasNativeFeature(RtNative.FeatureFrameExt);

        /// The strength 0 / 0.5 / 1.
        internal static float Strength
        {
            get
            {
                if (Level == null) return 0f;
                switch (Level.Value) { case RtSunDetail.Full: return 1f; case RtSunDetail.Half: return 0.5f; default: return 0f; }
            }
        }
        private static bool On(ConfigEntry<bool> e) => e == null || e.Value;
        /// Linear or Foliage wants the sun's mask (RT_FF_SUN_MASK at PREWARM, the E2 copy).
        internal static bool WantsMask => Available && Strength > 0f && (On(Linear) || (On(Foliage) && RtFrame.F(FoliageK, 0.6f) > 0f));
        /// Sheen or Foliage needs the character mask (RtStencilMask).
        internal static bool WantsStencil => Available && Strength > 0f && (On(Sheen) || (On(Foliage) && RtFrame.F(FoliageK, 0.6f) > 0f))
                                             && RtHost.HasNativeFeature(RtNative.FeatureStencilMask);
        /// RT_FF_SUN_MASK for the PREWARM flags (RtFrame.MainFlags).
        internal static uint PrewarmFlag() => WantsMask ? FfSunMask : 0u;
        /// Linear needs GBuffer1 (F0, smoothness) also on frames without reflections (RtGb1.Needed).
        internal static bool NeedsGb1 => Available && Strength > 0f;

        // ---- the mask copy (E2) -------------------------------------------------------------------------------------------------
        internal static Texture2D MaskExt;            // RT_SHARED_SUN_MASK wrapped (RtFrame.EnsureSunMaskWrap)
        private static IntPtr _maskPtr;
        private static int _maskGen;
        private static RenderTexture _r8;
        private static IntPtr _r8Ptr;

        /// RtFrame (after a PREWARM): wraps RT_SHARED_SUN_MASK while the prepared set has it; drops it otherwise.
        internal static void EnsureWrap(int w, int h)
        {
            if ((RtFrame.Ctx & FfSunMask) == 0)
            {
                if (MaskExt != null) { UnityEngine.Object.Destroy(MaskExt); MaskExt = null; _maskPtr = IntPtr.Zero; }
                return;
            }
            if (MaskExt != null && _maskGen == RtFrame.Gen && MaskExt.width == w && MaskExt.height == h) return;
            IntPtr p = RtNative.RtGetSharedTexture(SharedSunMask);
            if (p == IntPtr.Zero)
            {
                if (MaskExt != null) { UnityEngine.Object.Destroy(MaskExt); MaskExt = null; }
                _maskPtr = IntPtr.Zero;
                return;
            }
            if (p != _maskPtr || MaskExt == null || MaskExt.width != w || MaskExt.height != h)
            {
                MaskExt = RtFrame.WrapExt(MaskExt, p, w, h, true, "SPT-Redstone RT SunMask", TextureFormat.R8);
                _maskPtr = p;
                RtModule.Log("[sunpbr] shared sun mask " + w + "x" + h + " R8 wrapped (generation " + RtFrame.Gen + ")");
            }
            _maskGen = RtFrame.Gen;
        }

        /// RtCamera.PreCull, inside E2 after our shadow blit (the active target is still the sun's mask). True when the copy was
        /// recorded (this frame then sends RT_FF_SUN_MASK).
        internal static bool RecordMaskCopy(CommandBuffer cb, int w, int h)
        {
            if (!WantsMask || MaskExt == null || (RtFrame.Ctx & FfSunMask) == 0) return false;
            if (!RtFrame.Own(ref _r8, ref _r8Ptr, w, h, RenderTextureFormat.R8, RenderTextureReadWrite.Linear, "SPT-Redstone RT SunMask copy")) return false;
            cb.Blit(BuiltinRenderTextureType.CurrentActive, _r8);
            cb.CopyTexture(_r8, MaskExt);
            return true;
        }

        // ---- per frame -----------------------------------------------------------------------------------------------------------
        /// RtCamera.Fill, main view, after the stencil decision: the words for this frame's block. maskThisFrame = E2 copied the mask.
        internal static void Frame(Light sun, bool maskThisFrame)
        {
            try { FrameInner(sun, maskThisFrame); }
            catch (Exception e)
            {
                Off("error");
                if (!_toldError) { _toldError = true; RtModule.Log("[sunpbr] off for this session: " + e.GetType().Name + ": " + e.Message); }
            }
        }

        private static void Off(string why)
        {
            Why = why; LastWord = 0u;
            RtFrameExt.SunPbr(0u, Vector3.zero, false);
            if (_loggedWord != 0u || _loggedWhy != why) { _loggedWord = 0u; _loggedWhy = why; RtModule.Log("[sunpbr] off: " + why); }
        }

        private static void FrameInner(Light sun, bool maskThisFrame)
        {
            float st = Strength;
            if (!Available) { Off("this ToastRT.dll has no sun-pbr"); return; }
            if (st <= 0f) { Off("setting Off"); return; }
            bool sunOk = maskThisFrame && sun != null;
            string why = sunOk ? "" : "no sun mask this frame";
            if (sunOk && sun.cookie != null && !RtClouds.Active)
            {
                sunOk = false; why = "sun cookie without its copy";
                if (!_toldCookie) { _toldCookie = true; RtModule.Log("[sunpbr] the sun has a cloud cookie but 'Cloud shadows in ray tracing' is not copying it: the sun re-shade and the leaf glow stay off (the shading of cloud shadows would be wrong)"); }
            }
            float sSun = sunOk && On(Linear) ? st : 0f;
            float sF0 = On(Sheen) ? st : 0f;
            // the leaf pass costs ~0.07 ms per sunny frame (measured on an RX 9070 XT at 2293x960, A/B) even with no leaf on screen: only on maps whose
            // ray-traced scene has tree / bush materials (RtFoliage; GPU-instanced grass alone does not turn it on)
            float kFol = sunOk && On(Foliage) && RtFoliage.Count > 0 ? Mathf.Clamp01(RtFrame.F(FoliageK, 0.6f)) * st : 0f;
            float sRs = On(RoughRefl) ? st : 0f;
            uint word = U8(sSun) | (U8(sF0) << 8) | (U8(kFol) << 16) | (U8(sRs) << 24);
            Color lc = Color.black;
            if (sun != null) lc = GraphicsSettings.lightsUseLinearIntensity ? (sun.color.linear * sun.intensity).gamma : sun.color * sun.intensity;
            Why = why;
            LastWord = word;
            RtFrameExt.SunPbr(word, new Vector3(lc.r, lc.g, lc.b), RimOff != null && RimOff.Value);
            if ((word != _loggedWord || why != _loggedWhy) && Time.unscaledTime >= _logAt)
            {
                _logAt = Time.unscaledTime + 5f;   // at most one line per 5 s
                _loggedWord = word; _loggedWhy = why;
                RtModule.Log("[sunpbr] " + (word == 0u ? "off" : "on") + ": strength " + st.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                             + ", sun shading " + (word & 0xFF) + "/255, sheen " + ((word >> 8) & 0xFF) + "/255, leaf glow " + ((word >> 16) & 0xFF)
                             + "/255, rough reflections " + (word >> 24) + "/255" + (why.Length > 0 ? " (" + why + ")" : "")
                             + "; native keeps the sun parts only with this frame's sun mask and the sheen / glow only with the character mask");
            }
        }

        internal static uint U8(float v) => (uint)Mathf.Clamp(Mathf.RoundToInt(Mathf.Clamp01(v) * 255f), 0, 255);

        /// [stats] token: "off" / the four strengths.
        internal static string StatsToken()
        {
            if (LastWord == 0u) return Why.Length == 0 ? "off" : Why.Replace(' ', '_');
            return (LastWord & 0xFF) + "/" + ((LastWord >> 8) & 0xFF) + "/" + ((LastWord >> 16) & 0xFF) + "/" + (LastWord >> 24) + (Why.Length > 0 ? "(" + Why.Replace(' ', '_') + ")" : "");
        }

        internal static void Release()
        {
            if (_r8 != null) { _r8.Release(); UnityEngine.Object.Destroy(_r8); _r8 = null; _r8Ptr = IntPtr.Zero; }
            if (MaskExt != null) { UnityEngine.Object.Destroy(MaskExt); MaskExt = null; _maskPtr = IntPtr.Zero; }
        }
    }
}
