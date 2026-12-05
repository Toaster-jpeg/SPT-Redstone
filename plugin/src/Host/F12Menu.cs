// The F12 (BepInEx ConfigurationManager) layout, in one place: which settings a player sees, their display names and the
// groups they are shown in. Everything not listed in Visible is "advanced": shown only with ConfigurationManager's "Show
// advanced" ticked. Nothing in spt.redstone.cfg changes: section names, keys and values stay as they are (existing configs and
// the preloader's "Enable frame generation" key keep working). Only the ConfigurationManagerAttributes tag of each entry is
// filled in: DispName, Category, Order, IsAdvanced. ConfigurationManager 18.x (SPT 4.1.6 ships 18.4) copies these fields by
// name (SettingEntryBase.SetFromAttributes) when it builds its list on opening, so filling them after Bind works. Categories
// are sorted by name (hence "1. " .. "4. " on the player groups), settings inside a group by Order (highest first).
// Apply is idempotent and cheap (one pass over the bound entries); it is called after each group of Binds (RT, FSR, FG,
// Anti-Lag 2, the overlay, the late-bound light-source rows) and once more at the end of Plugin.Awake. Pure BepInEx, so the
// offline test can run it.
using System;
using System.Collections.Generic;
using BepInEx.Configuration;

namespace Redstone
{
    internal static class F12Menu
    {
        // ---- the four groups a player sees (with "Show advanced" off nothing else is shown)
        internal const string Upscaling = "1. Upscaling (FSR 4)", RayTracing = "2. Ray tracing",
                              FrameGen = "3. Frame generation and Anti-Lag", Screen = "4. Overlay and notices";
        // ---- extra groups that hold only advanced settings
        internal const string Internal = "Internal (written by the mod)", UpscalingExpert = "Upscaling: expert and troubleshooting",
                              RtLook = "Ray tracing: brightness and look", RtQuality = "Ray tracing: quality details", RtSun = "Ray tracing: sun",
                              RtDenoiser = "Ray tracing: denoiser", RtDebug = "Ray tracing: troubleshooting and bug reports",
                              RtLamps = "Ray tracing: lamps and light sources", RtFoliage = "Ray tracing: foliage and glass",
                              RtCharacters = "Ray tracing: characters and doors", RtReflections = "Ray tracing: reflections";

        internal sealed class Row
        {
            public string Section, Key, Name, Group;
            public Row(string section, string key, string name, string group) { Section = section; Key = key; Name = name; Group = group; }
        }

        const string Fsr1 = Sections.Fsr + "1. FSR 4", FsrMod = Sections.Fsr + Sections.ModuleSection, FsrDisplay = Sections.Fsr + "2. Display",
                     Fg = Sections.Fsr + "4. Frame Generation", Al2 = Sections.Fsr + "5. Anti-Lag 2",
                     Rt1 = Sections.Rt + "1. Ray tracing", RtMod = Sections.Rt + Sections.ModuleSection, Rt2 = Sections.Rt + "2. Quality",
                     Rt5 = Sections.Rt + "5. Debug", Rt9 = Sections.Rt + "9. Reflections";

