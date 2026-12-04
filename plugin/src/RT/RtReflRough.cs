// RtReflRough.cs - SPT-Redstone 1.5: three physically based fixes of OUR reflections,
// each a frame bit of the 1.4 frame extension block (RtFrameExt; ToastRT.h RT_EXT_REFL_*, DLL feature word "refl-rough";
// a DLL without the word clears the bits itself, so the picture is then exactly 1.4's). Settings in "RT: 9. Reflections",
// all on by default:
//   "Energy-correct reflection strength"  RT_EXT_REFL_DFG 0x80: where our traced reflection replaces the game's, it is weighted
//        with the split-sum DFG of GGX plus multiple scattering in linear F0 (shaders/Refl.hlsli RtReflDfgWeight) instead of the
//        game's gamma-space Fresnel: rough metal keeps its brightness, smooth surfaces get the real Fresnel rise at grazing angles.
//   "Specular occlusion for semi-gloss"   RT_EXT_REFL_SO 0x100: the specular occlusion of the game's sky reflection also covers
//        semi-gloss surfaces in full (perceptual roughness 0.1-0.5; before it faded in from 0.2 to 0.5, Refl.hlsli RtSpecOcc):
//        no sky glints under shelves and tables. Only with "Specular occlusion" on; only ever removes more glint.
//   "Haze in reflections"                 RT_EXT_REFL_FOG 0x200: a reflected surface gets the game's own height fog over the
//        reflected distance (trace_refl.hlsl RtReflFogAmount), so a puddle shows a far building as hazed as it looks directly.
//        Words: extFlags.z = asuint(TOD_Scattering.GlobalDensity), extFlags.w = f16 HeightFalloff | f16 ZeroLevel << 16, read
//        each frame from the FPS camera's TOD_Scattering (RtFrame.Cam; HeightFalloff / ZeroLevel come from LevelSettings there).
//        Whatever sets GlobalDensity (the game, or a weather setting) is followed.
//        Which fog the player sees is decided by the components' enabled state, NOT by TOD_Scattering.MBOIT.
//        Game facts: WeatherController.OnCameraChanged sets MBOIT = true on every map whose weather has MBOITFogRemapDataV2
//        (EFT.Weather/WeatherController.cs:151-154), but TOD_Scattering.EnableMBOITMode only swaps TOD -> MBOIT_Scattering when a
//        WindowsManager is active (TOD_Scattering.cs:193-205). MEASURED: on every logged SPT map (Customs, Woods, Shoreline,
//        Interchange, Reserve, Lighthouse, Streets, Ground Zero, Labs, Factory) the flag is set, TOD_Scattering is on and
//        MBOIT_Scattering is off, WindowsManager inactive ("[look] S4 <map> fog" + camera component lines). Testing
//        the flag would keep the haze off everywhere ("TOD scattering off (glass-fog map)" on Customs).
//        Off only while TOD_Scattering is missing or disabled; if the glass fog (MBOIT_Scattering) is the live fog the reason
//        says so (its fog formula is in compute shaders we have not dumped; no SPT map runs it today).
// Frame: RtFrame.TickGuarded, once per frame after the main view was made ready, before RtFrameExt.Submit (like RtClouds.Frame).
// Pause: RtFrame's off / pause paths (bits kept; native ignores the block without a frame). Main thread only; no allocations.
using System;
using BepInEx.Configuration;
using UnityEngine;

namespace ToastRT
{
    internal static class RtReflRough
    {
        internal const uint ExtReflDfg = 0x80, ExtReflSo = 0x100, ExtReflFog = 0x200;   // RT_EXT_REFL_* (ToastRT.h)
        internal const string Feature = "refl-rough";

        internal static ConfigEntry<bool> Dfg, So, Fog;

        /// Diagnostics: the fog words in effect (0 = off) and why the fog bit is off.
        internal static float FogDensity, FogFalloff, FogZero;
        internal static string FogWhy = "not started";
        internal static bool FogMboitFlag;   // TOD_Scattering.MBOIT as the game set it (diagnostics only; not the test, see the header)
        private static bool _toldError, _toldFog;
        private static Camera _fogCam;       // the camera the two components below were taken from (GetComponent once per camera)
        private static TOD_Scattering _tod;
        private static MBOIT_Scattering _mboit;

        internal static void Bind(ConfigFile c)
        {
            Dfg = c.Bind(RtReflections.S9, "Energy-correct reflection strength", true, new ConfigDescription(
                "Ray-traced reflections take the physically correct strength for the viewing angle and roughness: rough metal keeps " +
                "its brightness, glossy floors reflect more at a flat angle and less head-on. Off = the game's own weighting (1.4). No cost.",
                null, new Redstone.ConfigurationManagerAttributes { Order = 190 }));
            So = c.Bind(RtReflections.S9, "Specular occlusion for semi-gloss", true, new ConfigDescription(
                "Specular occlusion also covers semi-glossy surfaces (painted metal, sealed floors): no sky shine under shelves, tables " +
                "and overhangs. Needs \"Specular occlusion\" on. Off = as in 1.4. No cost.",
                null, new Redstone.ConfigurationManagerAttributes { Order = 189 }));
            Fog = c.Bind(RtReflections.S9, "Haze in reflections", true, new ConfigDescription(
                "Far surfaces seen in reflections (puddles, wet streets, windows) get the same haze as when you look at them directly. " +
                "Follows the game's own haze, also in foggy weather. Off = as in 1.4. No cost.",
                null, new Redstone.ConfigurationManagerAttributes { Order = 188 }));
        }

