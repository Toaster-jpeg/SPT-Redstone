// RtSceneConfig.cs - settings of the scene read (1.4). Bound from RtConfig.Bind (one line).
//   "RT: 1. Ray tracing > Shadow proxies cast shadows only" (default on): the textured ShadowsOnly renderers (the game's
//   shadow proxies: drawn only into shadow maps) get shadow-only material rows (RT_MAT_SHADOW_ONLY, native feature
//   "shadow-only-rows"): sun and lamp shadow rays still meet them, GI / AO / reflection / lamp rays pass them (no doubled surfaces
//   in the bounce light where a proxy hugs the real mesh). Off = drawn as normal surfaces (1.3). Applies from the next raid.
using BepInEx.Configuration;

namespace ToastRT
{
    internal static class RtSceneConfig
    {
        internal static ConfigEntry<bool> ShadowProxies;

        /// The setting's value; on when the settings are not bound (offline tests).
        internal static bool ShadowOnlyRows => ShadowProxies == null || ShadowProxies.Value;

        internal static void Bind(ConfigFile c)
        {
            ShadowProxies = c.Bind(RtConfig.S1, "Shadow proxies cast shadows only", true, new ConfigDescription(
                "The game's shadow-only stand-in models block sunlight and lamp light like in the game, but no longer reflect or bounce " +
                "light (no doubled walls in the bounce light). Applies from the next raid. Leave on.", null,
                new Redstone.ConfigurationManagerAttributes { Order = -900, IsAdvanced = true }));
        }
    }
}
