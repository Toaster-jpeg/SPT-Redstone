// Denoiser resolution: the resolution at which FSR Ray Regeneration denoises indirect light, AO and reflections. It is sent
// to ToastRT in RtFrameConstants.dyn.w (the scale; 0 = full resolution). The native side point-samples the guides and noisy
// signals down to the lower size, denoises there and upsamples the result in the composite with depth and normal weights.
// Sun shadows always stay at full resolution. The scale also applies with Checkerboard GI (the low-resolution input is built
// from the traced half). Changing it re-creates the denoiser, which causes a short hitch.
// Setting: "RT: 4. Denoiser > Denoiser resolution"; Follow preset uses the RT Quality preset's value.
// No allocations per frame; main thread only.
using System;
using BepInEx.Configuration;

namespace ToastRT
{
    internal static class RtDenoiserRes
    {
        internal enum Res { FollowPreset = 0, Full = 1, P75 = 2, P67 = 3, P50 = 4 }
        internal static ConfigEntry<Res> Level;
        private static readonly float[] ScaleOf = { 1f, 1f, 0.75f, 0.667f, 0.5f };
        // Low / Medium / High / Max. Low and Medium use checkerboarded GI; the scale applies there too.
        private static readonly Res[] PresetRes = { Res.P75, Res.P75, Res.Full, Res.Full };

        internal static void Bind(ConfigFile c)
        {
            Level = c.Bind(RtConfig.S4, "Denoiser resolution", Res.FollowPreset, new ConfigDescription(
                // Full = render resolution; P75 / P67 / P50 = 75 / 67 / 50 % per side, upsampled with depth and normal weights.
                // Ray Regeneration costs roughly 40 / 50 / 65 % less; 50 % softens mirror reflections and makes moving lamp light
                // lag slightly. Sun shadows stay at full resolution. Custom counts as Medium for Follow preset.
                "Resolution at which the ray-traced light and reflections are cleaned up: Full = sharpest, P75 / P67 / P50 = cheaper " +
                "(P50 makes mirror reflections softer). FollowPreset = 75 % on Low and Medium, full on High and Max. A change causes a short hitch.", null,
                new Redstone.ConfigurationManagerAttributes { Order = 50 }));
        }

        /// <summary>The scale in effect (1 = full resolution).</summary>
        internal static float Scale()
        {
            Res r = Level != null ? Level.Value : Res.FollowPreset;
            if (r == Res.FollowPreset) {
                RtPreset p = RtPresets.Current;
                r = PresetRes[p == RtPreset.Custom ? 1 : Math.Max(0, Math.Min(3, (int)p))];
            }
            int i = (int)r;
            return i >= 0 && i < ScaleOf.Length ? ScaleOf[i] : 1f;
        }

        /// <summary>Called by RtCamera after RtDynamic.FillConstants (which writes dyn.xy): dyn.w = the scale, 0 = full.</summary>
        internal static void FillConstants(ref RtFrameConstants g)
        {
            g.dyn.w = DynW(Permille(Scale()));   // = the scale given with RtPrewarm, bit for bit (0.75 / 0.667 / 0.5 unchanged)
        }

        // ---- 1.4: the menu / raid-load PREWARM builds Ray Regeneration context A at the same resolution as the
        // first frame. RtPrewarm(w, h, flags | PrewarmBits()): bit 31 = bits 16..25 hold dyn.w in thousandths (ToastRT.dll
        // Frame.cpp, "1.4"; a DLL without it ignores the bits and keeps building at full resolution).
        internal const uint PrewarmDnGiven = 0x80000000u, PrewarmDnMask = 0x3FFu << 16;

        /// <summary>dyn.w of the scale in thousandths: 0 = full resolution (dyn.w 0), else round(s x 1000).</summary>
        internal static int Permille(float s) => s < 0.99f && s > 0f ? (int)Math.Round(s * 1000.0) : 0;

        /// <summary>The dyn.w sent for a permille value (the native side decodes the same division: (float)p / 1000.0f).</summary>
        internal static float DynW(int permille) => permille > 0 ? permille / 1000f : 0f;

        /// <summary>The RtPrewarm flag bits for the current scale.</summary>
        internal static uint PrewarmBits() => PrewarmBitsOf(Permille(Scale()));

        internal static uint PrewarmBitsOf(int permille) => PrewarmDnGiven | (((uint)Math.Max(0, Math.Min(1023, permille)) << 16) & PrewarmDnMask);
    }
}
