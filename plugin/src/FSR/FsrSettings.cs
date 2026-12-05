// Settings of the FSR module, bound in spt.redstone.cfg under the sections "FSR: 1. FSR 4", "FSR: 2. Display", "FSR: 3. Advanced"
// and "FSR: Internal". Section names stay as they are; the F12 layout (visible rows, names, groups) comes from Redstone.F12Menu.Apply.
// Since 1.3 some keys have new names (FsrKeyMigration below): a silent rename at every start, before any key is bound, moves the
// values a player changed under one of our older names to the new name. After the binds, every entry left unbound in our own
// "1. FSR 4" and "3. Advanced" sections is dropped (a generic rule: the code names no retired key).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace Redstone.Fsr
{
    // The F12 tags are the host's Redstone.ConfigurationManagerAttributes (DispName / Category / IsAdvanced are set by
    // Redstone.F12Menu.Apply).

    // Which AMD upscaler runs (setting "Upscaler", stored as AMD's names "FSR 4" / "FSR 3.1"; FsrSettings.UpscalerChoice).
    public enum UpscalerVersion
    {
        Fsr4WithFallback = 0,   // the newest FSR 4 upscaler in rt/; FSR 3.1 by itself where FSR 4 cannot run
        Fsr31Only = 1,          // always the FSR 3.1 upscaler
    }

    // Mode for one kind of scene. FollowGraphicsMenu = whatever the AMD FSR 4 row of the Graphics menu says.
    public enum EModeChoice { FollowGraphicsMenu, FullResolution, Quality, Balanced, Performance, UltraPerformance }

    internal static class FsrSettings
    {
        // section names in spt.redstone.cfg: "FSR: " + the name
        public const string MainSection = Redstone.Sections.Fsr + "1. FSR 4";
        public const string DisplaySection = Redstone.Sections.Fsr + "2. Display";
        public const string AdvancedSection = Redstone.Sections.Fsr + "3. Advanced";
        public const string InternalSection = Redstone.Sections.Fsr + "Internal";

        // ---- defaults, checked in game. To go back to the 1.2 values, set 0.5f / true here: the rename below
        //      then still keeps every value a player changed (it compares with the 1.2 default, not with these).
        /// Sharpness: 0.2, the best value measured against ground truth on an RX 9070 XT at Quality
        /// (+0.48 dB, 11 % less shimmer than 0.5; 0.8 gave 39 % more shimmer).
        internal const float SharpnessDefault = 0.2f;
        /// At Native AA an untouched Sharpness means no sharpening (measured best there: +1.16 dB, 17 % less shimmer);
        /// a value the player chose is used as it is (FsrRules.EffectiveSharpness).
        internal const float FullResolutionSharpnessDefault = 0f;

        /// "Mode in raid" for a new settings file (1.5.3 owner decision): Quality on every card. A saved value is never changed.
        /// Quality applies only while an AMD FSR 4 mode is picked in the Graphics menu (a new install picks it once: FirstStartPick).
        internal static EModeChoice ModeInRaidDefault()
        {
            int mb = 0;
            try { Redstone.GpuInfo g = Redstone.Plugin.Gpu; if (g != null) mb = g.VramMB; } catch (Exception) { }
            return ModeInRaidFor(mb);
        }

        internal static EModeChoice ModeInRaidFor(int vramMB) => EModeChoice.Quality;   // owner 1.5.3: FSR 4 Quality on every card (vramMB kept for the tests)

        /// 1.5.3 (owner): a new install picks AMD FSR 4 Quality once in Settings > Graphics when the game's upscaler row is Off and DLSS
        /// is not in use (FirstStartPick, from Plugin.Update once the game's settings exist). An existing settings file never changes
        /// the player's Graphics menu.
        internal static bool NewSettingsFile;
        private static bool _firstPickDone;

        internal static void FirstStartPick()
        {
            if (_firstPickDone) return;
            if (!NewSettingsFile) { _firstPickDone = true; return; }
            if (!Comfort.Common.Singleton<EFT.Settings.SettingsManager>.Instantiated) return;
            _firstPickDone = true;
            try
            {
                var gs = Comfort.Common.Singleton<EFT.Settings.SettingsManager>.Instance.Graphics;
                var g = gs.Settings;
                if (g.FSR3Mode.Value != EFT.Settings.Graphics.EFSR3Mode.Off || g.DLSSEnabled) { Plugin.Log.LogInfo("[fsr] new install: the Graphics menu already has an upscaler (" + g.FSR3Mode.Value + (g.DLSSEnabled ? ", DLSS" : "") + "): left as it is"); return; }
                g.FSR3Mode.Value = EFT.Settings.Graphics.EFSR3Mode.Quality;
                var _ = gs.Save();
                Plugin.Log.LogInfo("[fsr] new install: AMD FSR 4 Quality picked in Settings > Graphics (once)");
            }
            catch (Exception e) { Plugin.Log.LogWarning("[fsr] new install: could not pick AMD FSR 4 Quality in the Graphics menu: " + e.Message); }
        }

        private static bool KeyInFile(ConfigFile c, string section, string key)
        {
            try
            {
                string path = c.ConfigFilePath;
                if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return false;
                bool inSection = false;
                foreach (string raw in System.IO.File.ReadAllLines(path))
                {
                    string l = raw.Trim();
                    if (l.StartsWith("[", StringComparison.Ordinal)) { inSection = l == "[" + section + "]"; continue; }
                    if (inSection && l.StartsWith(key, StringComparison.Ordinal) && l.Substring(key.Length).TrimStart().StartsWith("=", StringComparison.Ordinal)) return true;
                }
            }
            catch (Exception) { return true; }   // unreadable: never treated as a new install (the Graphics menu is not touched)
            return false;
        }

        /// Infinite depth: off = FSR gets the camera's real far plane, as the game's own FSR 3 does.
        internal const bool InfiniteDepthDefault = false;

        // Entries that set how FSR 4 renders ("1. FSR 4" first, then "3. Advanced").
        internal static ConfigEntry<bool> Enabled, FullResolution;
        internal static ConfigEntry<string> Upscaler;      // FsrKeyMigration.UpscalerFsr4 / UpscalerFsr31 (AMD's names); read as UpscalerChoice
        /// The Upscaler setting as our enum.
        internal static UpscalerVersion UpscalerChoice =>
            Upscaler != null && Upscaler.Value == FsrKeyMigration.UpscalerFsr31 ? UpscalerVersion.Fsr31Only : UpscalerVersion.Fsr4WithFallback;
        internal static ConfigEntry<float> Sharpness;
        internal static ConfigEntry<bool> InfiniteDepth, AutoReactive, DebugLog;

        // main
        public static ConfigEntry<bool>      MatchMipBias;

        public static ConfigEntry<EModeChoice> ModeInRaid;
        public static ConfigEntry<EModeChoice> ModeOutOfRaid;

        // display / menu / keys
        public static ConfigEntry<KeyboardShortcut> CompareKey;
        public static ConfigEntry<KeyboardShortcut> OverlayKey;
        public static ConfigEntry<bool>      ShowOverlay;
        public static ConfigEntry<bool>      ShowStatus;
        public static ConfigEntry<float>     StatusSeconds;
        public static ConfigEntry<bool>      MenuIntegration;
        public static ConfigEntry<bool>      MenuSharpnessRow;

        // advanced
        public static ConfigEntry<string>    FsrDevice;     // "FSR device": Auto | Shared with ray tracing | Own device
        public static ConfigEntry<bool>      AllowNonAmd;
        public static ConfigEntry<bool>      MenuTestRelabel;

        // ---- 1.4 keys, bound in Bind. Until a key is bound its entry is null: read through the helpers below, which give the
        //      default then.
        public const string TestSection = Redstone.Sections.Fsr + "Test";           // "FSR: Test"
        public static ConfigEntry<bool> ScopeMotionFg;          // 3. Advanced > Scope picture motion (FG), default on
        public static ConfigEntry<bool> DynamicResContext;      // 3. Advanced > Dynamic resolution context, on
        public static ConfigEntry<bool> SmoothRatioSteps;       // 3. Advanced > Smooth ratio steps, on
        public static ConfigEntry<bool> GameColourBuffer;       // 3. Advanced > Use the game colour buffer, on
        public static ConfigEntry<bool> FsrMipBias;             // 3. Advanced > Texture sharpness for FSR (mip bias), on (since 1.4.0)
        public static ConfigEntry<bool> FullJitterSpread;       // 3. Advanced > Full jitter spread, on (since 1.4.0)
        public static ConfigEntry<bool> ScopeFsr4;              // 3. Advanced > FSR 4 in scopes, on (since 1.4.0)
        public static ConfigEntry<bool> CharacterMotionRt;      // 3. Advanced > Character motion from ray tracing, on (since 1.4.0)
        public static ConfigEntry<KeyboardShortcut> DebugViewKey;      // 3. Advanced > FSR debug view key, Left Ctrl + F8
        public static ConfigEntry<KeyboardShortcut> TestStepRatioKey;  // Test > Test: step render ratio, unbound
        internal static bool ScopeMotionFgOn => On(ScopeMotionFg, true);
        internal static bool DynamicResContextOn => On(DynamicResContext, true);
        internal static bool SmoothRatioStepsOn => On(SmoothRatioSteps, true);
        internal static bool GameColourBufferOn => On(GameColourBuffer, true);
        internal static bool FsrMipBiasOn => On(FsrMipBias, false);
        internal static bool FullJitterSpreadOn => On(FullJitterSpread, false);
        internal static bool ScopeFsr4On => On(ScopeFsr4, false);
        internal static bool CharacterMotionRtOn => On(CharacterMotionRt, false);
        internal static readonly KeyboardShortcut DebugViewKeyDefault = new KeyboardShortcut(KeyCode.F8, KeyCode.LeftControl);
        internal static KeyboardShortcut DebugViewShortcut => DebugViewKey != null ? DebugViewKey.Value : DebugViewKeyDefault;
        internal static KeyboardShortcut TestStepRatioShortcut => TestStepRatioKey != null ? TestStepRatioKey.Value : KeyboardShortcut.Empty;
        private static bool On(ConfigEntry<bool> e, bool unboundDefault) => e != null ? e.Value : unboundDefault;

        public static ConfigEntry<string>    StartGuard;    // Internal: set while FSR 4 starts / first renders (FsrGuard)
        private static ConfigEntry<string>   _version;
        private static ConfigFile _file;

        internal static void Save() { _file.Save(); FlushToDisk(_file.ConfigFilePath); }

        // ConfigFile.Save writes through the OS cache; force it to the disk so a crash right after cannot lose it.
        private static void FlushToDisk(string path)
        {
            try { using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) fs.Flush(true); }
            catch (Exception e) { Plugin.Log.LogWarning("[config] flush failed: " + e.Message); }
        }

        private static ConfigDescription Main(string desc, int order, AcceptableValueBase range = null)
            => new ConfigDescription(desc, range, new Redstone.ConfigurationManagerAttributes { Order = order });

        private static ConfigDescription Adv(string desc, int order = 0, AcceptableValueBase range = null)
            => new ConfigDescription(desc, range, new Redstone.ConfigurationManagerAttributes { Order = order, IsAdvanced = true });

        internal static void Bind(ConfigFile config)
        {
            _file = config;
            RenameOldKeys(config);   // first, before any key is bound

            // Player-facing descriptions. Which rows are visible or advanced, and their F12 names and groups, are set in
            // Redstone.F12Menu.
            Enabled = config.Bind(MainSection, "Enable", true,
                Main("Turns FSR 4 upscaling on or off (AMD Radeon RX 9000). Off: the game's own FSR 3.0 renders and the Graphics " +
                     "menu shows its usual FSR 3.0 row; FSR 4 is unloaded and the video memory it used is given back.", 50));
            Upscaler = config.Bind(MainSection, FsrKeyMigration.UpscalerKey, FsrKeyMigration.UpscalerFsr4,
                Main("Which AMD upscaler is used. FSR 4 = the newest FSR 4 that comes with the mod (rt folder); if FSR 4 is not " +
                     "available on this graphics card or fails, FSR 3.1 takes over by itself. FSR 3.1 = always FSR 3.1. A change " +
                     "applies right away, with one short pause.", 40,
                     new AcceptableValueList<string>(FsrKeyMigration.UpscalerFsr4, FsrKeyMigration.UpscalerFsr31)));
            Sharpness = config.Bind(MainSection, FsrKeyMigration.SharpnessKey, SharpnessDefault,
                Main("How strong AMD's sharpening pass is after upscaling. 0 switches the pass off. The default 0.2 gives the steadiest " +
                     "picture; at Native AA the default means no sharpening. Costs next to nothing. Also in Settings > Graphics as " +
                     "'AMD FSR 4 sharpness'.", 30,
                     new AcceptableValueRange<float>(0f, 1f)));
            FullResolution = config.Bind(MainSection, FsrKeyMigration.FullResolutionKey, false,
                Main("Renders at (almost) full resolution and uses FSR 4 only to smooth edges: the best picture and the lowest " +
                     "frame rate. The same as picking Native AA in the AMD FSR 4 row of the Graphics menu.", 20));
            // Key names have no apostrophe: BepInEx's ConfigDefinition rejects = \n \t \\ " ' [ ] in section and key names
            // (check/run.sh validates every key).
            // Technical: while FSR 4 renders, the game is told "FSR 3 is upscaling" when it asks (CameraManager only), so it uses the
            // same texture mip bias (-1.5) and the same turn-off steps as with its own FSR 3; off = the game is told the truth (no upscaler mip bias).
            MatchMipBias = config.Bind(MainSection, "Match game texture sharpening for upscaling", true,
                Main("Keeps textures as sharp as with the game's own FSR 3. Off = textures look a little blurrier. Leave on.", 12));

            NewSettingsFile = !KeyInFile(config, MainSection, "Mode in raid");   // 1.5.3: a new install (before the Bind writes it)
            ModeInRaid = config.Bind(MainSection, "Mode in raid", ModeInRaidDefault(),
                Main("FSR 4 quality mode in raids. FollowGraphicsMenu = what you picked in Settings > Graphics (AMD FSR 4 row). " +
                     "Quality = best picture, Balanced / Performance / UltraPerformance = more frames, softer picture, FullResolution = full " +
                     "resolution. Only used while an AMD FSR 4 mode is picked in the Graphics menu (a new install picks it once). Default: Quality. " +
                     "A change causes one short hitch.", 9));
            ModeOutOfRaid = config.Bind(MainSection, "Mode in hideout and menus", EModeChoice.FollowGraphicsMenu,
                Main("FSR 4 quality mode in the hideout and the menus (works like 'Quality mode in raid').", 8));
            CompareKey = config.Bind(DisplaySection, "Compare key", new KeyboardShortcut(KeyCode.F5, KeyCode.LeftControl),
                Main("Switches between FSR 4 and the game's own FSR 3 while you play, to compare them (Left Ctrl + F5). " +
                     "Every game start begins with FSR 4.", 50));
            OverlayKey = config.Bind(DisplaySection, "Overlay key", new KeyboardShortcut(KeyCode.F4, KeyCode.LeftControl),
                Main("Shows or hides the overlay (Left Ctrl + F4), same as 'Show overlay'.", 45));
            ShowOverlay = config.Bind(DisplaySection, "Show overlay", false,
                Main("A small panel with what the mod is doing: resolution, FSR 4 mode, ray tracing state and cost, frame rate. " +
                     "Turn it on to check that everything runs.", 40));
            ShowStatus = config.Bind(DisplaySection, "Show status line", true,
                Main("A short line at the top of the screen for a few seconds when a raid or the hideout starts and when FSR 4 " +
                     "changes, e.g. 'FSR 4.1.1 active - 1440p -> 2160p - Quality'.", 30));
            StatusSeconds = config.Bind(DisplaySection, "Status line seconds", 6f,
                Main("How long the status line stays on screen.", 20, new AcceptableValueRange<float>(2f, 20f)));
            MenuIntegration = config.Bind(DisplaySection, "Graphics menu integration", true,
                Main("Shows 'AMD FSR 4' (with a Native AA mode) in place of the game's 'FSR 3.0' row in Settings > Graphics. " +
                     "Applies the next time you open the settings.", 10));
            MenuSharpnessRow = config.Bind(DisplaySection, "Sharpness row in Graphics menu", true,
                Main("Adds an 'AMD FSR 4 sharpness' row under the AMD FSR 4 row in Settings > Graphics.", 5));

            // ---- advanced
            InfiniteDepth = config.Bind(AdvancedSection, FsrKeyMigration.InfiniteDepthKey, InfiniteDepthDefault,
                Adv("AMD FSR's infinite depth: tells FSR that the depth buffer has no far limit. Off (default) = FSR gets the " +
                    "camera's real far plane, as the game's own FSR 3 does."));
            AutoReactive = config.Bind(AdvancedSection, FsrKeyMigration.AutoReactiveKey, true,
                Adv("AMD FSR's reactive mask: every frame, finds where see-through effects (particles, smoke, sparks, glass) " +
                    "changed the picture, so the upscaler leans less on earlier frames there. Used by the FSR 3.1 fallback only; " +
                    "FSR 4 does not use it. Small cost."));
            DebugLog = config.Bind(AdvancedSection, FsrKeyMigration.DebugLogKey, false,
                Adv("Writes extra FSR lines (from the mod and from its native part) to the BepInEx log. Useful for bug reports."));
            // FSR 4's DirectX 12 device (RtFsrConfig.deviceMode). Auto = the build's measured default (its own device).
            FsrDevice = config.Bind(AdvancedSection, "FSR device", FsrRules.DeviceAuto,
                Adv("Where AMD FSR 4 runs. Auto (recommended) = its own device, or the ray-tracing device while \"Character motion from " +
                    "ray tracing\" is on (the default; no measurable cost). Shared with ray tracing = the device ray tracing uses " +
                    "(about 12 MB less video memory; if ray tracing stops, FSR 4 moves to its own device by itself). " +
                    "Own device = always separate. Applies at once, with a short hitch.", 0,
                    new AcceptableValueList<string>(FsrRules.DeviceAuto, FsrRules.DeviceShared, FsrRules.DeviceOwn)));
            AllowNonAmd = config.Bind(AdvancedSection, "Allow non-AMD graphics cards", false,
                // supported-card gate: the key keeps its older name; it allows any card SPT-Redstone does not support
                Adv("For testing only: lets SPT-Redstone run on a graphics card it does not support (anything but the supported " +
                    "AMD Radeon RX 9000 cards). Not supported: things may not work or look wrong. Leave off."));
            MenuTestRelabel = config.Bind(AdvancedSection, FsrKeyMigration.MenuTestKey, false,
                Adv("For testing the mod only. Leave off."));

            // ---- 1.4: every new FSR key; readers use the *On / *Shortcut helpers above (unbound = the first 1.4 test build's
            //      defaults, for offline tests). Since 1.4.0 every row is on by default; a file that still has a test build's old
            //      default gets the new one once (DefaultsOn14 below).
            ScopeMotionFg = config.Bind(AdvancedSection, "Scope picture motion (FG)", true,
                Adv("While you aim through a scope, frame generation is told how the picture inside the scope moves (the scope's own " +
                    "view sways with the weapon), so generated frames keep the scope picture steady. Off = as in 1.3."));
            DynamicResContext = config.Bind(AdvancedSection, "Dynamic resolution context", true,
                Adv("FSR 4 keeps one context for every render size up to the mode's size, so a change of the render size causes no " +
                    "FSR pause and no lost history. Off = a new FSR context for each size (a short pause), as in 1.3."));
            SmoothRatioSteps = config.Bind(AdvancedSection, "Smooth ratio steps", true,
                Adv("A change of the render resolution (FSR mode, Native AA) takes effect between two frames, so no frame is shown " +
                    "without FSR 4. Off = the game's own way: one or two blurry frames at each change."));
            GameColourBuffer = config.Bind(AdvancedSection, "Use the game colour buffer", true,
                Adv("FSR 4 reads the picture straight from the game's own copy instead of making one more copy each frame. Slightly " +
                    "faster; the picture is the same. Off = the 1.3 copy."));
            FsrMipBias = config.Bind(AdvancedSection, "Texture sharpness for FSR (mip bias)", true,
                Adv("While FSR 4 upscales, textures are sampled as sharp as AMD recommends for the upscaling factor (the game does this " +
                    "only for DLSS). Crisper textures at Quality and below; fine patterns may shimmer a little more. Off = the game's " +
                    "texture sharpness for FSR (as in 1.3)."));
            FullJitterSpread = config.Bind(AdvancedSection, "Full jitter spread", true,
                Adv("While FSR 4 upscales, the camera's sub-pixel jitter covers the whole pixel (AMD's assumption) instead of the " +
                    "game's three quarters. Slightly finer detail and less shimmer on edges and thin lines. Off = the game's " +
                    "jitter (as in 1.3)."));
            ScopeFsr4 = config.Bind(AdvancedSection, "FSR 4 in scopes", true,
                Adv("The picture inside magnified scopes is smoothed by FSR 4 (at full scope resolution) instead of the game's own " +
                    "anti-aliasing. Less shimmer in the scope; costs about 0.7 ms while you aim and 90 MB of video memory during a raid. Works " +
                    "only when the mod's FSR 4 files support it; otherwise nothing changes. Set by the ray-tracing Quality preset: off at Low, " +
                    "on from Medium up."));
            CharacterMotionRt = config.Bind(AdvancedSection, "Character motion from ray tracing", true,
                Adv("Players, bots and bodies get their motion from the ray-traced character shapes, so FSR 4 and frame generation " +
                    "smear them less while they move. Needs ray tracing with real character shapes; with \"FSR device\" Auto, FSR then " +
                    "runs on the shared device. Off = the game's motion (as in 1.3). Set by the ray-tracing Quality preset: off at Low " +
                    "(no real character shapes there), on from Medium up."));
            DebugViewKey = config.Bind(AdvancedSection, "FSR debug view key", DebugViewKeyDefault,
                Adv("Shows AMD's FSR debug view (motion and how much FSR trusts its history) while the view is on (Left Ctrl + F8). " +
                    "For bug reports; the first use creates the FSR context once more (a short pause)."));
            TestStepRatioKey = config.Bind(TestSection, "Test: step render ratio", KeyboardShortcut.Empty,
                Adv("For testing the mod only (unbound): each press steps the render resolution 1.6x -> 1.7x -> back, about one " +
                    "second apart, and writes one '[fsr] step' line per step to the log (frame times around each step)."));

            StartGuard = config.Bind(InternalSection, "FSR 4 start guard", "",
                new ConfigDescription("Written by the mod while FSR 4 starts. If the game closes unexpectedly then, the next start uses " +
                    "the game's own upscaling once and says so.",
                    null, new Redstone.ConfigurationManagerAttributes { IsAdvanced = true, ReadOnly = true, Order = -90 }));
            _version = config.Bind(InternalSection, "ConfigVersion", "",
                new ConfigDescription("Written by the mod. Do not change.",
                    null, new Redstone.ConfigurationManagerAttributes { IsAdvanced = true, ReadOnly = true, Order = -100 }));

            DefaultsOn14(config);
            PresetRows();
            DropRetired(config);
            Migrate(config);
            Redstone.F12Menu.Apply(config);   // F12 layout
        }

        // Older key names -> new key names, unused entries dropped (silent, idempotent; one Info line when something changed). A
        // method of its own: check/FSR reads the section and key literals of Bind's IL, which must hold no other string before them.
        private static void RenameOldKeys(ConfigFile config)
        {
            string renamed = FsrKeyMigration.Run(config, out string renameWarning);
            if (renameWarning != null) Plugin.Log.LogWarning("[config] " + renameWarning);
            if (renamed != null) Plugin.Log.LogInfo("[config] " + renamed);
        }

        // Entries of "1. FSR 4" and "3. Advanced" that no bind adopted: settings this version does not have (any older build's).
        // Only this class binds keys in those two sections, so everything still orphaned there after Bind is retired.
        private static void DropRetired(ConfigFile config)
        {
            int n = FsrKeyMigration.DropUnbound(config, MainSection, AdvancedSection);
            if (n <= 0) return;
            config.Save();
            Plugin.Log.LogInfo("[config] " + n + " retired FSR entr" + (n == 1 ? "y" : "ies") + " removed");
        }

        /// Marker key (FSR: Internal, written by the mod) of the one-time switch of the 1.4 optional FSR rows to their new default.
        internal const string DefaultsOn14Key = "1.4 settings: new defaults applied (automatic)";

        // Once per settings file (1.4.0): each 1.4 FSR row that the earlier 1.4 test builds shipped off and that still holds false gets its new default (on); a value the player changed stays (all four were off before, so
        // on = changed). The marker records that this ran, so turning one off afterwards sticks. A new file has the new defaults.
        // "Character motion from ray tracing" on puts FSR on the shared device under "FSR device" Auto (FsrBackend.DeviceModeNow).
        // A method of its own, so Bind's IL keeps only the section and key literals.
        private static void DefaultsOn14(ConfigFile config)
        {
            try
            {
                ConfigEntry<bool> done = config.Bind(InternalSection, DefaultsOn14Key, false,
                    new ConfigDescription("Written by the mod: the 1.4 FSR settings that test builds had off were switched on once. Do not change.",
                        null, new Redstone.ConfigurationManagerAttributes { IsAdvanced = true, ReadOnly = true, Order = -95 }));
                if (done.Value) return;
                var moved = new List<string>();
                bool save = config.SaveOnConfigSet;
                config.SaveOnConfigSet = false;
                try
                {
                    foreach (ConfigEntry<bool> e in new[] { FsrMipBias, FullJitterSpread, ScopeFsr4, CharacterMotionRt })
                    {
                        if (e == null || e.Value || !(bool)e.DefaultValue) continue;
                        e.Value = true;
                        moved.Add(e.Definition.Key);
                    }
                    done.Value = true;
                }
                finally { config.SaveOnConfigSet = save; }
                Save();
                if (moved.Count > 0)
                    Plugin.Log.LogInfo("[config] 1.4 settings at their old default (off) switched to the new default (once): " + string.Join(", ", moved.ToArray()));
            }
            catch (Exception e) { Plugin.Log.LogWarning("[config] 1.4 default switch skipped: " + e.Message); }
        }

        // 1.5: "FSR 4 in scopes" and "Character motion from ray tracing" are rows of the ray-tracing Quality preset (off at Low,
        // on from Medium up = their defaults); the RT presets bound before this module started, so the rows join late. A method
        // of its own (check/FSR reads Bind's IL only). No-op when the RT presets are not up.
        private static void PresetRows()
        {
            try
            {
                ToastRT.RtPresets.AddLate(ScopeFsr4, false, true, true, true);
                ToastRT.RtPresets.AddLate(CharacterMotionRt, false, true, true, true);
            }
            catch (Exception e) { Plugin.Log.LogWarning("[config] FSR preset rows skipped: " + e.Message); }
        }

        // Only the version stamp; every value is kept (the key renames ran before the binds, FsrKeyMigration).
        private static void Migrate(ConfigFile config)
        {
            string from = _version.Value;
            if (from == Plugin.Version) return;
            if (!string.IsNullOrEmpty(from))
                Plugin.Log.LogInfo("[config] version " + from + " -> " + Plugin.Version + ": settings kept (no reset).");
            _version.Value = Plugin.Version;
            config.Save();
        }
    }

    /// The silent key rename of 1.3 (runs first in FsrSettings.Bind, at every start; no notice). The keys use AMD's own terms
    /// (FidelityFX SDK / AMD Software wording): Upscaler ("FSR 4" / "FSR 3.1"), Sharpness, Native AA, Infinite depth, Reactive mask.
    /// Only names that were ours are renamed; any other retired entry is dropped after the binds (DropUnbound) and its setting
    /// starts from the default.
    /// BepInEx keeps every key of the file that is not bound yet in ConfigFile.OrphanedEntries, and Bind adopts an orphan's value
    /// for its own key, so the rename works on that dictionary:
    ///   - a file of 1.0-1.2 is recognised by its ConfigVersion below 1.3. Its values move to the new keys (same name or not) unless
    ///     they equal the old default: an untouched setting gets the new default;
    ///   - the interim names of 1.3 development builds move to the new keys (their defaults are the new ones);
    ///   - removed keys (and leftovers of 1.0-1.2) are dropped;
    ///   - anything changed: the file is saved once and one Info line is returned.
    /// A second start finds an up-to-date file and changes nothing.
    internal static class FsrKeyMigration
    {
        // key names (bound by FsrSettings.Bind): AMD's terms; the log switch keeps our own wording (AMD's "debug checker" is a
        // different feature)
        internal const string UpscalerKey = "Upscaler", SharpnessKey = "Sharpness", FullResolutionKey = "Native AA", InfiniteDepthKey = "Infinite depth",
                              AutoReactiveKey = "Reactive mask", DebugLogKey = "Detailed FSR log", MenuTestKey = "Menu test: FSR 4 row without FSR 4";
        // Upscaler values: AMD's product names
        internal const string UpscalerFsr4 = "FSR 4", UpscalerFsr31 = "FSR 3.1";

        internal sealed class Rename
        {
            public string Section, OldKey, NewKey, OldDefault;
            public bool OldKeyIsPrefix;            // the old key is matched by its start (it had a longer name)
            public bool OldFormatOnly;             // only in a file from before the rename (the old key is also a new key name)
            public Func<string, string> Map;       // old value text -> new value text, null = drop it; null Map = unchanged
        }

        private const string Main = FsrSettings.MainSection, Adv = FsrSettings.AdvancedSection;

        internal static readonly Rename[] Renames =
        {
            // 1.0-1.2 (and 1.3 development builds before the rename)
            new Rename { Section = Main, OldKey = "Upscaler", NewKey = UpscalerKey, OldDefault = "FSR4", Map = MapUpscaler, OldFormatOnly = true },
            new Rename { Section = Main, OldKey = "Sharpness", NewKey = SharpnessKey, OldDefault = "0.5", OldFormatOnly = true },
            new Rename { Section = Main, OldKey = "Native AA", NewKey = FullResolutionKey, OldDefault = "false", OldFormatOnly = true },
            new Rename { Section = Adv, OldKey = "Menu test: relabel", OldKeyIsPrefix = true, NewKey = MenuTestKey, OldDefault = "false" },
            // interim names of 1.3 development builds (their defaults are the new ones)
            new Rename { Section = Main, OldKey = "Upscaler version", NewKey = UpscalerKey, OldDefault = "Fsr4WithFallback", Map = MapUpscaler },
            new Rename { Section = Main, OldKey = "Sharpening strength", NewKey = SharpnessKey, OldDefault = "0.2" },
            new Rename { Section = Main, OldKey = "Full-resolution anti-aliasing", NewKey = FullResolutionKey, OldDefault = "false" },
            new Rename { Section = Adv, OldKey = "Infinite depth range", NewKey = InfiniteDepthKey, OldDefault = "false" },
            new Rename { Section = Adv, OldKey = "Transparency mask", NewKey = AutoReactiveKey, OldDefault = "true" },
        };

        /// Our own leftovers of 1.0-1.2 outside the generic rule (other sections), and two of "1. FSR 4" / "3. Advanced" counted here.
        internal static readonly string[][] Removed =
        {
            new[] { Main, "FSR library set" },
            new[] { FsrSettings.InternalSection, "LibrarySetNote" },
            new[] { Adv, "Check GPU support when the settings screen opens" },
            new[] { Redstone.Sections.Internal, "Settings copied from toast.mods.cfg" },
        };

        private static string MapUpscaler(string v)
        {
            switch ((v ?? "").Trim())
            {
                case "FSR4": case "Fsr4WithFallback": case UpscalerFsr4: return UpscalerFsr4;
                case "FSR3_1": case "Fsr31Only": case UpscalerFsr31: return UpscalerFsr31;
                default: return null;   // not a value of the old setting: the new default
            }
        }

        /// The old value text equals the old default (numbers compared as numbers, true / false without case).
        internal static bool IsOldDefault(string value, string oldDefault)
        {
            string v = (value ?? "").Trim();
            if (string.Equals(v, oldDefault, StringComparison.OrdinalIgnoreCase)) return true;
            float a, b;
            return float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out a)
                && float.TryParse(oldDefault, NumberStyles.Float, CultureInfo.InvariantCulture, out b) && Math.Abs(a - b) < 1e-6f;
        }

        /// A file written before the rename: ConfigVersion below 1.3.
        internal static bool OldFormat(IDictionary<ConfigDefinition, string> orphans)
        {
            string v;
            if (orphans.TryGetValue(new ConfigDefinition(FsrSettings.InternalSection, "ConfigVersion"), out v))
            {
                string[] p = (v ?? "").Trim().Split('.');
                int major, minor;
                if (p.Length >= 2 && int.TryParse(p[0], out major) && int.TryParse(p[1], out minor) && (major < 1 || (major == 1 && minor < 3))) return true;
            }
            return false;
        }

        /// ConfigFile.OrphanedEntries (a private getter in BepInEx 5.4.23), or null when this BepInEx has none.
        internal static IDictionary<ConfigDefinition, string> Orphans(ConfigFile cfg)
        {
            PropertyInfo p = typeof(ConfigFile).GetProperty("OrphanedEntries", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return p == null ? null : p.GetValue(cfg, null) as IDictionary<ConfigDefinition, string>;
        }

        /// After every bind: drops the entries of the given sections that no bind adopted. Returns how many. Never throws.
        internal static int DropUnbound(ConfigFile cfg, params string[] sections)
        {
            try
            {
                IDictionary<ConfigDefinition, string> orphans = Orphans(cfg);
                if (orphans == null) return 0;
                var drop = new List<ConfigDefinition>();
                foreach (ConfigDefinition d in orphans.Keys)
                    if (Array.IndexOf(sections, d.Section) >= 0 && !cfg.ContainsKey(d)) drop.Add(d);
                foreach (ConfigDefinition d in drop) orphans.Remove(d);
                return drop.Count;
            }
            catch (Exception) { return 0; }
        }

        /// Renames and removes on the orphan table. Returns the Info line, or null when nothing changed. Never throws.
        internal static string Run(ConfigFile cfg, out string warning)
        {
            warning = null;
            try
            {
                IDictionary<ConfigDefinition, string> orphans = Orphans(cfg);
                if (orphans == null)
                {
                    warning = "this BepInEx has no ConfigFile.OrphanedEntries: settings from before 1.3 are not renamed (their defaults are used)";
                    return null;
                }
                int kept, removed;
                Apply(orphans, cfg, out kept, out removed);
                if (kept + removed == 0) return null;
                cfg.Save();
                return "settings updated for 1.3: " + kept + " value(s) kept under new names, " + removed + " unused entr" + (removed == 1 ? "y" : "ies") + " removed";
            }
            catch (Exception e)
            {
                warning = "renaming settings from before 1.3 failed (" + e.GetType().Name + ": " + e.Message + "); their defaults are used";
                return null;
            }
        }

        /// The rename on an orphan table (pure: no file access). kept = values moved to (or kept under) a new key; removed = entries
        /// dropped.
        internal static void Apply(IDictionary<ConfigDefinition, string> orphans, ConfigFile bound, out int kept, out int removed)
        {
            kept = removed = 0;
            bool oldFormat = OldFormat(orphans);
            var keys = new List<ConfigDefinition>(orphans.Keys);
            foreach (Rename r in Renames)
            {
                if (r.OldFormatOnly && !oldFormat) continue;
                var newDef = new ConfigDefinition(r.Section, r.NewKey);
                foreach (ConfigDefinition d in keys)
                {
                    if (d.Section != r.Section || !orphans.ContainsKey(d)) continue;
                    bool match = r.OldKeyIsPrefix ? d.Key.StartsWith(r.OldKey, StringComparison.Ordinal) && d.Key != r.NewKey : d.Key == r.OldKey;
                    if (!match) continue;
                    string old = orphans[d];
                    orphans.Remove(d);
                    bool sameKey = d.Equals(newDef);
                    bool newThere = !sameKey && (orphans.ContainsKey(newDef) || (bound != null && bound.ContainsKey(newDef)));
                    string mapped = r.Map != null ? r.Map(old) : (old ?? "").Trim();
                    if (!newThere && mapped != null && !IsOldDefault(old, r.OldDefault)) { orphans[newDef] = mapped; kept++; }
                    else removed++;
                }
            }
            foreach (string[] k in Removed)
                if (orphans.Remove(new ConfigDefinition(k[0], k[1]))) removed++;
        }
    }
}