        /// <summary>The settings shown by default, in display order per group. Everything else is advanced.</summary>
        internal static readonly Row[] Visible =
        {
            new Row(Fsr1, "Enable", "FSR 4 upscaling", Upscaling),
            new Row(Fsr1, "Mode in raid", "Quality mode in raid", Upscaling),
            new Row(Fsr1, "Sharpness", "Sharpness", Upscaling),
            new Row(FsrMod, "Status", "Status", Upscaling),

            new Row(Rt1, "Enable", "Ray tracing", RayTracing),
            new Row(Rt1, "Quality preset", "Quality preset", RayTracing),
            new Row(Rt2, "Bounces", "Light bounces", RayTracing),
            new Row(Rt9, "Ray-traced reflections", "Ray-traced reflections", RayTracing),
            new Row(Rt1, "Ray tracing in the hideout", "Ray tracing in the hideout", RayTracing),   // hideout
            new Row(Sections.Rt + "6. Lamps", "Ray-traced flashlight shadows", "Ray-traced flashlight shadows", RayTracing),   // light shadows
            new Row(Sections.Rt + "6. Lamps", "Shadows from all lamps", "Shadows from all lamps", RayTracing),
            new Row(Sections.Rt + "6. Lamps", "Area-light shadows", "Ceiling panel shadows (Labs)", RayTracing),   // area-light shadows
            new Row(Sections.Rt + "6. Lamps", "Light shafts", "Ray-traced light shafts", RayTracing),
            new Row(Sections.Rt + "6. Lamps", "Glowing surfaces light the room", "Glowing surfaces light the room", RayTracing),   // glowing surfaces
            new Row(Sections.Rt + "6. Lamps", "Glow light strength", "Glow light strength", RayTracing),
            new Row(Sections.Rt + "6. Lamps", "Glowing surfaces in reflections", "Glowing surfaces in reflections", RayTracing),
            new Row(Rt1, "Ray tracing in scopes", "Ray tracing in scopes", RayTracing),   // scope view
            new Row(Sections.Rt + "3. Sun", "Sun shafts", "Sun shafts", RayTracing),   // sun shafts (Off / Medium / High, a preset row)
            new Row(Sections.Rt + "10. Camera and light", "Weather", "Weather look", RayTracing),   // default: Follow weather
            new Row(Sections.Rt + "10. Camera and light", "Camera stage", "Camera stage", RayTracing),
            new Row(Sections.Rt + "10. Camera and light", "Camera colour", "Camera colour", RayTracing),
            new Row(Sections.Rt + "10. Camera and light", "Lighting look", "Lighting look", RayTracing),   // default: Realistic
            new Row(Sections.Rt + "10. Camera and light", "Sun and surface detail", "Sun and surface detail", RayTracing),   // default: Half
            new Row(Rt1, "On / off key (A/B)", "On / off compare key", RayTracing),
            new Row(RtMod, "Status", "Status", RayTracing),

            new Row(Fg, "Enable frame generation", "Frame generation", FrameGen),
            new Row(Fg, "Off while aiming through an optic", "Frame generation off in scopes", FrameGen),
            new Row(Fg, "Status", "Frame generation status", FrameGen),
            new Row(Al2, "AMD Anti-Lag 2", "Anti-Lag 2", FrameGen),

            new Row(FsrDisplay, "Show overlay", "Show overlay", Screen),
            new Row(FsrDisplay, "Overlay key", "Overlay key", Screen),
            new Row(FsrDisplay, "Show status line", "Show FSR status line", Screen),
            new Row(Sections.General, "Show notices", "Show notices", Screen),
        };

        /// <summary>Advanced settings: the group of each cfg section (a section not listed keeps its own name as the group).</summary>
        internal static readonly Dictionary<string, string> SectionGroup = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { FsrMod, Upscaling }, { Fsr1, Upscaling }, { FsrDisplay, Screen }, { Sections.Fsr + "3. Advanced", UpscalingExpert },
            { Sections.Fsr + "Internal", Internal }, { Fg, FrameGen }, { Al2, FrameGen },
            { RtMod, RayTracing }, { Rt1, RayTracing }, { Rt2, RtQuality }, { Sections.Rt + "3. Sun", RtSun }, { Sections.Rt + "4. Denoiser", RtDenoiser },
            { Rt5, RtDebug }, { Sections.Rt + "6. Lamps", RtLamps }, { Sections.Rt + "7. Foliage", RtFoliage },
            { Sections.Rt + "8. Characters and doors", RtCharacters }, { Rt9, RtReflections },
            { Sections.Rt + "10. Camera and light", RtLook },   // every section 10 setting shares this line: keep ONE, a duplicate key throws in the type initializer
            { Sections.General, Screen }, { Sections.Internal, Internal },
            { Sections.Rt + "Test", RtDebug },   // scope view: "Test: scope view off"
            { Sections.Fsr + "Test", UpscalingExpert },   // 1.4: "Test: step render ratio"
        };

        /// <summary>Retired settings: still bound (older settings files keep their line) but never shown in F12, not even with
        /// "Show advanced" (ConfigurationManager's Browsable = false). Section + key.</summary>
        internal static readonly string[][] Hidden =
        {
            new[] { Rt1, "GI before HBAO" },   // 1.3.0: the game's HBAO is an image effect, there is no order to keep (A1)
            new[] { Rt1, "Allow on cards under 12 GB" },   // 1.5.3: video memory is no longer a gate (every RX 9000 card runs; under 16 GB starts at Low)
        };

