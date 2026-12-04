// RtDynamicConfig.cs - settings of the config section "RT: 8. Characters and doors" (character proxies, moving doors,
// TLAS refresh). Read by RtDynamic and RtScene.Dynamic.cs.
using BepInEx.Configuration;

namespace ToastRT
{
    internal static class RtDynamicConfig
    {
        internal const string S8 = Redstone.Sections.Rt + "8. Characters and doors";
        internal static ConfigEntry<int> Characters, RebuildEvery;
        internal static ConfigEntry<float> CharacterRange;
        internal static ConfigEntry<bool> CharactersInSunShadows, MovingDoors, FpMotionFix, DebugShowProxies;

        private static int _order;
        private static ConfigDescription D(string text, AcceptableValueBase range = null) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = _order-- });

        internal static void Bind(ConfigFile c)
        {
            _order = 400;
            Characters = c.Bind(S8, "Characters", 1, D("Players, bots and bodies block bounce light and get contact shading (as simple shapes): 0 = off, 1 = the nearest 8, 2 = the nearest 32. Set by the Quality preset.", new AcceptableValueRange<int>(0, 2)));
            CharacterRange = c.Bind(S8, "Character range (m)", 30f, D("Characters further away than this are left out. Set by the Quality preset.", new AcceptableValueRange<float>(10f, 100f)));
            CharactersInSunShadows = c.Bind(S8, "Characters in sun shadows", false, D("Characters also cast ray-traced sun shadows (only with Sun apply mode 2). Leave off."));
            MovingDoors = c.Bind(S8, "Moving doors", true, D("Opening and closing doors update the ray-traced light. Leave on."));
            RebuildEvery = c.Bind(S8, "TLAS rebuild every N frames", 120, D("How often the moving parts of the ray-traced scene are fully refreshed (0 = never). Leave as is.", new AcceptableValueRange<int>(0, 600)));
            FpMotionFix = c.Bind(S8, "First-person motion fix", false, D("Experimental fix for smearing on your arms and weapon. Leave off."));
            DebugShowProxies = c.Bind(S8, "Debug: show proxies", false, D("Troubleshooting: draws the character shapes as lines."));
            // skinned characters: real shapes (needs a ToastRT.dll with real character shapes; otherwise these do nothing)
            _order = 390;   // after the settings above, same F12 group
            RealOthers = c.Bind(S8, KeyRealOthers, true, D("The nearest players, bots and bodies block light with their real body, gear and weapon instead of simple shapes. Off on the Low preset. Small cost."));
            RealCount = c.Bind(S8, KeyRealCount, 4, D("How many of the nearest players and bots get their real shape (the others keep simple shapes). Set by the Quality preset: Low 0, Medium 4, High 8, Max 12.", new AcceptableValueRange<int>(0, 12)));
            RealRange = c.Bind(S8, KeyRealRange, 15f, D("Players and bots further away than this keep simple shapes. Set by the Quality preset: 15 / 15 / 25 / 40 m.", new AcceptableValueRange<float>(5f, 60f)));
            RealOwnWeapon = c.Bind(S8, KeyRealOwnWeapon, true, D("Your own weapon and arms block bounce light and lamp light (never your own flashlight, as in the game). Off on the Low preset."));
            RealOwnBody = c.Bind(S8, KeyRealOwnBody, true, D("Your own body (torso, legs, vest and backpack) blocks bounce light and lamp light, for example contact shading at your feet. Off on the Low preset."));
        }

        // skinned characters: settings of the real character shapes (RtSkin)
        internal const string KeyRealOthers = "Real shapes: other characters", KeyRealCount = "Real shapes: how many",
                              KeyRealRange = "Real shapes: range (m)", KeyRealOwnWeapon = "Real shapes: own weapon and arms", KeyRealOwnBody = "Real shapes: own body";
        internal static ConfigEntry<bool> RealOthers, RealOwnWeapon, RealOwnBody;
        internal static ConfigEntry<int> RealCount;
        internal static ConfigEntry<float> RealRange;
    }
}
