// Two rows in the game's Settings > Graphics, directly under RT's "Lighting" / "Ray tracing" rows (RT/RtMenu.cs):
//   "Frame generation"  Off / On. The same BepInEx entry as F12 "FSR: 4. Frame Generation > Enable frame generation" (FgConfig.Enabled):
//                       the row writes it, and follows it live when F12 changes it. Frame generation must be loaded while the game starts
//                       (RedstoneFG.Preloader hooks the swap chain before Unity creates it), so:
//                         loaded at this game start (FgModule.Active)  -> entries "Off" / "On", a pick applies at once;
//                         not loaded (off at start, failed, files...)  -> entries "Off" / "On (after restart)", picking On shows the
//                                                                         game's notification "restart the game to turn it on".
//   "Anti-Lag 2"        Off / On, the F12 entry "FSR: 5. Anti-Lag 2 > AMD Anti-Lag 2" (Al2Config.Enabled), live.
// Not added at all: not an AMD graphics card, headless (batch mode), frame generation settings not bound (FSR part idle / not started).
// Greyed out with the reason (only while Off: switching off is never blocked): AMD FSR 4 not running, the frame generation files are not
// installed, the Graphics tab's AMD FSR 4 mode is Off; Anti-Lag 2: its DLL did not start this session.
// Same session rules as Menu.cs / RtMenu.cs: a pick applies at once; Save keeps it; leaving with "discard"
// (SettingsScreenController.ApplyOldSettings while TempSettings differ from the saved ones) rolls both back to the values when the screen
// was opened; the rows never touch the game's own settings (Save, "settings changed" and "Default settings" are the game's alone).
// Patched (Harmony id "spt.redstone.fsr", Plugin.Guid; member checks in check/FSR/Program.cs):
//   EFT.UI.Settings.GraphicsSettingsTab.Show(GraphicsSettingsGroup, bool)      postfix, Priority.Last (after the FSR 4 and RT rows exist)
//   EFT.UI.Settings.SettingsScreen.Show(SettingsScreenController)              prefix  (new settings session)
//   EFT.UI.Settings.SettingsScreen+SettingsScreenController.ApplyOldSettings() prefix  (discard -> roll back)
using System;
using System.IO;
using BepInEx.Configuration;
using EFT.Communications;
using EFT.Settings.Graphics;
using EFT.UI.Settings;
using HarmonyLib;
using Redstone.FG;
using UnityEngine;

namespace Redstone.Fsr
{
    /// The rows' decisions, free of Unity and of the game (tested offline by test/FgMenuTest.cs).
    internal static class FgMenuRules
    {
        internal const int AmdVendor = 0x1002;
        internal const string FgLabel = "Frame generation", Al2Label = "Anti-Lag 2";
        internal static readonly string[] LiveNames = { "Off", "On" };
        internal static readonly string[] RestartNames = { "Off", "On (after restart)" };

        /// live = frame generation was loaded at this game start and runs (a pick applies at once).
        internal static string[] Names(bool live) => live ? LiveNames : RestartNames;
        internal static int Index(bool on) => on ? 1 : 0;

        /// Whether the rows are added at all.
        internal static bool Shown(bool fgBound, int vendor, bool batchMode) => fgBound && vendor == AmdVendor && !batchMode;

        internal const string NeedsFsr = "Frame generation needs AMD FSR 4: ";
        internal const string NotInstalled = "Frame generation is not installed: missing ";
        internal const string ChooseMode = "Choose an AMD FSR 4 mode first (Off has no frames to generate from)";

        /// Why the Frame generation row cannot be switched on now (null = it can). While it is On it is never blocked (Off always works).
        internal static string FgBlock(bool on, string fsrWhy, string missing, bool fsrModeOff)
        {
            if (on) return null;
            if (fsrWhy != null) return NeedsFsr + fsrWhy;
            if (missing != null) return NotInstalled + missing;
            if (fsrModeOff) return ChooseMode;
            return null;
        }

        /// Why the Anti-Lag 2 row cannot be switched on now (null = it can).
        internal static string Al2Block(bool on, bool ready, string status) =>
            on || ready ? null : "Anti-Lag 2 is not available this session: " + (string.IsNullOrEmpty(status) ? "see BepInEx/LogOutput.log" : status);

        /// A pick on a row: writes the shared F12 entry. Returns true when the value changed. restart = Frame generation was switched on
        /// while it was not loaded at this game start (it takes effect at the next game start).
        internal static bool Pick(ConfigEntry<bool> entry, int index, bool live, out bool restart)
        {
            restart = false;
            if (entry == null || index < 0 || index > 1) return false;
            bool want = index == 1;
            if (entry.Value == want) return false;
            entry.Value = want;
            restart = want && !live;
            return true;
        }

