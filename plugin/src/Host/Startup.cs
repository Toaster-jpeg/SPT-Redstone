// The start-up summary: once per game session, when the modules have settled (main menu: game settings loaded, ray
// tracing's first device check done, frame generation's first status read; at most 90 s after start), one plain line says
// what is on and what is off ("SPT-Redstone: FSR 4 Quality · ray tracing Medium · frame generation on"), followed by one line
// per FSR or frame generation problem with what to do. Ray tracing reports its own problems when they happen (RtNotices),
// the host reports an unsupported card (Plugin.Awake) and Conflicts.cs reports conflicts, so those are not repeated here.
// Not used when SPT-Redstone is off on this card or refused to start (that one notice is all the player gets).
// StartupText (the wording) is pure: test/GpuGateTest.cs runs it with fake states. StartupReport polls once a second until
// it has reported, then switches itself off.
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Redstone
{
    /// <summary>What the summary is made of. States: "on", "off" (the player's choice), "problem" (with a line, or told elsewhere when
    /// the line is null); FSR also "ready" (works, no FSR mode picked in the game); RT also "disabled" (Enable off) and "paused"
    /// (Lighting: Off in the Graphics menu).</summary>
    internal sealed class StartupState
    {
        public string Fsr = "off", FsrMode, FsrProblem;
        public string Rt = "off", RtPreset;
        public string Fg = "off", FgProblem;
    }

    internal static class StartupText
    {
        public const int MaxLine = 240;   // NoticeQueue.MaxText

        /// <summary>[0] = the summary line, then one line per problem that has a text. Never empty.</summary>
        public static List<string> Compose(StartupState s)
        {
            var parts = new List<string>();
            switch (s.Fsr)
            {
                case "on": parts.Add("FSR 4 " + (string.IsNullOrEmpty(s.FsrMode) ? "on" : s.FsrMode)); break;
                case "ready": parts.Add("FSR 4 ready (pick AMD FSR 4 in Settings > Graphics)"); break;
                default: parts.Add("FSR 4 off"); break;
            }
            switch (s.Rt)
            {
                case "on": parts.Add("ray tracing " + (string.IsNullOrEmpty(s.RtPreset) ? "on" : s.RtPreset)); break;
                case "paused": parts.Add("ray tracing off (Lighting: Off in Settings > Graphics)"); break;
                case "disabled": parts.Add("ray tracing off (to use it: F12 > RT: 1. Ray tracing > Enable, then restart)"); break;
                default: parts.Add("ray tracing off"); break;
            }
            parts.Add(s.Fg == "on" ? "frame generation on" : "frame generation off");
            var lines = new List<string> { Cap(Plugin.Name + ": " + string.Join(" · ", parts.ToArray())) };
            if (s.Fsr == "problem" && !string.IsNullOrEmpty(s.FsrProblem)) lines.Add(Cap(s.FsrProblem));
            if (s.Fg == "problem" && !string.IsNullOrEmpty(s.FgProblem)) lines.Add(Cap(s.FgProblem));
            return lines;
        }

        private static string Cap(string t) => t.Length > MaxLine ? t.Substring(0, MaxLine - 3) + "..." : t;

        // ---- the problem lines (pure)
        /// <summary>FSR's start-up check failed (Availability: "file missing: ToastRT.dll", "the game is running on X, FSR 4 needs DirectX 11").</summary>
        public static string FsrOff(string reason)
        {
            reason = reason ?? "";
            const string fm = "file missing: ";
            if (reason.StartsWith(fm, StringComparison.Ordinal))
                return "FSR 4 is off: a file is missing (SPT-Redstone/rt/" + reason.Substring(fm.Length) + "). Reinstall SPT-Redstone. The game's own FSR 3 is used.";
            return "FSR 4 is off: " + reason + ". The game's own FSR 3 is used.";
        }
        public const string FgAbi = "Frame generation is off: SPT-Redstone/fg/RedstoneFG.dll does not match this SPT-Redstone version. Reinstall SPT-Redstone.";
        public const string FgDllMissing = "Frame generation is off: SPT-Redstone/fg/RedstoneFG.dll is missing. Reinstall SPT-Redstone and restart the game.";
        public const string FgPreloaderMissing = "Frame generation is off: its loader BepInEx/patchers/RedstoneFG.Preloader.dll is missing. Reinstall SPT-Redstone and restart the game.";
        public const string FgNotLoaded = "Frame generation did not load at game start. Restart the game; if it stays off, see BepInEx/LogOutput.log (Redstone FG preloader).";
        public const string FgTooLate = "Frame generation is off: it was loaded after the game had set up its display. Restart the game; if it keeps happening, reinstall SPT-Redstone.";
        public const string FgNoSwapChain = "Frame generation is off: it could not take over the game's display this session. See BepInEx/LogOutput.log (Redstone FG).";
        public static readonly string FgFailed = "Frame generation is off for this session after an error. Update to " + GpuGate.MinDriver +
                                                 " or newer; if it keeps happening, send us BepInEx/LogOutput.log.";
    }

    /// <summary>Added by the host when the card is supported; speaks once, then disables itself. Never throws into the game.</summary>
    internal sealed class StartupReport : MonoBehaviour
    {
        private const float MinWait = 5f, MaxWait = 90f;
        private float _t0 = -1f, _next;

        private void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (_t0 < 0f) _t0 = now;
            if (now < _next) return;
            _next = now + 1f;
            try
            {
                bool late = now - _t0 >= MaxWait;
                if (!late && (now - _t0 < MinWait || !Settled())) return;
                StartupState s = Collect();
                List<string> lines = StartupText.Compose(s);
                Plugin.Log.LogInfo("[start] summary" + (late ? " (after " + MaxWait + " s)" : "") + ": FSR " + s.Fsr + ", RT " + s.Rt + ", FG " + s.Fg);
                for (int i = 0; i < lines.Count; i++) Notices.Once(i == 0 ? "startup" : "startup." + i, lines[i]);
            }
            catch (Exception e) { Plugin.Log.LogWarning("[start] summary not shown: " + e.Message); }
            enabled = false;
        }

        private static bool Settled()
        {
            // game settings loaded (the FSR mode is known)
            if (!Comfort.Common.Singleton<EFT.Settings.SettingsManager>.Instantiated) return false;
            // ray tracing: the INIT event has run (device + Ray Regeneration check)
            if (ToastRT.RtModule.Up && ToastRT.RtHost.Loaded && ToastRT.RtHost.Healthy && ToastRT.RtHost.Status == ToastRT.RtNative.StatusNotInit) return false;
            // frame generation: its first status read
            if (FG.FgModule.Active && !FG.FgModule.StatsSeen) return false;
            return true;
        }

        private static StartupState Collect()
        {
            var s = new StartupState();
            try { CollectFsr(s); } catch (Exception e) { s.Fsr = "problem"; Plugin.Log.LogWarning("[start] FSR state not readable: " + e.Message); }
            try { CollectRt(s); } catch (Exception e) { s.Rt = "problem"; Plugin.Log.LogWarning("[start] RT state not readable: " + e.Message); }
            try { if (s.Fsr == "on" || s.Fsr == "ready") CollectFg(s); }   // frame generation runs on FSR 4's frames only
            catch (Exception e) { s.Fg = "off"; Plugin.Log.LogWarning("[start] FG state not readable: " + e.Message); }
            return s;
        }

        private static void CollectFsr(StartupState s)
        {
            string start = Plugin.StartWord(Modules.Fsr);
            if (start == "skipped") { s.Fsr = Plugin.OffByPlayer(Modules.Fsr) ? "off" : "problem"; return; }   // host notice already shown
            if (start == "FAILED" || Redstone.Fsr.Plugin.Fatal != null) { s.Fsr = "problem"; return; }          // its own on-screen note
            if (Redstone.Fsr.Plugin.Idle || Redstone.Fsr.FsrSettings.Enabled == null) { s.Fsr = "off"; return; }
            if (Redstone.Fsr.Availability.Conflict) { s.Fsr = "problem"; return; }                             // Conflicts.cs notice
            if (!Redstone.Fsr.FsrSettings.Enabled.Value) { s.Fsr = "off"; return; }
            if (!Redstone.Fsr.Availability.CheapOk)
            {
                string r = Redstone.Fsr.Availability.Reason ?? "";
                s.Fsr = "problem";
                s.FsrProblem = StartupText.FsrOff(r);
                return;
            }
            if (Redstone.Fsr.Availability.Reason != null) { s.Fsr = "problem"; return; }   // init / runtime failure: FSR's status line said it
            bool picked = Redstone.Fsr.Modes.GameMode() != EFT.Settings.Graphics.EFSR3Mode.Off || Redstone.Fsr.FsrSettings.FullResolution.Value;
            s.Fsr = picked ? "on" : "ready";
            if (picked) s.FsrMode = Redstone.Fsr.Modes.Label();
        }

        private static void CollectRt(StartupState s)
        {
            string start = Plugin.StartWord(Modules.Rt);
            if (start == "skipped") { s.Rt = Plugin.OffByPlayer(Modules.Rt) ? "off" : "problem"; return; }
            if (start == "FAILED") { s.Rt = "problem"; return; }
            if (!ToastRT.RtModule.Started)
            {
                string st = Plugin.StatusText(Modules.Rt) ?? "";
                s.Rt = st.StartsWith("idle", StringComparison.Ordinal) ? "disabled" : "problem";   // problem: RtModule.Off told it
                return;
            }
            if (!ToastRT.RtModule.Up || !ToastRT.RtHost.Healthy) { s.Rt = "problem"; return; }   // RtNotices told it
            if (ToastRT.RtConfig.Paused != null && ToastRT.RtConfig.Paused.Value) { s.Rt = "paused"; return; }
            s.Rt = "on";
            s.RtPreset = ToastRT.RtPresets.Current.ToString();
        }

        private static void CollectFg(StartupState s)
        {
            if (FG.FgConfig.Enabled == null) { s.Fg = "off"; return; }   // FSR did not bind it (FSR off / idle)
            bool want = FG.FgConfig.Enabled.Value;
            if (FG.FgModule.AbiMismatch != 0) { s.Fg = "problem"; s.FgProblem = StartupText.FgAbi; return; }
            if (!FG.FgModule.Active)
            {
                if (!want) { s.Fg = "off"; return; }
                if (FG.FgConfig.NewThisSession) { s.Fg = "off"; return; }   // a new settings file: the preloader had no setting yet, on from the next start
                s.Fg = "problem";
                string dll = Path.Combine(Path.Combine(Plugin.PluginDir ?? "", "fg"), "RedstoneFG.dll");
                s.FgProblem = !File.Exists(dll) ? StartupText.FgDllMissing : !PreloaderInstalled() ? StartupText.FgPreloaderMissing : StartupText.FgNotLoaded;
                return;
            }
            if (!FG.FgModule.StatsSeen) { s.Fg = want ? "on" : "off"; return; }
            if (FG.FgModule.NativeStatus == FG.FgNative.STATUS_FAILED) { s.Fg = "problem"; s.FgProblem = StartupText.FgFailed; return; }
            if (FG.FgModule.Proxies == 0) { s.Fg = "problem"; s.FgProblem = FG.FgModule.HookedBeforeD3D11 == 0 ? StartupText.FgTooLate : StartupText.FgNoSwapChain; return; }
            s.Fg = want ? "on" : "off";
        }

        private static bool PreloaderInstalled()
        {
            try
            {
                string d = BepInEx.Paths.PatcherPluginPath;
                return !string.IsNullOrEmpty(d) && Directory.Exists(d) && Directory.GetFiles(d, "RedstoneFG.Preloader.dll", SearchOption.AllDirectories).Length > 0;
            }
            catch (Exception) { return true; }   // unknown: do not claim it is missing
        }
    }
}
