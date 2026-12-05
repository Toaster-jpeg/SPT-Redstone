// Ray tracing quality presets: "RT: 1. Ray tracing" > "Quality preset" = Low / Medium / High / Max / Custom.
//   - A pick writes that preset's values once; they stay ordinary settings. Changing one of them (F12, a remote tool, the cfg
//     file) makes the preset Custom; the preset's own writes are not counted (_writing). Custom writes nothing.
//   - Start-up: no "Quality preset" saved yet -> the preset whose values all match is shown; values nobody chose (every row at
//     its legacy default: a new config, or a config from before the presets existed) -> the card's baseline is applied (Medium on
//     12 and 16 GB, Low on 8 GB, see below); anything else ->
//     Custom (nothing written). A saved Low..Max that no longer matches -> Custom, except a saved "Medium" over untouched
//     legacy defaults -> Medium applied (kept at Medium on every card: the player had Medium saved; never moved up or down).
//   - A pick during a raid writes the live settings at once and parks the ones that re-create the denoiser contexts
//     (Checkerboard GI: a Ray Regeneration context created during a raid can land in shared memory and cost tens of ms per
//     frame); they are written when the raid's world is gone (Tick). The scene settings (terrain step, min object size,
//     simpler models above N triangles, foliage LOD) only take effect at the next map read anyway: they are written at once
//     and shown as "(scene: next raid)" until then.
// Rows of other setting groups (lamps, foliage, characters) are looked up by section + key when the presets bind (RtConfig.Bind
// binds those groups first); a key that is not bound is left out of the table and logged once.
// Never set by a preset: Enable, Paused, Gi, Sun, strengths / scales / looks, Sun apply mode, biases, Rr* (AMD defaults), debug.
// The looks are the player's taste, not a cost: "RT: 10. Camera and light" > Lighting look,
// Camera stage, Camera colour, Weather, the exposure fixes, the albedo / GI-sky rows and the three reflection rows of
// "RT: 9. Reflections" cost nothing (the camera stage saves 0.09-0.18 ms) and are the same at every preset, so a pick never
// writes them and a change of one never makes the preset Custom. Every preset was measured with them at their defaults
// (Realistic, Neutral, Follow weather, on). The 1.5 look rows WITH a cost are preset rows: "Sun and surface detail"
// (0.09-0.19 ms, Off at Low) and "Specular anti-aliasing" (about 0.1 ms, off at Low).
// FSR rows ("FSR 4 in scopes", "Character motion from ray tracing") are added by the FSR module when it binds (AddLate); the
// FSR module starts after this Bind, and without it they are not in the table.
// Reflection quality and the denoiser resolution follow the preset by themselves ("Follow preset"), so they are not rows.
// Updates: a row added later is Fresh (a saved preset gets its value while the row still holds its default); the second GI
// bounce stays on from Medium up.
// Also bound here: the scene LOD1 threshold, the scene budget, AO strength with the game's SSAO, and the retired opt-in for cards
// with less video memory (1.5.3: bound, never read). (Visible / advanced flags are set in Redstone.F12Menu.)
// Per-card baseline (1.5.3, owner decision; replaces GPU2's single "under 16 GB -> Low" rule): the preset values are the same on
// every card; the card's video memory picks the preset a NEW settings file starts at (Redstone.GpuGate.VramBaseline): 11,000 MB
// and more = Medium (12 and 16 GB cards; a 12 GB card reports about 12,270 MB), 0 = not reported = Medium, less = Low (8 GB, about 8,180 MB). A saved file is never changed: a saved preset (also a saved Medium at untouched
// old defaults) stays what it is on every card. A settings file without a saved "Quality preset" whose rows are all at their
// legacy defaults counts as new (only files from before the presets, 1.2 and older, look like that). Nothing is blocked: on a
// card under 16 GB, when the settings are above its baseline (8 GB: Medium / High / Max, or Custom with a row above Low's value;
// 12 GB: High / Max, or Custom with a row above Medium's value: AboveBaseRow) a warning says so at once and at every raid start
// (WarnSmallCard); a 16 GB card is never warned. Why Low on 8 GB: ray tracing adds about 1 GB of video memory on top of the game at Medium (Customs, 2293x960: scene
// about 320-440 MB, Ray Regeneration about 290-370 MB, frame textures about 180-320 MB; scope view about 180 MB more); Low keeps
// the scene smaller (simpler models above 10,000 triangles, objects under 1 m left out, scene budget 500 MB) and scopes at sun
// shadows only. The raid-start free-memory check (RtScene.Budget.cs) is the safety net.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BepInEx.Configuration;

namespace ToastRT
{
    internal enum RtPreset { Low = 0, Medium = 1, High = 2, Max = 3, Custom = 4 }

    internal static class RtPresets
    {
        internal const string PresetKey = "Quality preset";
        // PRESET_COSTS (ray-tracing GPU per frame, RX 9070 XT, 2293x960 render size, 1.5.0; see the comment in Bind)
        internal const string PresetText =
            "Ray-tracing detail and its cost per frame on an RX 9070 XT (FSR 4 Quality, 3440x1440): Low 4-5 ms, Medium " +
            "6-7.5 ms, High 9-11 ms, Max 12-15 ms. Custom = you changed a detail setting. Never changes the looks. Same as " +
            "the Graphics menu's Lighting row. Default: Medium on 12 and 16 GB cards, Low on 8 GB (higher at your own risk on 8 and 12 GB).";
        internal static ConfigEntry<RtPreset> Preset;
        internal static ConfigEntry<int> Lod1Above, SceneBudgetMB;
        internal static ConfigEntry<float> AoStrengthHbao;
        internal static ConfigEntry<bool> AllowUnder12GB;

        /// <summary>Raised after every change of the preset (a pick, a switch to Custom by an edit, start-up, a parked write).</summary>
        internal static event Action Changed;

        internal static RtPreset Current => Preset != null ? Preset.Value : RtPreset.Custom;

        /// <summary>Test seam: is a raid's game world up (picks park the context knobs). Default asks the game.</summary>
        internal static Func<int> RaidWorld = GameRaidWorld;
        /// <summary>What the start-up decided (log line; read by the offline test).</summary>
        internal static string StartNote = "";

        internal sealed class Row
        {
            public ConfigEntryBase Entry;
            public object[] V;          // Low, Medium, High, Max (entry type)
            public bool Ctx;            // re-creates the denoiser contexts: parked in a raid
            public bool Scene;          // read at the next map read
            public object Legacy;       // the legacy default (before the presets existed) where the default changed, else the entry's default
            public bool Fresh;          // a setting added after the presets shipped (see OnlyFreshDiffer)
            public object For(RtPreset p) => (int)p >= 0 && (int)p < 4 ? V[(int)p] : null;
        }