        internal static bool Available => RtHost.HasNativeFeature(RtNative.FeatureFrameExt) && RtHost.HasNativeFeature(Feature);

        /// <summary>RtFrame.TickGuarded, once per frame before RtFrameExt.Submit. Never throws.</summary>
        internal static void Frame()
        {
            try { FrameInner(); }
            catch (Exception e)
            {
                try { RtFrameExt.Set(ExtReflDfg | ExtReflSo | ExtReflFog, false); RtFrameExt.FogWords(0u, 0u); } catch (Exception) { }
                if (!_toldError) { _toldError = true; RtModule.Log("[refl-rough] off after an error (ray tracing continues): " + e.GetType().Name + ": " + e.Message); }
            }
        }

        private static void FrameInner()
        {
            bool avail = Available;
            RtFrameExt.Set(ExtReflDfg, avail && On(Dfg));
            RtFrameExt.Set(ExtReflSo, avail && On(So));
            uint z = 0u, w = 0u;
            string why = !avail ? "no refl-rough in the DLL" : !On(Fog) ? "setting off" : FogWords(out z, out w);
            bool fog = why == null;
            RtFrameExt.Set(ExtReflFog, fog);
            RtFrameExt.FogWords(fog ? z : 0u, fog ? w : 0u);
            if (!fog) FogDensity = 0f;
            if (!_toldFog || !string.Equals(why, FogWhy, StringComparison.Ordinal))   // one line at start and whenever the haze switches on/off or its reason changes
            {
                _toldFog = true;
                RtModule.Log("[refl-rough] dfg " + (avail && On(Dfg) ? "on" : "off") + ", so " + (avail && On(So) ? "on" : "off") + ", haze " + (fog
                    ? "on (TOD height fog: GlobalDensity " + FogDensity.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) + ", HeightFalloff "
                      + FogFalloff.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + ", ZeroLevel " + FogZero.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                      + (FogMboitFlag ? "; MBOIT flag set, glass fog off" : "") + ")"
                    : "off (" + why + ")"));
            }
            FogWhy = why;
        }

        private static bool On(ConfigEntry<bool> e) => e == null || e.Value;   // unbound (offline tests): on

        /// The live TOD fog words; null = ok, else why not.
        private static string FogWords(out uint z, out uint w)
        {
            z = w = 0u;
            Camera cam = RtFrame.Cam;   // the FPS camera (the optic camera copies these values 1:1, OpticComponentUpdater.cs:226-233)
            if (cam == null) { _fogCam = null; _tod = null; _mboit = null; return "no camera"; }
            if (!ReferenceEquals(cam, _fogCam)) { _fogCam = cam; _tod = cam.GetComponent<TOD_Scattering>(); _mboit = cam.GetComponent<MBOIT_Scattering>(); }
            TOD_Scattering sc = _tod;
            FogMboitFlag = sc != null && sc.MBOIT;
            string why = FogSourceWhy(sc != null, sc != null && sc.isActiveAndEnabled, _mboit != null && _mboit.isActiveAndEnabled);
            if (why != null) return why;
            float d = sc.GlobalDensity, f = sc.HeightFalloff, zl = sc.ZeroLevel;
            if (float.IsNaN(d) || float.IsInfinity(d) || float.IsNaN(f) || float.IsInfinity(f) || float.IsNaN(zl) || float.IsInfinity(zl)) return "TOD values not finite";
            FogDensity = d; FogFalloff = f; FogZero = zl;
            z = Bits(Mathf.Clamp01(d));
            w = (uint)Mathf.FloatToHalf(Mathf.Clamp(f, -60000f, 60000f)) | ((uint)Mathf.FloatToHalf(Mathf.Clamp(zl, -60000f, 60000f)) << 16);
            return null;
        }

        /// Pure: which fog is live on the camera (null = the TOD height fog, use it), from the components' enabled state only.
        /// TOD_Scattering.MBOIT is deliberately not an input (it is set on every map with MBOIT fog data, also where the glass fog
        /// never switches on; see the header). Tested offline: test/ReflFogTest.cs.
        internal static string FogSourceWhy(bool todPresent, bool todOn, bool mboitOn)
        {
            if (todPresent && todOn) return null;
            if (mboitOn) return "glass fog (MBOIT) is the live fog";
            return todPresent ? "TOD scattering disabled" : "no TOD scattering on the camera";
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        private struct FloatBits { [System.Runtime.InteropServices.FieldOffset(0)] public float f; [System.Runtime.InteropServices.FieldOffset(0)] public uint u; }
        private static uint Bits(float f) { FloatBits b = default(FloatBits); b.f = f; return b.u; }

        /// One token for the diagnostics line: d/s/h per active part, "-" when none.
        internal static string StatsToken()
        {
            uint x = RtFrameExt.Flags;
            string s = ((x & ExtReflDfg) != 0 ? "d" : "") + ((x & ExtReflSo) != 0 ? "s" : "") + ((x & ExtReflFog) != 0 ? "h" : "");
            return s.Length == 0 ? "-" : s;
        }
    }
}
