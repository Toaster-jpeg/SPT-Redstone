// RtWeatherBoost.cs - 1.5.3 (RAINSTAB) "Overcast: more rays": on an overcast day the sun's ray-traced work is nearly free
// (no direct sun: sun trace + RR sun + sun apply drop from about 0.6-1.0 ms to about 0.1 ms on Customs at Medium,
// measured 2026-12-05), and the sky light, its corner shading and the wet ground's reflections are the whole picture. So the
// budget goes to the signals the denoiser then has to carry:
//   GI rays per pixel at least 2 while Checkerboard GI is on (half the pixels traced per frame: 2 rays there = one GI sample per
//   pixel per frame, what full-rate GI already gives), AO rays per pixel at least 2 (dedicated short rays instead of the AO taken
//   from the one GI ray's hit distance), reflection rays per pixel at least 2.
//   Full-rate GI (High, Max, a Custom with Checkerboard GI off) keeps its GI rays (review 2026-12-05): a second full-rate GI ray
//   doubles the most expensive pass (about +5-6 ms at High, 2293x960) for a signal that already has one sample per pixel.
// Why: at Medium (1 GI ray, AO from that ray, 1 reflection ray, checkerboard GI) Ray Regeneration gets one binary-ish AO sample and
// one GI sample per traced pixel; after every camera move the disoccluded / re-weighted pixels need many frames to settle, which
// is what shows when the AO is the whole picture (dark areas that grow and shrink while moving). In testing, Max (2 GI rays,
// 2 AO rays, 2 reflection rays) settled visibly faster. These are per-frame constants (knobs.x / knobs.y, RtReflParams.knobs.x): no
// context or texture change, no hitch. Not at Low (the small-card preset); only ever raises the player's values.
// Weight: RtGameMatch.OvercastRaw() (cloudiness 0.3 -> 0.4 smoothstep x the day ramp); on at >= 0.6, off at < 0.4 (hysteresis).
// Measured cost (Customs overcast, Medium, 2293x960, a test session; per-ray costs from the settings' own notes): GI trace 1.1-1.5
// ms at 1 ray (+ about 1.1-1.5 at 2), AO rays about +0.15 ms each, reflection trace 0.5-1.2 ms at 1 ray in rain (+ about the
// same at 2); overcast Medium frame 5.2-5.6 ms -> estimate 7.5-8.5 ms, a clear-day Medium frame is 7-8 ms.
// Main thread; no allocation.
using BepInEx.Configuration;
using UnityEngine;

namespace ToastRT
{
    internal static class RtWeatherBoost
    {
        internal static ConfigEntry<bool> On;
        internal const float OnAt = 0.6f, OffBelow = 0.4f;
        internal const int GiRays = 2, AoRays = 2, ReflRays = 2;
        private static bool _active;
        private static int _frame = -1;

        internal static void Bind(ConfigFile c)
        {
            On = c.Bind(RtConfig.S2, "Overcast: more rays", true, new ConfigDescription(
                // RtWeatherBoost: GI / AO / reflection rays raised to 2 / 2 / 2 on an overcast day (not at Low); per-frame, no hitch
                "On an overcast day (no direct sun, also in rain) the sun costs almost nothing, so that time goes to more bounce-light, " +
                "corner-shading and reflection rays: shade and wet ground settle much faster after you move. Not at the Low preset. Leave on.", null,
                new Redstone.ConfigurationManagerAttributes { Order = 500 }));
        }

        /// Pure (offline test): the next state from the overcast weight with hysteresis.
        internal static bool Next(bool active, float overcast, bool setting, bool lowPreset)
        {
            if (!setting || lowPreset || float.IsNaN(overcast)) return false;
            return active ? overcast >= OffBelow : overcast >= OnAt;
        }

        /// This frame's state (once per frame; logged on change).
        internal static bool Active()
        {
            int f = Time.frameCount;
            if (f == _frame) return _active;
            _frame = f;
            bool next = Next(_active, RtGameMatch.OvercastRaw(), RtFrame.B(On, true), RtPresets.Current == RtPreset.Low);
            if (next != _active)
                RtModule.Log(next ? "[boost] overcast (no direct sun): GI rays " + (RtFrame.B(RtConfig.Checkerboard, true) ? GiRays + " (checkerboard)" : "unchanged (full rate)") + ", AO rays " + AoRays + ", reflection rays " + ReflRays + " at least (Overcast: more rays)"
                                  : "[boost] off: the player's rays again");
            _active = next;
            return _active;
        }

        internal static int Gi(int set) => GiFor(set, Active(), RtFrame.B(RtConfig.Checkerboard, true));

        /// Pure (offline test): this frame's GI rays. Raised only with Checkerboard GI on (see the header).
        internal static int GiFor(int set, bool active, bool checkerboard) => active && checkerboard ? Mathf.Max(set, GiRays) : set;
        internal static int Ao(int set) => Active() ? Mathf.Max(set, AoRays) : set;
        internal static int Refl(int set) => Active() ? Mathf.Max(set, ReflRays) : set;
    }
}