        internal const string RestartNotice = "Frame generation: restart the game to turn it on (it has to start with the game). " +
                                              "After that it switches on and off at once.";

        internal static string FgTooltip(bool live, bool on, string status)
        {
            string s = "AMD FSR Frame Generation (RX 9000): about twice the frames on screen, on top of AMD FSR 4 upscaling. " +
                       (live ? "Loaded at this game start: On / Off apply at once (after Off, a game restart gives the smoothest frame pacing)."
                             : on ? "Takes effect at the NEXT GAME START: restart the game." : "Turning it on needs a game restart (it has to start with the game).") +
                       " Same switch as F12 > SPT-Redstone > 3. Frame generation and Anti-Lag.";
            return string.IsNullOrEmpty(status) ? s : s + " Now: " + status + ".";
        }

        internal static string Al2Tooltip(string status)
        {
            string s = "AMD Anti-Lag 2 (Radeon): the CPU does not run ahead of the graphics card, so the picture is closer to your latest input. " +
                       "Helps most when the graphics card is the limit; with or without frame generation. Applies at once. Same switch as F12 > SPT-Redstone > 3. Frame generation and Anti-Lag.";
            return string.IsNullOrEmpty(status) ? s : s + " Now: " + status + ".";
        }

        /// Discard: the value to write back, or null when nothing changes.
        internal static bool? Rollback(bool discard, bool snap, bool now) => discard && snap != now ? snap : (bool?)null;
    }

    internal static class FgMenu
    {
        private static bool _installed, _snapshot, _snapFg, _snapAl2;
        private static string _missing;

        // ------------------------------------------------------------------ install (FSR Plugin.AwakeFsr, after the FG and Anti-Lag 2 modules; never throws)
        internal static void Install()
        {
            try
            {
                if (_installed) return;
                int vendor = 0;
                try { vendor = SystemInfo.graphicsDeviceVendorID; } catch (Exception) { }
                if (!FgMenuRules.Shown(FgConfig.Enabled != null, vendor, Application.isBatchMode))
                {
                    Plugin.Log.LogInfo("[menu] Frame generation row not added (" + (FgConfig.Enabled == null ? "settings not bound" : Application.isBatchMode ? "headless"
                                       : "not an AMD graphics card, vendor 0x" + vendor.ToString("X4")) + ")");
                    return;
                }
                _missing = FgModule.Active ? null : MissingFiles();
                var h = new Harmony(Plugin.Guid);
                var post = new HarmonyMethod(AccessTools.Method(typeof(FgMenu), nameof(ShowPostfix))) { priority = Priority.Last };
                if (!Patch(h, AccessTools.Method(typeof(GraphicsSettingsTab), "Show", new[] { typeof(GraphicsSettingsGroup), typeof(bool) }), null, post,
                           "menu: Frame generation / Anti-Lag 2 rows")) return;
                Patch(h, AccessTools.Method(typeof(SettingsScreen), "Show", new[] { typeof(SettingsScreen.SettingsScreenController) }),
                      new HarmonyMethod(AccessTools.Method(typeof(FgMenu), nameof(SessionPrefix))), null, "menu: frame generation session");
                Patch(h, AccessTools.Method(typeof(SettingsScreen.SettingsScreenController), "ApplyOldSettings", Type.EmptyTypes),
                      new HarmonyMethod(AccessTools.Method(typeof(FgMenu), nameof(ApplyOldSettingsPrefix))), null, "menu: frame generation discard");
                _installed = true;
                Plugin.Log.LogInfo("[menu] Frame generation row ready (" + (FgModule.Active ? "loaded at game start: live" : "not loaded at game start: On needs a restart") +
                                   (_missing != null ? "; missing " + _missing : "") + ")");
            }
            catch (Exception e) { Plugin.Log.LogError("[menu] Frame generation row: install failed (nothing else is affected): " + e); }
        }

        private static bool Patch(Harmony h, System.Reflection.MethodBase target, HarmonyMethod prefix, HarmonyMethod postfix, string what)
        {
            try
            {
                if (target == null) { Plugin.Log.LogWarning("[patch] not installed (" + what + "): target not found in this game version"); return false; }
                h.Patch(target, prefix: prefix, postfix: postfix);
                Plugin.Log.LogInfo("[patch] " + target.DeclaringType?.FullName + "." + target.Name + " (" + what + ")");
                return true;
            }
            catch (Exception e) { Plugin.Log.LogError("[patch] failed (" + what + "): " + e); return false; }
        }

