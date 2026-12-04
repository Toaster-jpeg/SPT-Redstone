// The game's Settings > Graphics screen.
//
// Design: the game's own FSR 3 dropdown row is reused. While FSR 4 can run, its label
// becomes "AMD FSR 4" and its entries Off / Native AA / Quality / Balanced / Performance / Ultra Performance. The
// row stays bound to the game's own setting GraphicsSettingsGroup.FSR3Mode (EFSR3Mode), so
//   - the DLSS / FSR 2 / FSR 3 mutual exclusion (SetUpDlssBlocker / SetUpFsr2Blocker / SetUpFsr3Blocker and the
//     sampling/anti-aliasing blockers, all subscribed on the TAB, not on the row) keeps working untouched;
//   - Save / discard / "settings have been changed" work as for every other row;
//   - only valid EFSR3Mode values are ever written; "Native AA" is stored as EFSR3Mode.Quality plus this mod's
//     own Native AA entry, so the saved Graphics settings file stays loadable without the mod (it then runs the
//     game's FSR 3 Quality).
// Native AA and sharpness are this mod's settings: they apply immediately and are rolled back when the user
// leaves Settings with "discard" (SettingsScreenController.ApplyOldSettings while the screen still had changes).
// When FSR 4 cannot run, nothing here touches the row: the stock "FSR 3.0" row is shown.
//
// Patched (all instance methods, __instance is the real object):
//   EFT.UI.Settings.GraphicsSettingsTab.SetUpFsr3Blocker(SettingDropDown)    postfix  (captures the FSR 3 row)
//   EFT.UI.Settings.GraphicsSettingsTab.Show(GraphicsSettingsGroup, bool)    postfix  (relabels, adds sharpness row)
//   EFT.UI.Settings.SettingsScreen+SettingsScreenController.ApplyOldSettings() prefix (discard -> roll back)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Bsg.GameSettings;
using EFT.Settings.Graphics;
using EFT.UI.Settings;
using HarmonyLib;

namespace Redstone.Fsr
{
    internal static class Menu
    {
        private static SettingDropDown _fsr3Row;
        internal static SettingDropDown LastRow;   // the FSR row (or its sharpness row) of the latest Show; FgMenu's fallback anchor when RT has no rows
        private static bool _snapshot;
        private static bool _snapFullResolution;
        private static float _snapSharpness;
        private static readonly MethodInfo CustomPreset = AccessTools.Method(typeof(GraphicsSettingsTab), "method_17", Type.EmptyTypes);
        private static bool _loggedNoPreset;
        // SettingControl derives from UIInputNode, whose subscription list `UI` (a UIParent : CompositeDisposable) is
        // protected; InitSetting() and Close() dispose it, so whatever is added here dies with the row.
        private static readonly AccessTools.FieldRef<EFT.UI.UIInputNode, EFT.UI.UIParent> UiRef =
            AccessTools.FieldRefAccess<EFT.UI.UIInputNode, EFT.UI.UIParent>("UI");

        internal static void AddTo(SettingControl control, Action unsubscribe) => UiRef(control).AddDisposable(unsubscribe);   // also used by RT/RtMenu.cs

        // ------------------------------------------------------------------ patches
        // One snapshot per settings-screen session. SettingsScreen.Show(controller) runs when the screen is opened;
        // "Default settings" re-runs GraphicsSettingsTab.Show inside the same session and must not retake the snapshot,
        // or a discard afterwards would keep the Native AA / sharpness picked before "Default".
        internal static void SettingsOpenedPrefix()
        {
            _snapshot = false;
        }

        internal static void SetUpFsr3BlockerPostfix(SettingDropDown fsr3Control)
        {
            _fsr3Row = fsr3Control;
        }

        internal static void ShowPostfix(GraphicsSettingsTab __instance, GraphicsSettingsGroup graphicsSettings)
        {
            SettingDropDown row = _fsr3Row;
            _fsr3Row = null;
            LastRow = row;
            try
            {
                Apply(__instance, graphicsSettings, row);
            }
            catch (Exception e)
            {
                // Leave whatever the game built; the stock row still works.
                Plugin.Log.LogError("[menu] Graphics tab integration failed, the stock FSR 3.0 row is used: " + e);
            }
        }

