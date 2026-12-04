// RtSettingsRename.cs - moves settings saved by the 1.5 development builds to their 1.5.0 names, once, before any RT key is bound.
//   - section 10: every key of an earlier "RT: 10. ..." section moves to "RT: 10. Camera and light" (section 10 exists only since
//     1.5, so any other name of it is a development-build name);
//   - in section 10: "Sun and surface ..." -> "Sun and surface detail", and its rows "Sun <word>: <row>" -> "Sun detail: <row>";
//   - in "RT: Test": "<word> diagnostics" -> "Look diagnostics"; the picture-test pins "<word>-<word>: <row>" (condition, hour,
//     clouds, fog, rain, wind, pin exposure) -> "Test: <row>";
//   - in section 10: "Camera: hold exposure (<note>)" -> "Camera: hold exposure";
//   - "RT: 5. Debug" > "Capture preset": the development builds' 2-frame choice ("Look" + one word) -> "Compact".
// BepInEx keeps every key of the file that is not bound yet in ConfigFile.OrphanedEntries, and Bind adopts an orphan's value for
// its own key, so the values move on that table (the same mechanism as the FSR key rename, FsrKeyMigration). A value already
// saved under the new name wins and the old entry is dropped. When something changed the file is saved once (the old entries
// disappear from it) and one Info line is logged; a second start finds nothing to do. Never throws.
using System;
using System.Collections.Generic;
using BepInEx.Configuration;

namespace ToastRT
{
    internal static class RtSettingsRename
    {
        internal const string Section10Prefix = Redstone.Sections.Rt + "10. ";
        internal const string Section10 = Section10Prefix + "Camera and light";
        internal const string SunLevelPrefix = "Sun and surface ", SunLevelKey = "Sun and surface detail", SunRowPrefix = "Sun detail: ";
        internal const string TestSection = Redstone.Sections.Rt + "Test", DiagSuffix = " diagnostics", DiagKey = "Look diagnostics";
        internal const string TestRowPrefix = "Test: ", HoldKey = "Camera: hold exposure";
        internal const string DebugSection = Redstone.Sections.Rt + "5. Debug", PresetKey = "Capture preset", PresetCompact = "Compact";
        /// <summary>The rows of the picture-test pins (LookDebug.Bind), which the development builds saved under another prefix.</summary>
        internal static readonly string[] TestRows = { "condition", "hour", "clouds", "fog", "rain", "wind", "pin exposure" };

        /// <summary>Called first in RtConfig.Bind. Returns how many entries moved (-1 when this BepInEx has no orphan table).</summary>
        internal static int Run(ConfigFile cfg)
        {
            try
            {
                IDictionary<ConfigDefinition, string> orphans = Redstone.Fsr.FsrKeyMigration.Orphans(cfg);
                if (orphans == null) return -1;
                int moved, dropped;
                Apply(orphans, cfg, out moved, out dropped);
                if (moved + dropped == 0) return 0;
                cfg.Save();
                RtModule.Log("[config] settings renamed for 1.5.0: " + moved + " value(s) moved to their 1.5.0 names (\"" + Section10 + "\", \"" +
                             TestSection + "\")" + (dropped > 0 ? ", " + dropped + " older duplicate(s) dropped" : ""));
                return moved + dropped;
            }
            catch (Exception e)
            {
                RtModule.Log("[config] renaming 1.5 development-build settings failed (" + e.GetType().Name + ": " + e.Message + "); their defaults are used");
                return 0;
            }
        }

        /// <summary>The new definition for an old one, or null when it keeps its name. Pure.</summary>
        internal static ConfigDefinition NewName(ConfigDefinition d)
        {
            if (d == null) return null;
            if (d.Section.StartsWith(Section10Prefix, StringComparison.Ordinal))
            {
                string key = NewSection10Key(d.Key);
                if (d.Section == Section10 && key == d.Key) return null;
                return new ConfigDefinition(Section10, key);
            }
            if (d.Section == TestSection && d.Key != DiagKey && d.Key.EndsWith(DiagSuffix, StringComparison.Ordinal) && IsOneWord(d.Key.Substring(0, d.Key.Length - DiagSuffix.Length)))
                return new ConfigDefinition(TestSection, DiagKey);
            if (d.Section == TestSection)
            {
                string row = OldTestRow(d.Key);
                if (row != null) return new ConfigDefinition(TestSection, TestRowPrefix + row);
            }
            return null;
        }

        /// <summary>The row of a development-build test pin key ("<word>-<word>: <row>", row one of TestRows), else null.</summary>
        private static string OldTestRow(string key)
        {
            int colon = key.IndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0) return null;
            string head = key.Substring(0, colon), row = key.Substring(colon + 2);
            int dash = head.IndexOf('-');
            if (dash <= 0 || dash != head.LastIndexOf('-') || !IsOneWord(head.Substring(0, dash)) || !IsOneWord(head.Substring(dash + 1))) return null;
            return Array.IndexOf(TestRows, row) >= 0 ? row : null;
        }

        /// <summary>The value a saved entry gets under its (new) name, or null when it keeps its value. Pure.</summary>
        internal static string NewValue(ConfigDefinition d, string value)
        {
            if (d == null || value == null || d.Section != DebugSection || d.Key != PresetKey) return null;
            string v = value.Trim();
            if (v.Length > 4 && v.StartsWith("Look", StringComparison.Ordinal) && IsOneWord(v.Substring(4)) && char.IsUpper(v[4])) return PresetCompact;
            return null;
        }

        private static string NewSection10Key(string key)
        {
            if (key.StartsWith(SunLevelPrefix, StringComparison.Ordinal) && IsOneWord(key.Substring(SunLevelPrefix.Length))) return SunLevelKey;
            if (key.Length > HoldKey.Length + 3 && key.StartsWith(HoldKey + " (", StringComparison.Ordinal) && key.EndsWith(")", StringComparison.Ordinal))
            {
                string note = key.Substring(HoldKey.Length + 2, key.Length - HoldKey.Length - 3);
                if (IsOneWord(note.Replace("-", ""))) return HoldKey;
            }
            int colon = key.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 4 && key.StartsWith("Sun ", StringComparison.Ordinal) && IsOneWord(key.Substring(4, colon - 4)))
                return SunRowPrefix + key.Substring(colon + 2);
            return key;
        }

        private static bool IsOneWord(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (char ch in s) if (!char.IsLetter(ch)) return false;
            return true;
        }

        /// <summary>The rename on an orphan table (pure: no file access). moved = values now under a new name (or with their new
        /// value); dropped = old entries whose new name already had a value (saved in the file or bound).</summary>
        internal static void Apply(IDictionary<ConfigDefinition, string> orphans, ConfigFile bound, out int moved, out int dropped)
        {
            moved = dropped = 0;
            foreach (ConfigDefinition d in new List<ConfigDefinition>(orphans.Keys))
            {
                string nv = NewValue(d, orphans[d]);
                if (nv != null && orphans[d] != nv) { orphans[d] = nv; moved++; }
            }
            foreach (ConfigDefinition d in new List<ConfigDefinition>(orphans.Keys))
            {
                ConfigDefinition n = NewName(d);
                if (n == null || !orphans.ContainsKey(d)) continue;
                string v = orphans[d];
                orphans.Remove(d);
                if (orphans.ContainsKey(n) || (bound != null && bound.ContainsKey(n))) { dropped++; continue; }
                orphans[n] = v;
                moved++;
            }
        }
    }
}