        /// The files the preloader needs, as text, or null when both are there.
        private static string MissingFiles()
        {
            try
            {
                string dll = Path.Combine(Path.Combine(Redstone.Plugin.PluginDir, "fg"), "RedstoneFG.dll");
                string patchers = BepInEx.Paths.PatcherPluginPath;
                bool pre = Directory.Exists(patchers) && Directory.GetFiles(patchers, "RedstoneFG.Preloader.dll", SearchOption.AllDirectories).Length > 0;
                if (!pre) return "BepInEx/patchers/RedstoneFG.Preloader.dll";
                if (!File.Exists(dll)) return "BepInEx/plugins/SPT-Redstone/fg/RedstoneFG.dll";
                return null;
            }
            catch (Exception e) { Plugin.Log.LogWarning("[menu] frame generation files not checked: " + e.Message); return null; }
        }

        /// Why FSR 4 cannot carry frame generation now, or null.
        private static string FsrWhy()
        {
            if (!Availability.Fsr4MayRun) return Availability.Reason ?? "it is not running this session";
            if (FsrFrame.ProviderKnown && !FsrFrame.ProviderIsFsr4) return "this graphics card runs AMD FSR 3.1 instead";
            return null;
        }

        private static bool Al2On => Al2Config.Enabled != null && Al2Config.Enabled.Value;

        // ------------------------------------------------------------------ settings session
        internal static void SessionPrefix() { _snapshot = false; }

        internal static void ApplyOldSettingsPrefix(SettingsScreen.SettingsScreenController __instance)
        {
            try
            {
                if (!_snapshot || __instance.TempSettings == null || __instance.OriginalSettings == null) return;
                bool discard = !__instance.TempSettings.HasSameSettings(__instance.OriginalSettings);
                _snapshot = false;
                bool? fg = FgMenuRules.Rollback(discard, _snapFg, FgConfig.Enabled.Value);
                bool? al2 = Al2Config.Enabled != null ? FgMenuRules.Rollback(discard, _snapAl2, Al2Config.Enabled.Value) : null;
                if (fg.HasValue) FgConfig.Enabled.Value = fg.Value;
                if (al2.HasValue) Al2Config.Enabled.Value = al2.Value;
                if (fg.HasValue || al2.HasValue)
                    Plugin.Log.LogInfo("[menu] settings discarded: Frame generation " + (FgConfig.Enabled.Value ? "On" : "Off") +
                                       (Al2Config.Enabled != null ? ", Anti-Lag 2 " + (Al2On ? "On" : "Off") : "") + " (as when the screen was opened)");
            }
            catch (Exception e) { Plugin.Log.LogWarning("[menu] frame generation discard rollback failed: " + e.Message); }
        }

        // ------------------------------------------------------------------ rows
        internal static void ShowPostfix(GraphicsSettingsTab __instance, GraphicsSettingsGroup graphicsSettings)
        {
            // the rows above, created in this Show call (RtMenu / Menu postfixes run first: this postfix is Priority.Last); taken once
            SettingDropDown rt = ToastRT.RtMenu.LastRow, fsr = Menu.LastRow;
            ToastRT.RtMenu.LastRow = null;
            Menu.LastRow = null;
            try
            {
                if (!_snapshot)
                {
                    _snapshot = true;
                    _snapFg = FgConfig.Enabled.Value;
                    _snapAl2 = Al2On;
                }
                new Rows().Build(__instance, graphicsSettings, rt != null ? rt : fsr, rt != null ? "Ray tracing" : fsr != null ? "the FSR rows" : null);
            }
            catch (Exception e) { Plugin.Log.LogError("[menu] Frame generation row failed (the rest of the Graphics tab is the game's): " + e); }
        }

        private static void Notify(string text)
        {
            try { NotificationManager.DisplayWarningNotification(text, ENotificationDurationType.Long); }
            catch (Exception) { Redstone.Notices.Once("fg.menu.restart", text); }
        }

        private sealed class Rows
        {
            private SettingDropDown _fg, _al2;
            private GraphicsSettingsGroup _temp;
            private string[] _fgNames;