        /// <summary>Advanced settings with a clearer F12 name than their cfg key, or another group than their section's
        /// (null name = keep the key; null group = the section's group).</summary>
        internal static readonly Row[] AdvancedRows =
        {
            new Row(FsrMod, "Load at game start", "Load FSR 4 at game start", null),
            new Row(Fsr1, "Mode in hideout and menus", "Quality mode in hideout and menus", null),
            new Row(Fsr1, "Match game texture sharpening for upscaling", "Sharp textures (as with the game's FSR 3)", null),
            new Row(Fsr1, "Upscaler", "Upscaler", null),
            new Row(Fsr1, "Native AA", "Native AA", null),
            new Row(FsrDisplay, "Compare key", "FSR 4 / FSR 3 compare key", null),
            new Row(FsrDisplay, "Graphics menu integration", "Show AMD FSR 4 in the Graphics menu", null),
            new Row(FsrDisplay, "Sharpness row in Graphics menu", "Sharpness row in the Graphics menu", null),
            new Row(Sections.Fsr + "3. Advanced", "Infinite depth", "Infinite depth", null),
            new Row(Sections.Fsr + "3. Advanced", "Reactive mask", "Reactive mask", null),
            new Row(Sections.Fsr + "3. Advanced", "Detailed FSR log", "Detailed FSR log", null),
            new Row(Sections.Fsr + "Internal", "ConfigVersion", "Settings version", null),
            new Row(Al2, "Status", "Anti-Lag 2 status", null),

            new Row(RtMod, "Load at game start", "Load ray tracing at game start", null),
            new Row(Rt1, "Indirect light (GI + AO)", "Bounce light and corner shading", null),
            new Row(Rt1, "Sun shadows", "Ray-traced sun shadows", null),
            new Row(Sections.Rt + "3. Sun", "Sun shaft strength", "Sun shaft strength", null),   // sun shafts
            new Row(Sections.Rt + "3. Sun", "Sun shafts at night (moon)", "Sun shafts at night (moon; reserved, does nothing yet)", null),
            new Row(Rt1, "VRAM guard", "Video memory guard", null),
            new Row(Rt1, "Rebuild hideout scene", "Rebuild hideout scene (ray tracing)", null),   // hideout
            new Row(Sections.Fsr + "3. Advanced", "Allow non-AMD graphics cards", "Allow unsupported graphics cards (testing)", null),
            new Row(Rt1, "GI strength", "Bounce light brightness (GI strength)", RtLook),
            new Row(Rt1, "AO strength", "Corner shading strength (AO strength)", RtLook),
            new Row(Rt1, "AO strength with game SSAO", "Corner shading with the game's SSAO", RtLook),
            new Row(Rt1, "Game match", "Match the game's brightness", RtLook),
            new Row(Rt1, "Game match: darkest", "Match: darkest", RtLook),
            new Row(Rt1, "Game match: brightest", "Match: brightest", RtLook),
            new Row(Rt1, "Game match: tint", "Match: colour", RtLook),
            new Row(Rt1, "Game match: indoor blend", "Match: indoor blend", RtLook),
            new Row(Rt1, "Game diffuse factor at hits", "Game diffuse factor at ray hits", RtLook),   // 1.4, default 1
            new Row(Rt9, "Material gloss from the game", "Material gloss from the game", null),   // 1.4, default on
            new Row(Sections.Rt + "7. Foliage", "Glass opacity from the material", "Glass opacity from the material", null),   // 1.4
            new Row(Rt2, "Underground maps: no sky light at hits", null, RtLook),
            new Row(Rt2, "Checkerboard GI", "Checkerboard (half the bounce rays)", null),
            new Row(Rt2, "GI rays per pixel", "Bounce rays per pixel", null),
            new Row(Rt2, "GI max distance (m)", "Bounce light distance (m)", null),
            new Row(Rt2, "GI fade width (m)", "Bounce light fade (m)", null),
            new Row(Rt2, "GI max ray length (m)", "Bounce ray length (m)", null),
            new Row(Rt2, "Max radiance", "Brightness limit", null),
            new Row(Sections.Rt + "4. Denoiser", "No denoiser", "Denoiser off (raw picture)", null),
            new Row(Rt5, "RR debug", "Denoiser debug mode", null),
            new Row(Rt5, "RR validation", "Denoiser validation", null),
            new Row(Rt5, "Last render size (automatic)", "Last picture size", Internal),
            new Row(Rt5, ToastRT.RtPresets.AoHbaoMovedKey, "AO with game SSAO moved to 0.5", Internal),
            new Row(Rt5, ToastRT.RtPresets.DefaultsOn14Key, "1.4 settings switched on", Internal),
            new Row(Rt5, ToastRT.RtPresets.DefaultsOff151Key, "1.5.1 settings switched", Internal),
            new Row(Rt5, ToastRT.RtPresets.Defaults152Key, "1.5.2 settings switched", Internal),
            new Row(Sections.Rt + "6. Lamps", "Lamp max radiance", "Lamp brightness limit", null),
            new Row(Sections.Rt + "7. Foliage", "Terrain trees", "Unused (terrain trees)", null),
            new Row(Sections.Rt + "7. Foliage", "GI leaf range (m)", "Bounce light leaf range (m)", null),
            new Row(Sections.Rt + "8. Characters and doors", "TLAS rebuild every N frames", "Full scene refresh every N frames", null),
            new Row(Sections.Rt + "8. Characters and doors", "Debug: show proxies", "Debug: show character shapes", null),
            // skinned characters (real shapes)
            new Row(Sections.Rt + "8. Characters and doors", "Real shapes: other characters", "Real shapes of players, bots and bodies", null),
            new Row(Sections.Rt + "8. Characters and doors", "Real shapes: how many", "Real shapes: nearest players and bots", null),
            new Row(Sections.Rt + "8. Characters and doors", "Real shapes: range (m)", "Real shapes: range (m)", null),
            new Row(Sections.Rt + "8. Characters and doors", "Real shapes: own weapon and arms", "Real shape of your weapon and arms", null),
            new Row(Sections.Rt + "8. Characters and doors", "Real shapes: own body", "Real shape of your body", null),
            // scope view (the mode row is visible above)
            new Row(Rt1, "Scope GI resolution", "Scopes: bounce light resolution", RtQuality),
            new Row(Rt1, "Scope GI bounces", "Scopes: light bounces", RtQuality),
        };