        internal static readonly List<Row> Rows = new List<Row>();
        internal static readonly List<string> Missing = new List<string>();   // table rows whose key is not bound in this build
        private static readonly Dictionary<ConfigEntryBase, Row> ByEntry = new Dictionary<ConfigEntryBase, Row>();
        private static readonly Dictionary<ConfigEntryBase, object> Parked = new Dictionary<ConfigEntryBase, object>();
        private static ConfigFile _cfg;
        private static bool _writing;
        private static int _parkWorld;
        private static string _sceneKey = "";   // the scene knobs the current raid's scene was read with ("" = no scene read yet)

        private static int _order;
        private static ConfigDescription D(string text, AcceptableValueBase range = null, bool advanced = false) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = _order--, IsAdvanced = advanced ? true : (bool?)null });

        // ------------------------------------------------------------------ bind (called last by RtConfig.Bind)
        internal static void Bind(ConfigFile c)
        {
            if (_cfg != null) _cfg.SettingChanged -= OnChanged;   // a second Bind (offline tests)
            _cfg = c;
            _writing = false;
            Preset = null;
            Parked.Clear();
            bool saved = SavedInFile(c);   // before the Bind: Bind saves the file when SaveOnConfigSet is on

            _order = 999;
            // Cost on an RX 9070 XT at 2293x960 (FSR 4 Quality at 3440x1440), ray-tracing GPU per frame, 1.5.0 (Woods
            // speed path in the DLL, no key): Medium MEASURED 5.7-7.0 ms on sunny Customs and 6.3-7.2 ms in the densest
            // Woods stand (a Woods raid 6.3 ms median), at the default sun shadow strength 1 up to 7.5.
            // Main parts in dense Woods at Medium (measured): second bounce 1.55 ms, foliage in rays 0.95, sun at GI
            // hits 0.73 (2.47 before the speed path), sun shadows 1.04 (0.5-0.7 saved at "Sun shadow strength" 0).
            // Low / High / Max are INFERRED from those parts (no per-preset raid on 1.5 yet): Low = Medium
            // - second bounce (0.7 Customs, 1.55 Woods) - leaves (0.6 / 0.95) - shafts, glow, light shadows, real shapes, sun
            // detail, spec AA (about 0.5 together) = about 4-5 ms; High = Medium + full-rate GI (checkerboard off: GI trace x2,
            // +1.3-2.6) + 1 AO ray + leaves at LOD 0 (+0.6 Woods) + lamps / shadows / shafts (+0.5) = about 9-11 ms; Max = High
            // + a second GI ray and AO ray, longer rays, 128 lamps = about 12-15 ms. A pick during a raid parks the checkerboard
            // and scene rows until the next raid.
            Preset = c.Bind(RtConfig.S1, PresetKey, NewFileDefault(), D(   // the card's baseline (1.5.3): F12 "reset" goes back to it
                PresetText));
            // Used while the FPS camera's SSAO (HBAO) is on. HBAO is an image effect that multiplies the whole lit picture after our
            // composite, and our AO is applied after the game-match bound, so at 1 both darken corners in full. Default 0.5, measured
            // on Customs captures (2026-11-30, SSAO on, 2 spots x 8 frames, covered pixels = ambient share >= 50 %): our AO
            // takes covered regions to x0.92-0.94 of the bounded ambient at 1 and x0.96-0.97 at 0.5; the share of pixels darkened by
            // more than 25 % (below the look band on top of the bound's 0.92 floor) falls from 3.8-6.6 % to 0.4-1.2 %. Half of the
            // ray-traced contact shading stays. The scope camera has no HBAO and uses "AO strength" (RtScopeCamera).
            AoStrengthHbao = c.Bind(RtConfig.S1, "AO strength with game SSAO", 0.5f, D(
                "Corner shading strength used while the game's own SSAO (Settings > Graphics) is on: both darken corners, so you may " +
                "want less here (0 = leave corners to the game's SSAO). No cost.", new AcceptableValueRange<float>(0f, 1f)));
            AllowUnder12GB = c.Bind(RtConfig.S1, "Allow on cards under 12 GB", false, D(
                // retired in 1.5.3 (video memory is no longer a gate): still bound so an older settings file keeps its line; never read;
                // hidden in F12 (Redstone.F12Menu.Hidden)
                "No longer used: since 1.5.3 every AMD Radeon RX 9000 card runs ray tracing; 12 GB cards start at Medium, 8 GB cards at Low."));
            AoHbaoDefaultMove(c);
            DefaultsOn14(c);   // before the preset start-up below: "Tracers as light" is a preset row
            Defaults152(c);    // before DefaultsOff151: it reads whether the 1.5.1 switch had run in a 1.5.1 build
            DefaultsOff151(c);

            _order = 870;
            // objects whose finest model has more than N triangles use their next simpler model (structures over 20 m keep the finest);
            // 20000 saves about 150 MB on Streets of Tarkov
            Lod1Above = c.Bind(RtConfig.S2, "Scene: simpler models above N triangles", 20000, D(
                "Very detailed objects use a simpler model in ray tracing (0 = always the full model). Lower = less video memory, " +
                "slightly coarser shadows of detailed props. Set by the Quality preset. Applies from the next raid.",
                new AcceptableValueRange<int>(0, 1000000)));
            SceneBudgetMB = c.Bind(RtConfig.S2, "Scene: memory budget (MB)", 650, D(
                "Video memory planned for the ray-traced world. A map that needs more still gets ray tracing, with a notice. " +
                "Set by the Quality preset. Applies from the next raid.",
                new AcceptableValueRange<int>(100, 4000)));

            try { Build(); }
            catch (Exception e)
            {
                Rows.Clear(); ByEntry.Clear();
                Log("[preset] presets not available this session (the settings stay as saved): " + e.Message);
                SetOverlay();
                return;
            }

            bool save = c.SaveOnConfigSet;
            c.SaveOnConfigSet = false;
            try
            {
                RtPreset start = Preset.Value;
                if (!saved)
                {
                    RtPreset found = Detect();
                    if (found == RtPreset.Medium && NewFileDefault() != RtPreset.Medium && Untouched()) { RtPreset d = NewFileDefault(); int n = Write(d, false); SetPreset(d); StartNote = "default settings: " + d + " applied (" + n + " value(s) set)" + CardNote(); }
                    else if (found != RtPreset.Custom) { SetPreset(found); StartNote = "first start of the presets: the current values are exactly " + found + " (nothing changed)"; }
                    else if (Untouched()) { RtPreset d = NewFileDefault(); int n = Write(d, false); SetPreset(d); StartNote = "default settings: " + d + " applied (" + n + " value(s) set)" + CardNote(); }
                    else { SetPreset(RtPreset.Custom); StartNote = "first start of the presets: the current values match no preset: Custom (nothing changed)"; }
                }
                else if (start != RtPreset.Custom && !Matches(start))
                {
                    if (start == RtPreset.Medium && Untouched()) { int n = Write(RtPreset.Medium, false); StartNote = "saved Medium over untouched defaults: Medium applied (" + n + " value(s) set)"; }
                    else if (OnlyFreshDiffer(start)) { int n = Write(start, false); StartNote = "saved preset " + start + ": " + n + " new setting(s) set to its value"; }
                    else { SetPreset(RtPreset.Custom); StartNote = "saved preset " + start + " no longer matches the settings (changed while the game was off): Custom (nothing changed)"; }
                }
                else StartNote = "preset " + start;
            }
            finally { c.SaveOnConfigSet = save; }
            try { c.Save(); } catch (Exception) { }
            c.SettingChanged += OnChanged;
            SetOverlay();
            Log("[preset] " + StartNote + "; " + Rows.Count + " settings in the table" + (Missing.Count > 0 ? ", not in this build: " + string.Join(", ", Missing.ToArray()) : ""));
            RaiseChanged();
        }

        /// <summary>Marker key (internal, written by the mod) of the one-time move of "AO strength with game SSAO" from the old
        /// default 1.0 to 0.5.</summary>
        internal const string AoHbaoMovedKey = "AO with game SSAO: default 0.5 applied (automatic)";

        /// <summary>Once per settings file: a saved "AO strength with game SSAO" of exactly 1.0 (the 1.2 default) becomes the
        /// measured default 0.5; any other value is the player's own and stays. The marker records that this ran, so a player who
        /// sets 1.0 afterwards keeps it.</summary>
        private static void AoHbaoDefaultMove(ConfigFile c)
        {
            try
            {
                ConfigEntry<bool> done = c.Bind(RtConfig.S5, AoHbaoMovedKey, false, D(
                    "Written by the mod: the corner shading strength used with the game's SSAO was moved once from the old default 1.0 to the new default 0.5. Do not change."));
                if (done.Value) return;
                if (AoStrengthHbao.Value == 1.0f)
                {
                    AoStrengthHbao.Value = 0.5f;
                    Log("[preset] 'AO strength with game SSAO' was at the old default 1.0: set to the new default 0.5 (once)");
                }
                done.Value = true;
            }
            catch (Exception e) { Log("[preset] AO default move skipped: " + e.Message); }
        }

        /// <summary>Marker key (internal, written by the mod) of the one-time switch of the 1.4 optional RT settings to their new
        /// default "on" (1.4.0).</summary>
        internal const string DefaultsOn14Key = "1.4 settings: new defaults applied (automatic)";

        /// <summary>Once per settings file (1.4.0): each
        /// 1.4 RT setting that the 1.4 test builds shipped off (or 0) and that still holds that old default gets its new default (on / 1).
        /// A value the player changed stays. "Tracers as light" is a preset row: under a saved Low it stays off (Low's value). The
        /// marker records that this ran, so turning one off afterwards sticks. A new file has the new defaults already.</summary>
        private static void DefaultsOn14(ConfigFile c)
        {
            try
            {
                ConfigEntry<bool> done = c.Bind(RtConfig.S5, DefaultsOn14Key, false, D(
                    "Written by the mod: the 1.4 ray-tracing settings that test builds had off were switched on once. Do not change."));
                if (done.Value) return;
                var moved = new List<string>();
                bool save = c.SaveOnConfigSet;
                c.SaveOnConfigSet = false;
                try
                {
                    // the entry and its old (test build) default
                    var list = new List<KeyValuePair<ConfigEntryBase, object>>
                    {
                        new KeyValuePair<ConfigEntryBase, object>(RtClouds.Enabled, false),                 // RT: 3. Sun > Cloud shadows in ray tracing
                        new KeyValuePair<ConfigEntryBase, object>(RtCamera.SnowSeesRt, false),              // RT: 3. Sun > Winter snow sees ray-traced sun shadows
                        new KeyValuePair<ConfigEntryBase, object>(RtAmbient.RemoveLeftover, false),         // RT: 1. Ray tracing > Remove leftover game sky ambient
                        new KeyValuePair<ConfigEntryBase, object>(RtSpec.DiffuseFactor, 0f),                // RT: 1. Ray tracing > Game diffuse factor at hits
                        new KeyValuePair<ConfigEntryBase, object>(RtSpec.Gloss, false),                     // RT: 9. Reflections > Material gloss from the game
                        new KeyValuePair<ConfigEntryBase, object>(RtLampsConfig.AreaReplace, false),        // RT: 6. Lamps > Area lights: replace the panel shadow maps
                    };
                    if (Preset == null || Preset.Value != RtPreset.Low)
                        list.Add(new KeyValuePair<ConfigEntryBase, object>(RtLampsConfig.Tracers, false));  // RT: 6. Lamps > Tracers as light (preset row)
                    foreach (KeyValuePair<ConfigEntryBase, object> kv in list)
                    {
                        ConfigEntryBase e = kv.Key;
                        if (e == null || !Equals(e.BoxedValue, kv.Value) || Equals(e.DefaultValue, kv.Value)) continue;
                        e.BoxedValue = e.DefaultValue;
                        moved.Add(e.Definition.Key);
                    }
                    done.Value = true;
                }
                finally { c.SaveOnConfigSet = save; }
                try { c.Save(); } catch (Exception) { }
                if (moved.Count > 0)
                    Log("[preset] 1.4 settings at their old default (off) switched to the new default (once): " + string.Join(", ", moved.ToArray()));
            }
            catch (Exception e) { Log("[preset] 1.4 default switch skipped: " + e.Message); }
        }

        /// <summary>Marker key (internal, written by the mod) of the one-time switch of "Sun detail: real sun shading" to its new
        /// default off (1.5.1).</summary>
        internal const string DefaultsOff151Key = "1.5.1 settings: new defaults applied (automatic)";

        /// <summary>Once per settings file (1.5.1): "Sun detail: real sun shading" still at the 1.5.0 default (on) gets the new
        /// default (off; it darkens sunlit foliage and ground). A file where the player had turned it off keeps off. The marker
        /// records that this ran, so turning it on afterwards sticks. A new file has the new default already.
        /// Since 1.5.2 the default is on again, so this only writes its marker (the move needs a default of off).</summary>
        private static void DefaultsOff151(ConfigFile c)
        {
            try
            {
                ConfigEntry<bool> done = Marker151(c);
                if (done.Value) return;
                bool save = c.SaveOnConfigSet;
                c.SaveOnConfigSet = false;
                bool moved = false;
                try
                {
                    ConfigEntry<bool> e = RtSunPbr.Linear;   // the entry and its old (1.5.0) default true
                    if (e != null && e.Value && !(bool)e.DefaultValue) { e.Value = false; moved = true; }
                    done.Value = true;
                }
                finally { c.SaveOnConfigSet = save; }
                try { c.Save(); } catch (Exception) { }
                if (moved)
                    Log("[preset] 'Sun detail: real sun shading' was at the 1.5.0 default (on): set to the new default (off) (once)");
            }
            catch (Exception e) { Log("[preset] 1.5.1 default switch skipped: " + e.Message); }
        }

        private static ConfigEntry<bool> Marker151(ConfigFile c) => c.Bind(RtConfig.S5, DefaultsOff151Key, false, D(
            "Written by the mod: \"Sun detail: real sun shading\" was switched to its new default (off) once. Do not change."));

        /// <summary>Marker key (internal, written by the mod) of the one-time 1.5.2 default switch: "Ray-traced shadow edges" off,
        /// "Sun detail: real sun shading" back on where the 1.5.1 switch had turned it off.</summary>
        internal const string Defaults152Key = "1.5.2 settings: new defaults applied (automatic)";

        /// <summary>Once per settings file (1.5.2):
        /// - "Ray-traced shadow edges" saved on (the 1.5.0 / 1.5.1 default) gets the new default off (bright halos and strips where the
        ///   game's shadow comes from trees, bushes or glass; tree shadow flicker).
        /// - "Sun detail: real sun shading" is fixed and on by default again: a file where the 1.5.1 switch ran (its marker is set)
        ///   and the value is still off gets on. A 1.5.0 file (no 1.5.1 marker) keeps its value: off there is the player's choice.
        /// The marker records that this ran, so the player's later choice sticks. A new file has the new defaults already.</summary>
        private static void Defaults152(ConfigFile c)
        {
            try
            {
                ConfigEntry<bool> done = c.Bind(RtConfig.S5, Defaults152Key, false, D(
                    "Written by the mod: \"Ray-traced shadow edges\" was switched off and \"Sun detail: real sun shading\" back on once. Do not change."));
                if (done.Value) return;
                bool save = c.SaveOnConfigSet;
                c.SaveOnConfigSet = false;
                var moved = new List<string>();
                try
                {
                    ConfigEntry<bool> edges = RtSunLook.EdgesLead;   // old default true, new default false
                    if (edges != null && edges.Value && !(bool)edges.DefaultValue) { edges.Value = false; moved.Add("'Ray-traced shadow edges' off"); }
                    ConfigEntry<bool> lin = RtSunPbr.Linear;         // 1.5.1 default false, new default true
                    bool switched151 = Marker151(c).Value;   // read before DefaultsOff151 writes it for 1.5.0 / new files
                    if (lin != null && !lin.Value && (bool)lin.DefaultValue && switched151) { lin.Value = true; moved.Add("'Sun detail: real sun shading' on"); }
                    done.Value = true;
                }
                finally { c.SaveOnConfigSet = save; }
                try { c.Save(); } catch (Exception) { }
                if (moved.Count > 0)
                    Log("[preset] 1.5.2 default switch (once): " + string.Join(", ", moved.ToArray()));
            }
            catch (Exception e) { Log("[preset] 1.5.2 default switch skipped: " + e.Message); }
        }

        private static bool SavedInFile(ConfigFile c)
        {
            try
            {
                string path = c.ConfigFilePath;
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
                bool inSection = false;
                foreach (string raw in File.ReadAllLines(path))
                {
                    string l = raw.Trim();
                    if (l.StartsWith("[", StringComparison.Ordinal)) { inSection = l == "[" + RtConfig.S1 + "]"; continue; }
                    if (inSection && l.StartsWith(PresetKey, StringComparison.Ordinal) && l.Substring(PresetKey.Length).TrimStart().StartsWith("=", StringComparison.Ordinal)) return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        // ------------------------------------------------------------------ the table
        private static void Build()
        {
            Rows.Clear(); ByEntry.Clear(); Missing.Clear();
            string s6 = Redstone.Sections.Rt + "6. Lamps", s7 = Redstone.Sections.Rt + "7. Foliage", s8 = Redstone.Sections.Rt + "8. Characters and doors";
            //                                                   Low      Medium   High     Max
            Add(RtConfig.Checkerboard,                           true,    true,    false,   false,   ctx: true, legacy: false);   // halves the GI trace cost; legacy = the old default (a saved Medium at old defaults gets it)
            Add(RtConfig.GiRays,                                 1,       1,       1,       2);
            Add(RtConfig.AoRays,                                 0,       0,       1,       2);
            // GI bounces; fresh: a preset saved before this row existed gets the preset's value, not Custom
            Add(RtConfig.GiBounces,                              1,       2,       2,       2,       fresh: true);   // 2 costs about 0.7 ms more than 1; 3 showed no visible gain over 2
            Add(RtConfig.GiMaxDistance,                          150f,    300f,    300f,    500f);
            Add(RtConfig.GiMaxRay,                               100f,    200f,    200f,    300f);
            Add(RtConfig.SunMaxRay,                              300f,    500f,    500f,    1000f);
            Add(RtConfig.SunAtHit,                               true,    true,    true,    true);
            // 9. Reflections: specular occlusion costs nothing measurable, so it is on at every preset; fresh: a preset
            // saved before this row existed gets the preset's value, not Custom
            Add(RtReflections.SpecOcc,                           true,    true,    true,    true,    fresh: true);
            // 6. Lamps, by key
            Key(s6, "Lamp bounce",                               true,    true,    true,    true);
            Key(s6, "Lamps per frame",                           16,      32,      64,      128);
            Key(s6, "Lamp samples per hit",                      1,       1,       1,       1);   // 2 gave no visible gain after the denoiser
            Key(s6, "Lamp range (m)",                            40f,     60f,     80f,     80f);
            // ray-traced light shadows. Exact tier: a hard row cap and a screen budget (about 0.15-0.35 ms per screen of coverage);
            // an earlier build had 2 at Medium (legacy: a saved Medium at 2 counts as untouched). Stochastic tier ("Shadows from
            // all lamps"): off at Low and Medium (Medium is already above its cost target), lamps at most, rays per pixel.
            Add(RtDirect.PerFrame,                               0,       4,       8,       16,      fresh: true, legacy: 2);
            Add(RtDirect.Budget,                                 0f,      1f,      2f,      4f,      fresh: true);
            Add(RtDirect.AllLamps,                               false,   false,   true,    true,    fresh: true);
            Add(RtDirect.ManyRows,                               16,      32,      32,      64,      fresh: true);
            Add(RtDirect.ManyRays,                               1,       1,       1,       2,       fresh: true);
            // flashes (muzzle flashes, grenades, mines) get their own screen budget: a short spike, never the steady cost; fires,
            // candles and flickering lamps without a game shadow use the steady budget's leftover from Medium up
            Add(RtDirect.FlashBudget,                            0f,      1f,      2f,      2f,      fresh: true);
            Add(RtDirect.Fires,                                  false,   true,    true,    true,    fresh: true);
            // glowing surfaces: the light they add (row cap and screen budget; 4 shadow points for large ones from a cap of 8) and their
            // glow in reflections; everything off at Low. fresh: a preset saved before these rows existed gets the preset's values
            Add(RtGlow.On,                                       false,   true,    true,    true,    fresh: true);
            Add(RtGlow.Budget,                                   0f,      1f,      1.5f,    2f,      fresh: true);
            Add(RtGlow.Cap,                                      0,       4,       8,       16,      fresh: true);
            Add(RtGlow.Refl,                                     false,   true,    true,    true,    fresh: true);
            // 1.4: tracers (up to 0.1 ms in a firefight, inside the lamp rows); on from Medium up since 1.4.0 (every new
            // setting on), off at Low (the cheapest preset). legacy false: a saved Medium / High from the 1.4 test builds (tracers off) counts as untouched
            Add(RtLampsConfig.Tracers,                           false,   true,    true,    true,    fresh: true, legacy: false);
            // area-light shadows (The Lab's ceiling panels): the values live in RtAreaShadows' preset table (one place to tune
            // after GPU cost measurements); fresh: a preset saved before these rows existed gets the preset's value, not Custom
            int[] ap = RtAreaShadows.PresetPanels, ae = RtAreaShadows.PresetExact; bool[] ac = RtAreaShadows.PresetCheckerboard;
            Add(RtAreaShadows.PerFrame,                          ap[0],   ap[1],   ap[2],   ap[3],   fresh: true);
            Add(RtAreaShadows.Exact,                             ae[0],   ae[1],   ae[2],   ae[3],   fresh: true);
            Add(RtAreaShadows.Checkerboard,                      ac[0],   ac[1],   ac[2],   ac[3],   fresh: true);
            // ray-traced light shafts: lamps at a time (estimated 0.1-0.25 ms at Medium, up to 0.9 ms at Max)
            Add(RtShafts.Lamps,                                  0,       4,       8,       16,      fresh: true);
            // sun shafts (estimated cost: Medium about 0.10-0.13 ms, High about 0.26-0.32 ms on real maps; Low off)
            Add(RtSunShafts.Quality,                             RtSunShaftQuality.Off, RtSunShaftQuality.Medium, RtSunShaftQuality.High, RtSunShaftQuality.High, fresh: true);
            // 7. Foliage, by key; Foliage LOD index: 0 LOD0, 1 LOD1, 2 leaves off far away
            // leaves cost about 0.6 ms on Customs and 1.4-2.1 ms on Woods at LOD0; LOD1 about halves that; setting 2 is not worth it
            Key(s7, "Foliage in rays",                           0,       1,       1,       1);
            Key(s7, "Foliage LOD",                               1,       1,       0,       0,       scene: true);
            // GI leaf range (Low has foliage off, so its value is unused); Max = the whole ray
            Key(s7, "GI leaf range (m)",                         20f,     20f,     40f,     0f);
            // 8. Characters and doors, by key
            Key(s8, "Characters",                                0,       1,       2,       2);
            Key(s8, "Character range (m)",                       30f,     30f,     60f,     80f);
            Key(s8, "Moving doors",                              true,    true,    true,    true);
            // skinned characters (real shapes); fresh: a preset saved before these rows existed gets the preset's values
            Add(RtDynamicConfig.RealOthers,                      false,   true,    true,    true,    fresh: true);
            Add(RtDynamicConfig.RealCount,                       0,       4,       8,       12,      fresh: true);
            Add(RtDynamicConfig.RealRange,                       15f,     15f,     25f,     40f,     fresh: true);
            Add(RtDynamicConfig.RealOwnWeapon,                   false,   true,    true,    true,    fresh: true);
            Add(RtDynamicConfig.RealOwnBody,                     false,   true,    true,    true,    fresh: true);
            // scene budget (all take effect at the next raid). Max = the legacy rules.
            Add(RtConfig.TerrainStep,                            4f,      4f,      4f,      2f,      scene: true, legacy: 2f);
            Add(RtConfig.MinObjectSize,                          1f,      0.25f,   0.25f,   0.25f,   scene: true);
            Add(Lod1Above,                                       10000,   20000,   50000,   0,       scene: true, legacy: 20000);
            Add(SceneBudgetMB,                                   500,     650,     800,     1000,    scene: true);
            // ray tracing in scopes (view 1): Low = sun shadows only (its GI rows are unused there). Not parked in a raid: a change
            // re-creates only the scope view at once (one short pause of the scope), never on the first aim. Fresh: a
            // preset saved before these rows existed gets the preset's values, not Custom.
            Add(RtScope.Mode,                                    RtScopeMode.SunShadows, RtScopeMode.Full, RtScopeMode.Full, RtScopeMode.Full, fresh: true);
            Add(RtScope.GiScale,                                 0.25f,   0.25f,   0.375f,  0.5f,    fresh: true);
            Add(RtScope.Bounces,                                 1,       1,       2,       2,       fresh: true);
            // 1.4 features (default on since 1.4.0): cloud shadows (0-0.07 ms) and material gloss (<= 0.05 ms) are part of
            // every preset; area lights replace the game's panel shadow maps only for the panels picked above (Low has none, so it
            // is inert there and stays on). Tracers are above (off at Low). fresh: a preset saved before these rows existed keeps
            // its name and gets their values.
            Add(RtClouds.Enabled,                                true,    true,    true,    true,    fresh: true);
            Add(RtSpec.Gloss,                                    true,    true,    true,    true,    fresh: true);
            Add(RtLampsConfig.AreaReplace,                       true,    true,    true,    true,    fresh: true);
            // 1.5 look rows with a cost (look costs above +0.3 ms at Medium go to High / Max; these fit): sun and
            // surface detail 0.09-0.19 ms (measured, real afternoon sun; Woods 0.19, Half = Full in cost), Half from
            // Medium up, Off at Low (the cheapest preset); specular anti-aliasing about 0.1 ms, off at Low.
            Add(RtSunPbr.Level,                                  RtSunDetail.Off, RtSunDetail.Half, RtSunDetail.Half, RtSunDetail.Half, fresh: true);
            Add(RtFixup.SpecAa,                                  false,   true,    true,    true,    fresh: true);
        }

        /// <summary>The FSR module's preset rows (FsrSettings.Bind, after its own 1.4 default switch): "FSR 4 in scopes" (0.7 ms
        /// while aiming + 90 MB) and "Character motion from ray tracing" (up to 0.25 ms with characters on screen; needs the real
        /// character shapes, which Low has off): off at Low, on from Medium up. The FSR module binds after the presets started, so
        /// each row gets the start-up rule on its own: a saved preset whose value differs while the row still holds its default
        /// gets the preset's value (an update); a value the player chose makes the preset Custom (nothing written). Idempotent;
        /// no-op before Bind, with another config file, or when the presets are not available this session.</summary>
        internal static void AddLate(ConfigEntryBase e, object low, object med, object high, object max)
        {
            try
            {
                if (e == null || Preset == null || _cfg == null || Rows.Count == 0 || e.ConfigFile != _cfg || ByEntry.ContainsKey(e)) return;
                Add(e, low, med, high, max, fresh: true);
                Row r = ByEntry[e];
                RtPreset cur = Preset.Value;
                object want = r.For(cur);
                if (want == null || Equals(e.BoxedValue, want)) return;
                if (Equals(e.BoxedValue, e.DefaultValue))
                {
                    bool was = _writing;
                    _writing = true;
                    try { e.BoxedValue = want; }
                    finally { _writing = was; }
                    Log("[preset] " + cur + ": '" + e.Definition.Key + "' (new in the preset) set to " + e.GetSerializedValue());
                }
                else
                {
                    SetPreset(RtPreset.Custom);
                    Log("[preset] '" + e.Definition.Key + "' is " + e.GetSerializedValue() + " (" + cur + " has " + want + "): Quality preset = Custom (nothing changed).");
                    RaiseChanged();
                }
            }
            catch (Exception x) { Log("[preset] " + (e != null ? e.Definition.Key : "?") + " not added to the presets: " + x.Message); }
        }

        /// <summary>A preset row (the menu's discard snapshot also takes these when they live outside the RT sections).</summary>
        internal static bool IsRow(ConfigEntryBase e) => e != null && ByEntry.ContainsKey(e);

        private static void Add(ConfigEntryBase e, object low, object med, object high, object max, bool ctx = false, bool scene = false, object legacy = null, bool fresh = false)
        {
            if (e == null) throw new InvalidOperationException("an RT setting of the preset table is not bound (RtConfig.Bind must run first)");
            var v = new[] { low, med, high, max };
            foreach (object x in v)
            {
                if (x.GetType() != e.SettingType) throw new InvalidOperationException("preset value " + x + " for '" + e.Definition.Key + "' is a " + x.GetType().Name + ", the setting a " + e.SettingType.Name);
                if (e.Description?.AcceptableValues != null && !e.Description.AcceptableValues.IsValid(x))
                    throw new InvalidOperationException("preset value " + x + " for '" + e.Definition.Key + "' is outside its acceptable values");
            }
            var r = new Row { Entry = e, V = v, Ctx = ctx, Scene = scene, Legacy = legacy ?? e.DefaultValue, Fresh = fresh };
            Rows.Add(r);
            ByEntry[e] = r;
        }

        /// A row for a setting of another group, found by section + key. Not bound or of another type: left out and logged.
        private static void Key(string section, string key, object low, object med, object high, object max, bool scene = false)
        {
            ConfigEntryBase e = null;
            try { var d = new ConfigDefinition(section, key); if (_cfg.ContainsKey(d)) e = _cfg[d]; } catch (Exception) { }
            if (e == null) { Missing.Add(key); return; }
            var v = new object[4];
            object[] src = { low, med, high, max };
            for (int i = 0; i < 4; i++)
            {
                v[i] = Convert(src[i], e.SettingType);
                if (v[i] == null || (e.Description?.AcceptableValues != null && !e.Description.AcceptableValues.IsValid(v[i])))
                {
                    Missing.Add(key + " (value " + src[i] + " does not fit its " + e.SettingType.Name + ")");
                    return;
                }
            }
            var r = new Row { Entry = e, V = v, Scene = scene, Legacy = e.DefaultValue };
            Rows.Add(r);
            ByEntry[e] = r;
        }

        /// bool / int / float / enum (by index) from the table's value; null = cannot.
        internal static object Convert(object v, Type t)
        {
            try
            {
                if (t == v.GetType()) return v;
                if (t.IsEnum)
                {
                    Array vals = Enum.GetValues(t);
                    int i = System.Convert.ToInt32(v, CultureInfo.InvariantCulture);
                    return i >= 0 && i < vals.Length ? vals.GetValue(i) : null;
                }
                if (t == typeof(int)) return System.Convert.ToInt32(v, CultureInfo.InvariantCulture);
                if (t == typeof(float)) return System.Convert.ToSingle(v, CultureInfo.InvariantCulture);
                if (t == typeof(bool) && v is bool) return v;
            }
            catch (Exception) { }
            return null;
        }

        // ------------------------------------------------------------------ logic
        private static object Now(Row r) => Parked.TryGetValue(r.Entry, out object p) ? p : r.Entry.BoxedValue;

        internal static bool Matches(RtPreset p)
        {
            if (p == RtPreset.Custom || Rows.Count == 0) return false;
            foreach (Row r in Rows) if (!Equals(Now(r), r.For(p))) return false;
            return true;
        }

        internal static RtPreset Detect()
        {
            foreach (RtPreset p in new[] { RtPreset.Low, RtPreset.Medium, RtPreset.High, RtPreset.Max }) if (Matches(p)) return p;
            return RtPreset.Custom;
        }

        /// The saved preset differs only in settings added after it was saved (Fresh rows still at their default):
        /// an update, not a choice - the preset's values are written for them instead of switching to Custom. (A Fresh row set
        /// by hand to its default while a preset differing there is saved, then the game restarted, also lands here.)
        internal static bool OnlyFreshDiffer(RtPreset p)
        {
            if (p == RtPreset.Custom || Rows.Count == 0) return false;
            bool any = false;
            foreach (Row r in Rows)
            {
                if (Equals(Now(r), r.For(p))) continue;
                if (!r.Fresh || !Equals(r.Entry.BoxedValue, r.Entry.DefaultValue)) return false;
                any = true;
            }
            return any;
        }

        /// Every row at its legacy default: nobody chose these values.
        internal static bool Untouched()
        {
            foreach (Row r in Rows) if (!Equals(r.Entry.BoxedValue, r.Legacy) && !Equals(r.Entry.BoxedValue, r.Entry.DefaultValue)) return false;
            return true;
        }

        /// Picks a preset (menu, F12, remote tool). Custom writes nothing. No-op before Bind.
        internal static void Select(RtPreset p)
        {
            if (Preset == null || !Enum.IsDefined(typeof(RtPreset), p)) return;
            if (Preset.Value == p && p != RtPreset.Custom && !Matches(p)) { Apply(p); return; }   // same name, values drifted: write again
            Preset.Value = p;   // -> OnChanged: writes, saves, Changed
        }

        /// Writes the preset's values that differ; in a raid the context rows are parked. Returns how many were written. Caller saves.
        private static int Write(RtPreset p, bool inRaid)
        {
            int n = 0;
            bool was = _writing;
            _writing = true;
            try
            {
                foreach (Row r in Rows)
                {
                    object v = r.For(p);
                    if (v == null) continue;
                    if (r.Ctx && inRaid)
                    {
                        if (Equals(r.Entry.BoxedValue, v)) { Parked.Remove(r.Entry); continue; }
                        Parked[r.Entry] = v;
                        continue;
                    }
                    Parked.Remove(r.Entry);
                    if (Equals(r.Entry.BoxedValue, v)) continue;
                    r.Entry.BoxedValue = v;
                    n++;
                }
            }
            finally { _writing = was; }
            if (Parked.Count > 0) _parkWorld = SafeWorld();
            return n;
        }

        private static void Apply(RtPreset p)
        {
            bool inRaid = SafeWorld() != 0;
            bool save = _cfg.SaveOnConfigSet;
            _cfg.SaveOnConfigSet = false;
            int n;
            try { n = Write(p, inRaid); }
            finally { _cfg.SaveOnConfigSet = save; }
            try { _cfg.Save(); } catch (Exception) { }
            SetOverlay();
            Log("[preset] " + p + " applied: " + n + " setting(s) changed" + (Parked.Count > 0 ? ", " + ParkedText() + " at the next raid (in a raid it would re-create the denoiser)" : "")
                + (SceneDiffers() ? "; scene settings take effect at the next raid" : "") + ".");
            RaiseChanged();
        }

        private static string ParkedText()
        {
            var names = new List<string>();
            foreach (KeyValuePair<ConfigEntryBase, object> kv in Parked) names.Add(kv.Key.Definition.Key + " = " + kv.Value);
            return string.Join(", ", names.ToArray());
        }

        private static void SetPreset(RtPreset p)
        {
            bool was = _writing;
            _writing = true;
            try { Preset.Value = p; }
            finally { _writing = was; }
            SetOverlay();
        }

        private static void OnChanged(object sender, SettingChangedEventArgs e)
        {
            if (_writing || e?.ChangedSetting == null || Preset == null) return;
            try
            {
                if (e.ChangedSetting == Preset)
                {
                    RtPreset p = Preset.Value;
                    if (p == RtPreset.Custom) { Parked.Clear(); SetOverlay(); Log("[preset] Custom (nothing changed)."); RaiseChanged(); return; }
                    Apply(p);
                    return;
                }
                if (!ByEntry.TryGetValue(e.ChangedSetting, out Row r)) return;
                Parked.Remove(r.Entry);   // an edit by hand wins over a parked value
                RtPreset cur = Preset.Value;
                object want = r.For(cur);
                if (want == null || Equals(r.Entry.BoxedValue, want)) { SetOverlay(); return; }
                SetPreset(RtPreset.Custom);
                Log("[preset] '" + r.Entry.Definition.Key + "' changed to " + r.Entry.GetSerializedValue() + " (" + cur + " has " + want + "): Quality preset = Custom.");
                RaiseChanged();
            }
            catch (Exception x) { Log("[preset] " + x.Message); }
        }

        /// <summary>Every frame (RtModule.Update; also before the module is up): writes the parked context settings once no raid
        /// world is up any more (or another raid's world is loading). Cost while nothing is parked: one Count read.</summary>
        internal static void Tick()
        {
            if (Parked.Count == 0) return;
            try
            {
                int w = SafeWorld();
                if (w != 0 && w == _parkWorld) return;
                bool was = _writing;
                _writing = true;
                int n = 0;
                try { foreach (KeyValuePair<ConfigEntryBase, object> kv in Parked) if (!Equals(kv.Key.BoxedValue, kv.Value)) { kv.Key.BoxedValue = kv.Value; n++; } }
                finally { _writing = was; Parked.Clear(); }
                Log("[preset] the raid is over: " + n + " parked setting(s) written (" + Current + ")");
                SetOverlay();
                RaiseChanged();
            }
            catch (Exception x) { Parked.Clear(); Log("[preset] parked settings not written: " + x.Message); }
        }

        internal static bool HasParked => Parked.Count > 0;

        // ------------------------------------------------------------------ scene settings (RtScene.Budget.cs) and overlay
        internal static string SceneKey()
        {
            string k = (RtConfig.TerrainStep != null ? RtConfig.TerrainStep.Value.ToString("G4", CultureInfo.InvariantCulture) : "-") + "|"
                     + (RtConfig.MinObjectSize != null ? RtConfig.MinObjectSize.Value.ToString("G4", CultureInfo.InvariantCulture) : "-") + "|"
                     + (Lod1Above != null ? Lod1Above.Value.ToString(CultureInfo.InvariantCulture) : "-");
            foreach (Row r in Rows) if (r.Scene && r.Entry != RtConfig.TerrainStep && r.Entry != RtConfig.MinObjectSize && r.Entry != Lod1Above && r.Entry != SceneBudgetMB)
                    k += "|" + r.Entry.GetSerializedValue();
            return k;
        }

        /// <summary>Called by RtScene: a map read starts with the current scene settings. "" = raid over.</summary>
        internal static void SceneRead(string key) { _sceneKey = key ?? ""; SetOverlay(); }

        private static bool SceneDiffers() => _sceneKey.Length > 0 && _sceneKey != SceneKey();

        internal static string OverlayText()
        {
            string s = Current.ToString();   // the host overlay prints "preset " + this on its own line (Host/Overlay.cs)
            if (Parked.Count > 0) s += " (checkerboard: next raid)";
            else if (SceneDiffers()) s += " (scene: next raid)";
            return s;
        }

        private static void SetOverlay() { try { RtOverlayInfo.Preset = Preset != null ? OverlayText() : ""; } catch (Exception) { } }

        /// <summary>The AO strength sent this frame: "AO strength with game SSAO" while the game's HBAO runs.</summary>
        internal static float AoStrengthNow(bool hbaoOn)
        {
            ConfigEntry<float> e = hbaoOn && AoStrengthHbao != null ? AoStrengthHbao : RtConfig.AoStrength;
            float v = e != null ? e.Value : 1f;
            return v < 0f ? 0f : v > 1f ? 1f : v;
        }

        // Visible / advanced flags of the F12 menu are set in Redstone.F12Menu (src/Host/F12Menu.cs).

        // ------------------------------------------------------------------ helpers
        private static void RaiseChanged()
        {
            WarnSmallCard(false);
            try { Changed?.Invoke(); }
            catch (Exception x) { Log("[preset] a Changed handler failed: " + x.Message); }
        }

        // ------------------------------------------------------------------ cards under 16 GB (1.5.3)
        /// <summary>Test seam: the card's dedicated video memory in MB (0 = unknown: Medium baseline, never warned). Default: the host's probe.</summary>
        internal static Func<int> CardMB = ReadCardMB;
        /// <summary>The last warning shown (offline tests); null = none yet.</summary>
        internal static string LastWarning;
        internal static int WarnCount;
        private static string _warnedState = "";

        private static int ReadCardMB()
        {
            try { Redstone.GpuInfo g = Redstone.Plugin.Gpu; if (g != null && g.VramMB > 0) return g.VramMB; } catch (Exception) { }
            try { return UnityEngine.SystemInfo.graphicsMemorySize; } catch (Exception) { return 0; }
        }

        private static int SafeCardMB() { try { return CardMB != null ? CardMB() : 0; } catch (Exception) { return 0; } }

        /// <summary>An RDNA 4 card under 16 GB (8 / 12 GB): its baseline for a new settings file, a warning above it.</summary>
        internal static bool SmallCard() => Redstone.GpuGate.LowVram(SafeCardMB());

        /// <summary>The card's baseline preset index (owner, 1.5.3): 1 = Medium (12 and 16 GB, or not reported), 0 = Low (8 GB).</summary>
        internal static int BaselineIndex() => Redstone.GpuGate.VramBaseline(SafeCardMB());

        /// <summary>The preset a new settings file starts with: Medium on 12 and 16 GB, Low on 8 GB.</summary>
        internal static RtPreset NewFileDefault() { int b = BaselineIndex(); return b >= 2 ? RtPreset.High : b == 1 ? RtPreset.Medium : RtPreset.Low; }

        private static string CardNote() => " (the graphics card has " + Redstone.GpuGate.Gb(SafeCardMB()) + " of video memory: " + NewFileDefault() + " is its default)";

        /// <summary>The first preset row whose value is above Low's (more detail, more video memory), or null = at Low or below.
        /// A saved Medium / High / Max always has one.</summary>
        internal static string AboveLowRow() => AboveBaseRow(0);

        /// <summary>The first preset row above the given preset index's value (0 Low, 1 Medium, 2 High), or null.</summary>
        internal static string AboveBaseRow(int baseIdx)
        {
            foreach (Row r in Rows) if (AboveBase(r, Now(r), baseIdx)) return r.Entry.Definition.Key;
            return null;
        }

        /// <summary>Is v above the row's Low value? The direction comes from the table itself: the first of Medium / High / Max that
        /// differs from Low (Terrain step 4 -> 2 and Min object size 1 -> 0.25 go down, Checkerboard GI on -> off goes down from 1 to
        /// 0, everything else goes up). 0 where Max is 0 and Low is not means "no limit" (simpler models above N triangles, GI leaf
        /// range) and counts as above. A row equal at every preset has no direction and never counts.</summary>
        internal static bool AboveLow(Row r, object v) => AboveBase(r, v, 0);

        /// <summary>Is v above the row's value at preset index baseIdx? Direction as in AboveLow (from the table, Low vs the others).</summary>
        internal static bool AboveBase(Row r, object v, int baseIdx)
        {
            object low = r.V[0], bas = r.V[Math.Max(0, Math.Min(3, baseIdx))];
            if (v == null || Equals(v, bas)) return false;
            double? bv = Num(bas);
            double? lv = Num(low), x = Num(v), mx = Num(r.V[3]);
            if (lv == null || x == null || bv == null) return false;
            if (x.Value == 0.0 && mx.HasValue && mx.Value == 0.0 && bv.Value != 0.0) return true;   // 0 = "no limit" (above any limit)
            for (int i = 1; i < 4; i++)
            {
                double? pv = Num(r.V[i]);
                if (pv == null || pv.Value == lv.Value) continue;
                return pv.Value > lv.Value ? x.Value > bv.Value : x.Value < bv.Value;
            }
            return false;
        }

        private static double? Num(object v)
        {
            try
            {
                if (v is bool b) return b ? 1.0 : 0.0;
                if (v is Enum) return System.Convert.ToInt32(v, CultureInfo.InvariantCulture);
                if (v is int || v is float || v is double) return System.Convert.ToDouble(v, CultureInfo.InvariantCulture);
            }
            catch (Exception) { }
            return null;
        }

        /// <summary>The warning on a card under 16 GB whose settings are above its baseline (8 GB: Low, 12 GB: Medium): at once when the preset changes to such a state
        /// (also at game start), and at every raid start (raidStart = true, from RtScene). Never blocks or changes anything. Never throws.</summary>
        internal static void WarnSmallCard(bool raidStart)
        {
            try
            {
                if (Preset == null || Rows.Count == 0 || !SmallCard()) { _warnedState = ""; return; }
                string row = AboveBaseRow(BaselineIndex());
                if (row == null) { _warnedState = ""; return; }
                string state = Current.ToString();
                if (!raidStart && state == _warnedState) return;   // the same preset again (a Custom edit, a parked write): already told
                _warnedState = state;
                int mb = SafeCardMB();
                LastWarning = RtNotices.SmallCardAbove(Redstone.GpuGate.CardName(Redstone.Plugin.Gpu), mb, NewFileDefault().ToString());
                WarnCount++;
                Log("[preset] " + Redstone.GpuGate.Gb(mb) + " card above " + NewFileDefault() + " (" + Current + ", first row above it: '" + row + "')" + (raidStart ? " at raid start" : "") + ": warned");
                Redstone.Notices.Once("rt.vram.abovelow." + WarnCount, LastWarning);
            }
            catch (Exception x) { Log("[preset] small-card warning skipped: " + x.Message); }
        }

        private static int SafeWorld() { try { return RaidWorld != null ? RaidWorld() : 0; } catch (Exception) { return 0; } }

        /// The raid's GameWorld instance id, 0 = none (menus, hideout, a destroyed world). Separate method: the game types are only
        /// touched when it runs (offline tests replace RaidWorld).
        private static int GameRaidWorld() => RtMenu.RaidWorldId();

        private static void Log(string line) { try { RtModule.Log(line); } catch (Exception) { } }
    }
}