        internal static void ApplyOldSettingsPrefix(SettingsScreen.SettingsScreenController __instance)
        {
            try
            {
                if (!_snapshot || __instance.TempSettings == null || __instance.OriginalSettings == null) return;
                bool discard = !__instance.TempSettings.HasSameSettings(__instance.OriginalSettings);
                bool changed = FsrSettings.FullResolution.Value != _snapFullResolution || Math.Abs(FsrSettings.Sharpness.Value - _snapSharpness) > 0.0001f;
                _snapshot = false;   // the screen session ends here either way
                if (!discard || !changed) return;   // closing without changes keeps what was applied
                Plugin.Log.LogInfo("[menu] settings discarded: Native AA " + FsrSettings.FullResolution.Value + " -> " + _snapFullResolution +
                                   ", sharpness " + FsrSettings.Sharpness.Value.ToString("F2", CultureInfo.InvariantCulture) + " -> " +
                                   _snapSharpness.ToString("F2", CultureInfo.InvariantCulture));
                FsrSettings.FullResolution.Value = _snapFullResolution;
                FsrSettings.Sharpness.Value = _snapSharpness;
            }
            catch (Exception e) { Plugin.Log.LogWarning("[menu] discard rollback failed: " + e.Message); }
        }

        // ------------------------------------------------------------------ row
        private static void Apply(GraphicsSettingsTab tab, GraphicsSettingsGroup temp, SettingDropDown row)
        {
            if (!_snapshot)
            {
                _snapshot = true;
                _snapFullResolution = FsrSettings.FullResolution.Value;
                _snapSharpness = FsrSettings.Sharpness.Value;
            }
            Status.ShowStartNotes();
            string label = Availability.MenuLabel(out bool testOnly);
            if (row == null)
            {
                Plugin.Log.LogWarning("[menu] FSR 3 row not captured (SetUpFsr3Blocker did not run): stock row left alone");
                return;
            }
            if (label == null)
            {
                Plugin.Log.LogInfo("[menu] stock 'FSR 3.0' row kept" + (Availability.Reason != null ? " (" + Availability.Reason + ")" : " (menu integration off)"));
                return;
            }

            GameSetting<EFSR3Mode> setting = temp.FSR3Mode;
            IReadOnlyList<string> stock = EnumHelper<EFSR3Mode>.GetLocalizedNames();   // Off, Quality, Balanced, Performance, UltraPerformance
            var names = new List<string>(6) { stock[0], "Native AA" };
            for (int i = 1; i < stock.Count; i++) names.Add(stock[i]);

            // InitSetting disposes the row's own subscriptions (the game's BindToEnum index<->enum mapping) and sets
            // the label key; the blockers live on the tab and are not affected.
            row.InitSetting(setting);
            row.Text.LocalizationKey = label;     // unknown keys are shown as-is by LocalizationManager
            row.GetOrCreateTooltip().SetMessageText(
                label + (testOnly ? " [menu test: FSR 4 is not running]" : "") + ": AMD FSR 4 runs instead of the game's FSR 3.0 " +
                "(SPT-Redstone). Native AA renders at full resolution and uses it only for anti-aliasing. " +
                "Off, DLSS and FSR 2 work as before.", true);
            row.DropDown.Show(names, idx => tab.FSR3ModeValidator(EnumIndex(idx)));
            row.DropDown.UpdateValue(IndexFor(setting.Value), false);
            AddTo(row, row.DropDown.OnValueChanged.Subscribe(idx => Picked(tab, setting, idx)));
            AddTo(row, setting.Subscribe(v => row.DropDown.UpdateValue(IndexFor(v), false)));
            Plugin.Log.LogInfo("[menu] FSR 3 row relabelled '" + label + "'" + (testOnly ? " (menu test only, FSR 4 not running)" : "") +
                               ": entries [" + string.Join(", ", names) + "], showing '" + names[IndexFor(setting.Value)] + "'");

            if (FsrSettings.MenuSharpnessRow.Value)
                AddSharpnessRow(tab, row, setting, label);
        }

