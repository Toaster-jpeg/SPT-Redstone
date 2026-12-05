// The ray tracing rows of the game's Settings > Graphics. With ray tracing enabled at game start, the module adds two rows
// directly under "Anisotropic filtering":
//   "Lighting"     Off / Low / Medium / High / Max (+ "Custom" while the preset is Custom). Off = RT paused (RT: 1. Ray tracing >
//                  Paused: the game's own lighting, everything kept loaded); a tier = un-pause + RtPresets.Select(tier). Custom can
//                  be picked only while Off (un-pause with the custom values). Greyed out with the reason while RT is not running.
//   "Ray tracing"  "On" / "Off (next game start)". Off writes Enable = false: RT is off at once (RtModule's Enable handler) and
//                  the next game start runs without it (then the game's own lighting).
// Session rules: a pick applies at once; SAVE keeps it; BACK without game-setting changes keeps it; leaving with "discard"
// (SettingsScreenController.ApplyOldSettings while TempSettings differ from the saved ones) rolls every RT setting back to the
// state when the screen was opened; "Default settings" rebuilds the rows in the same session.
// Own Harmony id; patched methods (checked by the member checks in check/RT/Program.cs):
//   EFT.UI.Settings.SettingsScreen.Show(SettingsScreenController)              prefix   (new settings session)
//   EFT.UI.Settings.GraphicsSettingsTab.Show(GraphicsSettingsGroup, bool)      postfix  (adds the two rows)
//   EFT.UI.Settings.SettingsScreen+SettingsScreenController.ApplyOldSettings() prefix   (discard -> roll back)
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using EFT.UI.Settings;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    /// The rows' decisions, free of Unity and game types (tested offline by test/RtPresetsTest.cs).
    internal static class RtMenuRules
    {
        internal static readonly RtPreset[] Tiers = { RtPreset.Low, RtPreset.Medium, RtPreset.High, RtPreset.Max };
        internal const int CustomIndex = 5;

        internal static string[] LightingNames(RtPreset current) =>
            current == RtPreset.Custom ? new[] { "Off", "Low", "Medium", "High", "Max", "Custom" } : new[] { "Off", "Low", "Medium", "High", "Max" };

        internal static int LightingIndex(bool paused, RtPreset current)
        {
            if (paused) return 0;
            if (current == RtPreset.Custom) return CustomIndex;
            int i = Array.IndexOf(Tiers, current);
            return i < 0 ? 0 : i + 1;
        }

        /// "Custom" can be picked only while Lighting is Off (it turns RT on with the custom values as they are).
        internal static bool LightingSelectable(int index, bool paused, RtPreset current) =>
            index >= 0 && (index < CustomIndex || (index == CustomIndex && current == RtPreset.Custom && paused));

        /// index -> (pause, tier); tier Custom = keep the values.
        internal static bool LightingPick(int index, out bool pause, out RtPreset tier)
        {
            pause = index == 0;
            tier = index >= 1 && index <= 4 ? Tiers[index - 1] : RtPreset.Custom;
            return index >= 0 && index <= CustomIndex;
        }

        internal static readonly string[] RtNames = { "On", "Off (next game start)" };
        internal static int RtIndex(bool enable) => enable ? 0 : 1;

        internal const string NotRunning = "Ray tracing is not running this session: ";
        internal const string RtOff = "Ray tracing is off: pick On in the row below (then it is on again at once)";

        /// Why the Lighting row is greyed out (null = it is not).
        internal static string LightingBlock(bool enable, bool up, string why)
        {
            if (!enable) return RtOff;
            if (!up) return NotRunning + (string.IsNullOrEmpty(why) ? "see the log" : why);
            return null;
        }

        /// The snapshot covers every RT setting except the module status and the automatic render size.
        internal static bool InSnapshot(string section, string key) =>
            section.StartsWith(Redstone.Sections.Rt, StringComparison.Ordinal) && section != Redstone.Sections.Rt + "0. Module" && key != "Last render size (automatic)"
            && key != RtPresets.AoHbaoMovedKey && key != RtPresets.DefaultsOn14Key && key != RtPresets.DefaultsOff151Key
            && key != RtPresets.Defaults152Key;
    }

    internal static class RtMenu
    {
        internal const string HarmonyId = "toast.rt.menu";
        internal static bool Installed { get; private set; }
        internal static SettingDropDown LastRow;   // the "Ray tracing" row of the latest Show; FSR/FgMenu.cs puts Frame generation under it (and clears it)

        private static bool _snapshot, _touched;
        private static readonly List<KeyValuePair<ConfigEntryBase, object>> _snap = new List<KeyValuePair<ConfigEntryBase, object>>();

        // ------------------------------------------------------------------ install (RtModule.StartRt; never throws)
        internal static void Install(MonoBehaviour host)
        {
            try
            {
                if (Installed) return;
                if (RtConfig.Enable == null || RtConfig.Paused == null) { RtModule.Log("[menu] Lighting / Ray tracing rows not added: settings not bound"); return; }
                var h = new Harmony(HarmonyId);
                bool rows = Patch(h, AccessTools.Method(typeof(GraphicsSettingsTab), "Show", new[] { typeof(EFT.Settings.Graphics.GraphicsSettingsGroup), typeof(bool) }),
                                  null, nameof(ShowPostfix), "Lighting / Ray tracing rows");
                if (!rows) return;
                Patch(h, AccessTools.Method(typeof(SettingsScreen), "Show", new[] { typeof(SettingsScreen.SettingsScreenController) }),
                      nameof(SessionPrefix), null, "new settings session");
                Patch(h, AccessTools.Method(typeof(SettingsScreen.SettingsScreenController), "ApplyOldSettings", Type.EmptyTypes),
                      nameof(ApplyOldSettingsPrefix), null, "roll the RT rows back on discard");
                host.gameObject.AddComponent<RtMenuTick>();
                Installed = true;
            }
            catch (Exception e) { RtModule.Log("[menu] Lighting / Ray tracing rows: install failed (nothing else is affected): " + e); }
        }

        private static bool Patch(Harmony h, System.Reflection.MethodBase target, string prefix, string postfix, string what)
        {
            try
            {
                if (target == null) { RtModule.Log("[menu] [patch] not installed (" + what + "): target not found in this game version"); return false; }
                h.Patch(target, prefix: prefix != null ? new HarmonyMethod(AccessTools.Method(typeof(RtMenu), prefix)) : null,
                        postfix: postfix != null ? new HarmonyMethod(AccessTools.Method(typeof(RtMenu), postfix)) : null);
                RtModule.Log("[menu] [patch] " + target.DeclaringType?.FullName + "." + target.Name + " (" + what + ")");
                return true;
            }
            catch (Exception e) { RtModule.Log("[menu] [patch] failed (" + what + "): " + e); return false; }
        }

        /// The raid's GameWorld instance id, 0 = none (menus, hideout, a destroyed world).
        internal static int RaidWorldId()
        {
            try
            {
                if (!Singleton<GameWorld>.Instantiated) return 0;
                GameWorld w = Singleton<GameWorld>.Instance;
                if (w == null || w is HideoutGameWorld) return 0;
                return w.GetInstanceID();
            }
            catch (Exception) { return 0; }
        }

        private static string WhyNotUp()
        {
            string s = RtHost.StatusText;
            if (string.IsNullOrEmpty(s)) s = RtFrame.WhyNot;
            return s;
        }

        // ------------------------------------------------------------------ picks
        private static void PickLighting(int idx)
        {
            if (!RtMenuRules.LightingPick(idx, out bool pause, out RtPreset tier)) return;
            bool paused = RtConfig.Paused.Value;
            RtPreset cur = RtPresets.Current;
            if (pause)
            {
                if (paused) return;
                _touched = true;
                RtConfig.Paused.Value = true;
                RtModule.Log("[menu] Lighting: Off (RT paused: the game's own lighting)");
                return;
            }
            if (!RtMenuRules.LightingSelectable(idx, paused, cur)) return;
            if (!paused && tier == cur && (tier == RtPreset.Custom || RtPresets.Matches(tier))) return;
            _touched = true;
            if (tier != RtPreset.Custom) RtPresets.Select(tier);
            if (paused) RtConfig.Paused.Value = false;
            RtModule.Log("[menu] Lighting: " + tier + (paused ? " (RT on again)" : "") + (RtPresets.HasParked ? " - checkerboard at the next raid" : ""));
        }

        private static void PickRt(int idx)
        {
            bool want = idx == 0;
            if (RtConfig.Enable.Value == want) return;
            _touched = true;
            RtConfig.Enable.Value = want;
            RtModule.Log("[menu] Ray tracing: " + (want ? "on again" : "off (off now and from the next game start)"));
        }

        // ------------------------------------------------------------------ settings session
        internal static void SessionPrefix() { _snapshot = false; }

        private static void TakeSnapshot()
        {
            _snapshot = true;
            _touched = false;
            _snap.Clear();
            ConfigFile cfg = RtConfig.Enable.ConfigFile;
            foreach (ConfigDefinition d in new List<ConfigDefinition>(cfg.Keys))
            {
                ConfigEntryBase e = cfg[d];
                if (!RtMenuRules.InSnapshot(d.Section, d.Key) && !RtPresets.IsRow(e)) continue;   // + the FSR preset rows (a Lighting pick writes them)
                if (e != null) _snap.Add(new KeyValuePair<ConfigEntryBase, object>(e, e.BoxedValue));
            }
        }

        internal static void ApplyOldSettingsPrefix(SettingsScreen.SettingsScreenController __instance)
        {
            try
            {
                if (!_snapshot || __instance.TempSettings == null || __instance.OriginalSettings == null) return;
                bool discard = !__instance.TempSettings.HasSameSettings(__instance.OriginalSettings);
                bool touched = _touched;
                _snapshot = false;
                _touched = false;
                if (!discard || !touched) return;
                int restored = 0;
                // the preset entry first (its pick writes the table), then every value as it was
                foreach (KeyValuePair<ConfigEntryBase, object> kv in _snap)
                    if (ReferenceEquals(kv.Key, RtPresets.Preset) && !Equals(kv.Key.BoxedValue, kv.Value)) { kv.Key.BoxedValue = kv.Value; restored++; }
                foreach (KeyValuePair<ConfigEntryBase, object> kv in _snap)
                {
                    if (ReferenceEquals(kv.Key, RtPresets.Preset) || Equals(kv.Key.BoxedValue, kv.Value)) continue;
                    kv.Key.BoxedValue = kv.Value;
                    restored++;
                }
                if (restored > 0)
                    RtModule.Log("[menu] settings discarded: Lighting / Ray tracing rolled back (" + restored + " RT setting(s); Lighting "
                                 + (RtConfig.Paused.Value ? "Off" : RtPresets.Current.ToString()) + ", Ray tracing " + (RtConfig.Enable.Value ? "On" : "Off") + ")");
            }
            catch (Exception e) { RtModule.Log("[menu] RT discard rollback failed: " + e.Message); }
        }

        // ------------------------------------------------------------------ rows
        internal static void ShowPostfix(GraphicsSettingsTab __instance)
        {
            try
            {
                if (!_snapshot) TakeSnapshot();
                new Rows().Build(__instance);
            }
            catch (Exception e) { RtModule.Log("[menu] Lighting / Ray tracing rows failed (the rest of the Graphics tab is the game's): " + e); }
        }

        private sealed class Rows
        {
            private SettingDropDown _light, _rt;
            private string[] _lightNames;

            internal void Build(GraphicsSettingsTab tab)
            {
                Transform container = tab._otherSettingsContainer;
                Transform anchor = null;
                if (tab._anisotropicFiltering != null)
                {
                    Transform t = tab._anisotropicFiltering.transform;
                    while (t != null && t.parent != container) t = t.parent;
                    anchor = t;
                    if (anchor == null && tab._anisotropicFiltering.transform.parent != null && tab._anisotropicFiltering.transform.parent.parent != null)
                    {
                        anchor = tab._anisotropicFiltering.transform.parent;
                        container = anchor.parent;
                    }
                }
                _light = tab.CreateControl(tab._dropDownPrefab, container);
                _rt = tab.CreateControl(tab._dropDownPrefab, container);
                if (anchor != null)
                {
                    _light.transform.SetSiblingIndex(anchor.GetSiblingIndex() + 1);
                    _rt.transform.SetSiblingIndex(_light.transform.GetSiblingIndex() + 1);
                }
                else RtModule.Log("[menu] 'Anisotropic filtering' row not found: Lighting / Ray tracing are at the end of the list");
                LastRow = _rt;
                _light.Text.LocalizationKey = "Lighting";
                _light.GetOrCreateTooltip().SetMessageText(
                    "Ray-traced lighting: bounce light, soft corner shading and sun shadows traced on the graphics card. " +
                    "Off = the game's own lighting (everything stays loaded, back at once). Low to Max = cheaper to finer, about 3.5 to 6 ms " +
                    "per frame on an RX 9070 XT; Custom = detail settings changed in F12 > SPT-Redstone. Applies at once; a few parts of a change " +
                    "picked in a raid apply from the next raid.", true);
                _rt.Text.LocalizationKey = "Ray tracing";
                _rt.GetOrCreateTooltip().SetMessageText(
                    "Ray-traced lighting (AMD Radeon RX 9000, about 1 GB of video memory in a raid). Off = off at once and " +
                    "from the next game start (then the game's own lighting).", true);

                Redstone.Fsr.Menu.AddTo(_light, _light.DropDown.OnValueChanged.Subscribe(PickLighting));
                Redstone.Fsr.Menu.AddTo(_rt, _rt.DropDown.OnValueChanged.Subscribe(PickRt));
                EventHandler onSetting = (_, __) => Refresh();
                Action onChange = Refresh;
                RtConfig.Enable.SettingChanged += onSetting;
                RtConfig.Paused.SettingChanged += onSetting;
                RtPresets.Changed += onChange;
                Redstone.Fsr.Menu.AddTo(_light, () =>
                {
                    RtConfig.Enable.SettingChanged -= onSetting;
                    RtConfig.Paused.SettingChanged -= onSetting;
                    RtPresets.Changed -= onChange;
                });
                Refresh();
                RtModule.Log("[menu] Lighting / Ray tracing rows added" + (anchor != null ? " under 'Anisotropic filtering'" : "") +
                             ": Lighting '" + _lightNames[_light.DropDown.CurrentIndex] + "', Ray tracing '" + RtMenuRules.RtNames[_rt.DropDown.CurrentIndex] + "'" +
                             (RtModule.Up ? "" : " (RT not running: " + WhyNotUp() + ")"));
            }

            private void Refresh()
            {
                if (_light == null || _rt == null) return;
                try
                {
                    bool paused = RtConfig.Paused.Value;
                    RtPreset cur = RtPresets.Current;
                    string[] ln = RtMenuRules.LightingNames(cur);
                    if (_lightNames == null || !Same(_lightNames, ln))
                    {
                        _lightNames = ln;
                        _light.DropDown.Show(ln, i => RtMenuRules.LightingSelectable(i, RtConfig.Paused.Value, RtPresets.Current));
                    }
                    _light.DropDown.UpdateValue(RtMenuRules.LightingIndex(paused, cur), false);
                    string block = RtMenuRules.LightingBlock(RtConfig.Enable.Value, RtModule.Up, WhyNotUp());
                    _light.Blocker.SetBlock(block != null, block);
                    if (!_rtShown) { _rt.DropDown.Show(RtMenuRules.RtNames); _rtShown = true; }
                    _rt.DropDown.UpdateValue(RtMenuRules.RtIndex(RtConfig.Enable.Value), false);
                }
                catch (Exception e) { RtModule.Log("[menu] Lighting / Ray tracing rows not refreshed: " + e.Message); }
            }

            private bool _rtShown;

            private static bool Same(string[] a, string[] b)
            {
                if (a.Length != b.Length) return false;
                for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
                return true;
            }
        }
    }

    /// Runs RtPresets.Tick every frame (parked context settings) even while the RT module is not up; lives on the plugin's object.
    internal sealed class RtMenuTick : MonoBehaviour
    {
        private void Update() => RtPresets.Tick();
    }
}