        private static Dictionary<string, Row> _visible, _advanced;
        private static HashSet<string> _hidden;
        private static string Id(string section, string key) => section + "\u0001" + key;

        private static void Index()
        {
            if (_visible != null) return;
            var v = new Dictionary<string, Row>(StringComparer.Ordinal);
            foreach (Row r in Visible) v[Id(r.Section, r.Key)] = r;
            var a = new Dictionary<string, Row>(StringComparer.Ordinal);
            foreach (Row r in AdvancedRows) a[Id(r.Section, r.Key)] = r;
            var h = new HashSet<string>(StringComparer.Ordinal);
            foreach (string[] r in Hidden) h.Add(Id(r[0], r[1]));
            _hidden = h;
            _advanced = a;
            _visible = v;
        }

        /// <summary>The visible row of a setting, or null (= advanced).</summary>
        internal static Row VisibleRow(string section, string key)
        {
            Index();
            Row r;
            return _visible.TryGetValue(Id(section, key), out r) ? r : null;
        }

        /// <summary>The F12 group of an advanced setting.</summary>
        internal static string AdvancedGroup(string section, string key)
        {
            Index();
            Row r;
            if (_advanced.TryGetValue(Id(section, key), out r) && r.Group != null) return r.Group;
            string g;
            return SectionGroup.TryGetValue(section, out g) ? g : section;
        }

        /// <summary>Fills the F12 tag of every bound entry of <paramref name="cfg"/>. Returns how many entries were laid out
        /// (entries without our tag are left alone). Idempotent; never throws for a single entry.</summary>
        internal static int Apply(ConfigFile cfg)
        {
            if (cfg == null) return 0;
            Index();
            int n = 0;
            var defs = new List<ConfigDefinition>(cfg.Keys);
            for (int i = 0; i < defs.Count; i++)
            {
                ConfigDefinition d = defs[i];
                try
                {
                    ConfigurationManagerAttributes a = Tag(cfg[d]);
                    if (a == null) continue;
                    Row v;
                    if (_hidden.Contains(Id(d.Section, d.Key)))
                    {
                        a.Browsable = false;
                        a.IsAdvanced = true;
                        a.Category = AdvancedGroup(d.Section, d.Key);
                    }
                    else if (_visible.TryGetValue(Id(d.Section, d.Key), out v))
                    {
                        a.IsAdvanced = false;
                        a.DispName = v.Name;
                        a.Category = v.Group;
                        a.Order = 100000 - 10 * IndexInGroup(v);   // above every advanced row of the same group
                    }
                    else
                    {
                        a.IsAdvanced = true;
                        Row r;
                        a.DispName = _advanced.TryGetValue(Id(d.Section, d.Key), out r) && r.Name != null ? r.Name : null;
                        a.Category = AdvancedGroup(d.Section, d.Key);
                    }
                    n++;
                }
                catch (Exception) { }
            }
            return n;
        }

        /// <summary>How many bound entries are shown with "Show advanced" off (log line, offline test).</summary>
        internal static int VisibleCount(ConfigFile cfg)
        {
            if (cfg == null) return 0;
            int n = 0;
            foreach (ConfigDefinition d in cfg.Keys)
            {
                ConfigurationManagerAttributes a = Tag(cfg[d]);
                if (a != null && a.IsAdvanced != true) n++;
            }
            return n;
        }

        internal static ConfigurationManagerAttributes Tag(ConfigEntryBase e)
        {
            object[] tags = e?.Description?.Tags;
            if (tags == null) return null;
            foreach (object t in tags) if (t is ConfigurationManagerAttributes a) return a;
            return null;
        }

        private static int IndexInGroup(Row v)
        {
            int k = 0;
            foreach (Row r in Visible)
            {
                if (ReferenceEquals(r, v)) return k;
                if (r.Group == v.Group) k++;
            }
            return k;
        }
    }
}