        // dropdown index -> EFSR3Mode index (EnumHelper order: Off, Quality, Balanced, Performance, UltraPerformance)
        private static int EnumIndex(int idx) => idx <= 1 ? idx : idx - 1;

        private static EFSR3Mode ModeAt(int idx) => EnumHelper<EFSR3Mode>.Values[EnumIndex(idx)];

        private static int IndexFor(EFSR3Mode v)
        {
            int e = EnumHelper<EFSR3Mode>.IndexOf(v);
            if (e <= 0) return 0;
            if (FsrSettings.FullResolution.Value) return 1;
            return e + 1;
        }

        private static void Picked(GraphicsSettingsTab tab, GameSetting<EFSR3Mode> setting, int idx)
        {
            EFSR3Mode mode = ModeAt(idx);
            if (mode != EFSR3Mode.Off)
                FsrSettings.FullResolution.Value = idx == 1;   // first, so the two-way sync shows the right entry
            setting.Value = mode;
            if (CustomPreset != null) CustomPreset.Invoke(tab, null);   // the game marks the preset "custom" here
            else if (!_loggedNoPreset) { _loggedNoPreset = true; Plugin.Log.LogWarning("[menu] GraphicsSettingsTab.method_17 not found: preset label not set to custom"); }
            Plugin.Log.LogInfo("[menu] picked '" + (idx == 1 ? "Native AA" : Modes.Name(mode)) + "' (game setting FSR3Mode = " + mode +
                               ", Native AA = " + FsrSettings.FullResolution.Value + "; Native AA applies now, the FSR mode on Save)");
        }

        // ------------------------------------------------------------------ sharpness row
        private static readonly float[] SharpSteps = { 0f, 0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.6f, 0.7f, 0.8f, 0.9f, 1f };

        private static void AddSharpnessRow(GraphicsSettingsTab tab, SettingDropDown fsrRow, GameSetting<EFSR3Mode> setting, string label)
        {
            // Same construction the game uses for its own DLSS / FSR rows (CreateControl(_dropDownPrefab, ...)),
            // so the row is destroyed with the tab's other created controls on Close.
            SettingDropDown s = tab.CreateControl(tab._dropDownPrefab, tab._otherSettingsContainer);
            s.transform.SetSiblingIndex(fsrRow.transform.GetSiblingIndex() + 1);
            LastRow = s;
            s.Text.LocalizationKey = label + " sharpness";
            s.GetOrCreateTooltip().SetMessageText("Sharpening after upscaling (RCAS). 0 = none, 0.5 = default. Applies at once " +
                                                  "(also in F12 > SPT-Redstone > 1. Upscaling (FSR 4) > Sharpness).", true);
            var names = new List<string>(SharpSteps.Length);
            foreach (float v in SharpSteps)
                names.Add(v.ToString("0.0", CultureInfo.InvariantCulture) + (Math.Abs(v - 0.5f) < 0.001f ? " (default)" : v == 0f ? " (off)" : ""));
            s.DropDown.Show(names);
            s.DropDown.UpdateValue(Nearest(FsrSettings.Sharpness.Value), false);
            AddTo(s, s.DropDown.OnValueChanged.Subscribe(i =>
            {
                FsrSettings.Sharpness.Value = SharpSteps[Math.Max(0, Math.Min(SharpSteps.Length - 1, i))];
                Plugin.Log.LogInfo("[menu] sharpness " + FsrSettings.Sharpness.Value.ToString("F1", CultureInfo.InvariantCulture));
            }));
            AddTo(s, setting.Bind(v => s.Blocker.SetBlock(v == EFSR3Mode.Off, "Choose an " + label + " mode first")));
        }

        private static int Nearest(float v)
        {
            int best = 0;
            for (int i = 1; i < SharpSteps.Length; i++)
                if (Math.Abs(SharpSteps[i] - v) < Math.Abs(SharpSteps[best] - v)) best = i;
            return best;
        }
    }
}