            internal void Build(GraphicsSettingsTab tab, GraphicsSettingsGroup temp, SettingDropDown anchor, string under)
            {
                _temp = temp;
                Transform parent = anchor != null && anchor.transform.parent != null ? anchor.transform.parent : tab._otherSettingsContainer;
                _fg = tab.CreateControl(tab._dropDownPrefab, parent);
                if (anchor != null) _fg.transform.SetSiblingIndex(anchor.transform.GetSiblingIndex() + 1);
                _fg.Text.LocalizationKey = FgMenuRules.FgLabel;   // unknown keys are shown as-is
                _fg.GetOrCreateTooltip().SetMessageText(() => FgMenuRules.FgTooltip(FgModule.Active, FgConfig.Enabled.Value, FgConfig.Status != null ? FgConfig.Status.Value : null));
                Menu.AddTo(_fg, _fg.DropDown.OnValueChanged.Subscribe(PickFg));

                if (Al2Config.Enabled != null)
                {
                    _al2 = tab.CreateControl(tab._dropDownPrefab, parent);
                    _al2.transform.SetSiblingIndex(_fg.transform.GetSiblingIndex() + 1);
                    _al2.Text.LocalizationKey = FgMenuRules.Al2Label;
                    _al2.GetOrCreateTooltip().SetMessageText(() => FgMenuRules.Al2Tooltip(Al2Config.Status != null ? Al2Config.Status.Value : null));
                    _al2.DropDown.Show(FgMenuRules.LiveNames);
                    Menu.AddTo(_al2, _al2.DropDown.OnValueChanged.Subscribe(PickAl2));
                }

                // two-way: F12 (or anything else) changing the shared entries, FSR 4 on/off, FG status, the tab's FSR mode -> refresh
                EventHandler onSetting = (_, __) => Refresh();
                FgConfig.Enabled.SettingChanged += onSetting;
                if (FgConfig.Status != null) FgConfig.Status.SettingChanged += onSetting;
                if (Al2Config.Enabled != null) Al2Config.Enabled.SettingChanged += onSetting;
                if (Al2Config.Status != null) Al2Config.Status.SettingChanged += onSetting;
                FsrSettings.Enabled.SettingChanged += onSetting;
                Menu.AddTo(_fg, () =>
                {
                    FgConfig.Enabled.SettingChanged -= onSetting;
                    if (FgConfig.Status != null) FgConfig.Status.SettingChanged -= onSetting;
                    if (Al2Config.Enabled != null) Al2Config.Enabled.SettingChanged -= onSetting;
                    if (Al2Config.Status != null) Al2Config.Status.SettingChanged -= onSetting;
                    FsrSettings.Enabled.SettingChanged -= onSetting;
                });
                Menu.AddTo(_fg, temp.FSR3Mode.Subscribe(_ => Refresh()));
                Refresh();
                Plugin.Log.LogInfo("[menu] Frame generation row added" + (under != null ? " under " + under : " at the end of the list") +
                                   ": '" + (FgConfig.Enabled.Value ? FgMenuRules.Names(FgModule.Active)[1] : "Off") + "'" + (_al2 != null ? ", Anti-Lag 2 '" + (Al2On ? "On" : "Off") + "'" : "") +
                                   (FgModule.Active ? "" : " (frame generation not loaded at game start: On needs a restart)"));
            }

            private void Refresh()
            {
                if (_fg == null) return;
                try
                {
                    bool on = FgConfig.Enabled.Value;
                    string[] names = FgMenuRules.Names(FgModule.Active);
                    if (!ReferenceEquals(names, _fgNames)) { _fgNames = names; _fg.DropDown.Show(names); }
                    _fg.DropDown.UpdateValue(FgMenuRules.Index(on), false);
                    string block = FgMenuRules.FgBlock(on, FsrWhy(), _missing, _temp != null && _temp.FSR3Mode.Value == EFSR3Mode.Off);
                    _fg.Blocker.SetBlock(block != null, block);
                    if (_al2 != null)
                    {
                        _al2.DropDown.UpdateValue(FgMenuRules.Index(Al2On), false);
                        string b2 = FgMenuRules.Al2Block(Al2On, Al2Module.Ready, Al2Config.Status != null ? Al2Config.Status.Value : null);
                        _al2.Blocker.SetBlock(b2 != null, b2);
                    }
                }
                catch (Exception e) { Plugin.Log.LogWarning("[menu] Frame generation row not refreshed: " + e.Message); }
            }

            private void PickFg(int idx)
            {
                bool live = FgModule.Active;
                if (!FgMenuRules.Pick(FgConfig.Enabled, idx, live, out bool restart)) return;
                Plugin.Log.LogInfo("[menu] Frame generation: " + (FgConfig.Enabled.Value ? "On" : "Off") +
                                   (restart ? " - takes effect at the next game start (not loaded at this start)" : live ? " (applies now)" : ""));
                if (restart) Notify(FgMenuRules.RestartNotice);
            }

            private void PickAl2(int idx)
            {
                if (!FgMenuRules.Pick(Al2Config.Enabled, idx, true, out _)) return;
                Plugin.Log.LogInfo("[menu] Anti-Lag 2: " + (Al2On ? "On" : "Off") + " (applies now)");
            }
        }
    }
}
