// Frame generation settings: F12 section "FSR: 4. Frame Generation" in BepInEx/config/spt.redstone.cfg.
// "Enable frame generation" is read twice: by the preloader patcher at game start (RedstoneFG.Preloader.dll parses this cfg
// as text, so the section and key names below must stay in sync with RedstoneFG's preloader), which decides whether
// RedstoneFG takes over the swap chain at all, and by FgModule every frame (generation on/off at run time). Off by default.
using BepInEx.Configuration;

namespace Redstone.FG
{
    public enum EFgHud { None, HudlessCopy }

    internal static class FgConfig
    {
        public const string Section = Redstone.Sections.Fsr + "4. Frame Generation";
        public const string EnableKey = "Enable frame generation";   // read by the preloader: keep in sync

        public static ConfigEntry<bool> Enabled;
        public static ConfigEntry<EFgHud> Hud;
        public static ConfigEntry<bool> OffInMenus;
        public static ConfigEntry<bool> OffInOptics;
        public static ConfigEntry<bool> Async;
        public static ConfigEntry<bool> DebugTearLines;
        public static ConfigEntry<string> Status;

        public static void Bind(ConfigFile c)
        {
            int o = 100;
            Enabled = c.Bind(Section, EnableKey, false, new ConfigDescription(
                // the game's swap chain is taken over while the game starts (preloader), hence "next game start"
                "AMD FSR frame generation: about twice the frames on screen, for smoother motion (adds a little input delay; best when " +
                "you already have 60+ FPS). Needs FSR 4 upscaling on (Settings > Graphics). Turning it on applies at the next game start; " +
                "after that this switches it on and off at once. Off by default.",
                null, new Redstone.ConfigurationManagerAttributes { Order = o-- }));
            // Anti-Lag 2 has its own section "FSR: 5. Anti-Lag 2" (Al2Module.cs)
            Hud = c.Bind(Section, "HUD handling", EFgHud.None, new ConfigDescription(
                // HudlessCopy: also gives FG a copy of the picture taken after the cameras and before the HUD
                "None = normal. HudlessCopy = try this if HUD text or markers wobble or smear while you turn.",
                null, new Redstone.ConfigurationManagerAttributes { Order = o-- }));
            OffInMenus = c.Bind(Section, "Off in inventory and menus", true, new ConfigDescription(
                "No generated frames in the inventory, traders, map, settings and menus (keeps them crisp). Leave on.",
                null, new Redstone.ConfigurationManagerAttributes { Order = o-- }));
            OffInOptics = c.Bind(Section, "Off while aiming through an optic", false, new ConfigDescription(
                "Turns frame generation off while you aim through a magnified scope, where generated frames can smear. Turn on if scopes look smeary.",
                null, new Redstone.ConfigurationManagerAttributes { Order = o-- }));
            Async = c.Bind(Section, "Async compute", true, new ConfigDescription(
                // GPU async compute queue, overlapping the next frame: about 0.5 ms less input-to-display on an RX 9070 XT
                "Runs frame generation alongside the game's own work: slightly less input delay. Leave on; a change causes a short hitch.",
                null, new Redstone.ConfigurationManagerAttributes { Order = o--, IsAdvanced = true }));
            DebugTearLines = c.Bind(Section, "Debug: tear lines", false, new ConfigDescription(
                "Troubleshooting: draws coloured bars at the screen edges of generated frames.",
                null, new Redstone.ConfigurationManagerAttributes { Order = o--, IsAdvanced = true }));
            Status = c.Bind(Section, "Status", "", new ConfigDescription(
                "Written by the mod: what frame generation is doing right now (e.g. waiting for a game restart).",
                null, new Redstone.ConfigurationManagerAttributes { Order = o--, ReadOnly = true }));
            Redstone.F12Menu.Apply(c);   // F12 layout
        }
    }
}
