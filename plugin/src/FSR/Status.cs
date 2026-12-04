// What the user sees without reading logs: a short status line (raid/hideout start and every state change), the FSR
// lines of the overlay, the Compare key, and scene tracking for the per-scene modes. The overlay itself (Overlay key,
// "Show overlay", drawing, FPS) is the host's (src/Host/Overlay.cs), shown on supported, idle, conflict and failed starts
// alike; this file gives it the FSR lines (FsrOverlayText / IdleFsrText).
// Every status line is also written to the BepInEx log once.
using System;
using Comfort.Common;
using EFT;
using EFT.Settings;
using UnityEngine;

namespace Redstone.Fsr
{
    internal static class Status
    {
        internal static bool Comparing;            // Compare key: the game's FSR 3 renders. Never saved.

        private static string _lastState;          // last state line (dedup for log + screen)
        private static string _line;               // on screen
        private static float _lineUntil;
        private static bool _announce;             // a raid / hideout just started
        private static float _announceDeadline;
        private static bool _dirty = true;
        private static float _nextPoll;
        private static GameWorld _world;
        private static SceneKind _kind = SceneKind.Menu;
        private static bool _startNotesShown, _conflictShown;

        /// Start-up notes (start guard, conflict). They are logged at start,
        /// but the game is still loading then, so they go on screen at the first raid / hideout and when Settings opens.
        internal static void ShowStartNotes()
        {
            if (Availability.Conflict) { Show("SPT-Redstone FSR 4 is inactive: " + Availability.Reason, false); return; }
            if (_startNotesShown) return;
            _startNotesShown = true;
            if (Availability.StartNote != null) Show(Availability.StartNote, false);
        }

        internal static void Fsr4StateChanged() => _dirty = true;

        // ------------------------------------------------------------------ state line
        private static string BuildStateLine(out bool fsrSelected)
        {
            EFSR3ModeProxy(out fsrSelected);
            if (Availability.Conflict)
                return "SPT-Redstone FSR 4 is inactive: " + Availability.Reason;
            string reason = Availability.Reason;
            if (reason != null)
                return fsrSelected ? "FSR 4 unavailable: " + reason + " · using the game's FSR 3" : null;
            if (!fsrSelected)
                return null;
            if (Comparing)
                return "Comparing: the game's FSR 3.0 is active (same render resolution) · " + FsrSettings.CompareKey.Value + " for FSR 4";
            bool rendering = FsrFrame.LastUpscaleFrame >= 0 && Time.frameCount - FsrFrame.LastUpscaleFrame < 30;
            if (!rendering || !FsrFrame.ProviderKnown)
                return null;   // nothing to claim yet
            string prov = ProviderLabel();
            string res = Res(FsrFrame.CurRenderW, FsrFrame.CurRenderH) + " → " + Res(FsrFrame.CurOutW, FsrFrame.CurOutH);
            // the mode is named from the actual render ratio, not from the setting (Modes.CheckRendered logs a mismatch)
            return prov + " active · " + res + " · " + Modes.ActualLabel(ActualRatio()) + DeviceSuffix();
        }

        /// " · shared device" / " · own device" when it is not what Auto gives (own) or the FSR device setting is not Auto.
        internal static string DeviceSuffix()
        {
            uint d = FsrBackend.DeviceInUse;
            if (d == 0) return "";
            bool show = d != ToastRT.RtNative.FsrDevOwn || FsrSettings.FsrDevice.Value != FsrRules.DeviceAuto;
            return show ? " · " + FsrRules.DeviceWord(d) : "";
        }

        // Passes the FSR state line through unchanged (the status line has no other part).
        private static string WithGi(string fsrState) => fsrState;

        internal static string ProviderLabel()
        {
            string n = FsrFrame.ProviderName ?? "";
            string v = n.Length > 0 && char.IsDigit(n[0]) ? "FSR " + n : (n.Length > 0 ? n : "FSR");
            if (!FsrFrame.ProviderIsFsr4)
                v += FsrSettings.UpscalerChoice == UpscalerVersion.Fsr31Only ? " (chosen in F12)" : " (no FSR 4 from the driver)";
            return v;
        }

        private static void EFSR3ModeProxy(out bool fsrSelected)
        {
            // FSR 3/4 selected in the game's (saved) Graphics settings
            fsrSelected = Modes.GameMode() != EFT.Settings.Graphics.EFSR3Mode.Off;
        }

        private static float ActualRatio() => FsrFrame.CurOutW > 0 ? FsrFrame.CurRenderW / (float)FsrFrame.CurOutW : 1f;

        private static string Res(int w, int h)
        {
            if (w <= 0 || h <= 0) return "?";
            switch (h)
            {
                case 720: case 1080: case 1440: case 2160: case 1200: case 1600: return h + "p";
                default: return w + "×" + h;
            }
        }

        internal static void Show(string line, bool log = true)
        {
            if (string.IsNullOrEmpty(line)) return;
            if (log) Plugin.Log.LogInfo("[status] " + line);
            if (!FsrSettings.ShowStatus.Value) return;
            float now = Time.realtimeSinceStartup;
            // stack with a line that is still visible (at most 3), otherwise replace
            if (_line != null && now < _lineUntil && _line != line && !_line.EndsWith(line))
            {
                string[] parts = (_line + "\n" + line).Split('\n');
                _line = string.Join("\n", parts, Math.Max(0, parts.Length - 3), Math.Min(3, parts.Length));
            }
            else _line = line;
            _lineUntil = now + FsrSettings.StatusSeconds.Value;
        }

        // ------------------------------------------------------------------ per frame (Plugin.Update)
        internal static void Update()
        {
            float now = Time.realtimeSinceStartup;

            if (Availability.Conflict)
            {
                // another mod owns the FSR 3 pass: no keys, no modes; just say so when a scene starts
                bool any = Singleton<GameWorld>.Instantiated;
                if (any && !_conflictShown) { _conflictShown = true; ShowStartNotes(); }
                if (!any) _conflictShown = false;
                return;
            }

            if (ToastRT.RtHotkey.Pressed(FsrSettings.CompareKey))
                ToggleCompare();
            // 1.4 FSR debug view: drawn while the key is held (FsrFrame adds the context / frame bits)
            bool held = false;
            try { held = FsrSettings.DebugViewShortcut.MainKey != KeyCode.None && FsrSettings.DebugViewShortcut.IsPressed(); } catch (Exception) { }
            if (held != FsrFrame.DebugViewHeld) { FsrFrame.DebugViewHeld = held; _dirty = true; }
            // the Overlay key is read by the host's overlay (src/Host/Overlay.cs Update)

            if (now >= _nextPoll)
            {
                _nextPoll = now + 0.25f;
                PollScene(now);
                FsrFrame.RefreshProvider();   // the real provider, re-read while rendering
                FsrGuard.Tick(FsrFrame.GoodSeconds);   // clears the start guard after 8 s of working FSR 4
                // state may move without an event (first frame rendered, provider known)
                _dirty = true;
            }

            if (_dirty)
            {
                _dirty = false;
                string state = WithGi(BuildStateLine(out bool fsrSelected));
                bool force = false;
                if (_announce)
                {
                    if (state != null || now > _announceDeadline)
                    {
                        _announce = false;
                        force = state != null;
                    }
                }
                if (state != null && (state != _lastState || force))
                {
                    bool changed = state != _lastState;
                    _lastState = state;
                    Show(state, changed);   // log only real changes; re-show on scene start
                }
                else if (state == null && _lastState != null && !fsrSelected)
                {
                    _lastState = null;   // FSR turned off: forget, so turning it on announces again
                }
            }
        }

        private static void PollScene(float now)
        {
            GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            SceneKind kind = Modes.CurrentKind();
            bool newWorld = gw != null && !ReferenceEquals(gw, _world);
            if (!ReferenceEquals(gw, _world) || kind != _kind)
            {
                SceneKind old = _kind;
                _world = gw;
                _kind = kind;
                // One self-contained line per scene change (also useful in the scripted test client's log window).
                Plugin.Log.LogInfo("[scene] " + old + " -> " + kind + " (" + Plugin.Name + " " + Plugin.Version + ", patches " +
                                   Plugin.PatchedCount + "/" + (Plugin.PatchedCount + Plugin.FailedCount) + ", FSR 4: " +
                                   (Availability.Reason == null ? (FsrBackend.Ready ? "can run" : "starting") : "cannot run: " + Availability.Reason) + ")");
                Modes.SceneChanged();
                Modes.Reapply("scene " + old + " -> " + kind);
                if (newWorld)
                {
                    try { FsrFrame.NoteCamera(Camera.main); } catch (Exception) { }   // VR check at every raid / hideout start
                    ShowStartNotes();
                    _announce = true;
                    _announceDeadline = now + 20f;
                }
            }
        }

        internal static void ToggleCompare()
        {
            if (!Availability.Fsr4MayRun)
            {
                Comparing = false;
                Show("Compare: FSR 4 is not running (" + (Availability.Reason ?? "no FSR mode selected") + ")");
                return;
            }
            Comparing = !Comparing;
            _lastState = null;   // always show (and log) the new state at the next poll
            _dirty = true;
        }

        // ------------------------------------------------------------------ the FSR part idle (unsupported card)
        // Nothing of FSR runs (no patch, no FSR 4 path, no modes, no status line); the host's overlay shows the game's own upscaler
        // as its settings name it (IdleFsrText). Errors here switch only this idle status off (logged once).
        private static bool _idleBroken;

        internal static void IdleUpdate()
        {
            if (_idleBroken) return;
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextPoll) return;
                _nextPoll = now + 0.25f;
                GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
                if (!ReferenceEquals(gw, _world))
                {
                    _world = gw;
                    if (gw != null) { _announce = true; _announceDeadline = now + 20f; }
                }
                string state = WithGi(null);
                bool force = false;
                if (_announce && (state != null || now > _announceDeadline))
                {
                    _announce = false;
                    force = state != null;
                }
                if (state != null && (state != _lastState || force))
                {
                    bool changed = state != _lastState;
                    _lastState = state;
                    Show(state, changed);
                }
                else if (state == null) _lastState = null;
            }
            catch (Exception e) { IdleBroken(e); }
        }

        internal static void IdleOnGUI()
        {
            if (_idleBroken) return;
            try { OnGUI(); }
            catch (Exception e) { IdleBroken(e); }
        }

        private static void IdleBroken(Exception e)
        {
            _idleBroken = true;
            try { Plugin.Log.LogWarning("[status] the idle status line / overlay is off for this session after an error: " + e); } catch { }
        }

        /// The game's own upscaler as its Graphics settings name it (the FSR part does not touch it while idle).
        internal static string GameUpscaler()
        {
            try
            {
                if (!Singleton<SettingsManager>.Instantiated) return "not known yet";
                var g = Singleton<SettingsManager>.Instance.Graphics.Settings;
                if (g.DLSSEnabled) return "DLSS " + g.DLSSMode.Value;
                if (g.FSR3Enabled) return "FSR 3 " + g.FSR3Mode.Value;
                if (g.FSR2Enabled) return "FSR 2 " + g.FSR2Mode.Value;
                return "none";
            }
            catch (Exception) { return "not readable"; }
        }

        /// The host overlay's FSR line while the FSR part is idle.
        internal static string IdleFsrText() => "idle: game upscaler (" + GameUpscaler() + ")";

        // ------------------------------------------------------------------ drawing (Plugin.OnGUI)
        private static GUIStyle _style, _shadow;

        // No per-frame allocations: the status line's GUIContent and line count are made when the line changes. (The
        // overlay is drawn by the host, src/Host/Overlay.cs.)
        private static readonly GUIContent _lineContent = new GUIContent();
        private static int _lineCount = 1;

        internal static void OnGUI()
        {
            if (Event.current.type != EventType.Repaint) return;
            float now = Time.realtimeSinceStartup;
            bool line = _line != null && now < _lineUntil && FsrSettings.ShowStatus.Value;
            if (!line) return;
            EnsureStyles();
            if (!ReferenceEquals(_lineContent.text, _line))
            {
                _lineContent.text = _line;
                _lineCount = 1;
                foreach (char c in _line) if (c == '\n') _lineCount++;
            }
            float a = Mathf.Clamp01(_lineUntil - now);   // fade out in the last second
            int size = Mathf.Clamp(Screen.height / 50, 14, 40);
            _style.fontSize = _shadow.fontSize = size;
            var r = new Rect(0, Screen.height * 0.07f, Screen.width, size * 1.6f * _lineCount + size * 0.6f);
            _shadow.normal.textColor = new Color(0, 0, 0, 0.85f * a);
            _style.normal.textColor = new Color(1f, 1f, 1f, a);
            GUI.Label(new Rect(r.x + 2, r.y + 2, r.width, r.height), _lineContent, _shadow);
            GUI.Label(r, _lineContent, _style);
        }

        /// The host overlay's FSR lines while the FSR part runs (without FPS lines, which the host panel shows itself):
        /// upscaler + device, render -> output and mode, measured cost (FSR GPU line from RtFsrGetStats).
        internal static string FsrOverlayText()
        {
            string upscaler;
            bool running = Availability.Fsr4MayRun && FsrFrame.LastUpscaleFrame >= 0 && Time.frameCount - FsrFrame.LastUpscaleFrame < 30;
            if (Comparing) upscaler = "game FSR 3.0 (compare)";
            else if (running) upscaler = (FsrFrame.ProviderKnown ? ProviderLabel() : "FSR (provider not reported yet)") + " · SPT-Redstone, " +
                                         FsrRules.DeviceWord(FsrBackend.DeviceInUse) + (FsrBackend.Failovers > 0 ? " (" + FsrBackend.Failovers + " failover(s))" : "");
            else if (Availability.Reason != null) upscaler = "game FSR 3.0 · " + Availability.Reason;
            else upscaler = "FSR not upscaling now";

            string res = running || Comparing
                ? Res(FsrFrame.CurRenderW, FsrFrame.CurRenderH) + " → " + Res(FsrFrame.CurOutW, FsrFrame.CurOutH)
                : "-";
            string cost = running
                ? "C# main thread " + FsrFrame.MainThreadMsAvg.ToString("F2") + " ms/frame\n" + ToastRT.RtOverlayInfo.FsrGpuText()
                : "-";
            string mode = running || Comparing ? Modes.ActualLabel(ActualRatio()) + " (setting: " + Modes.Label() + ")" : Modes.Label();
            string extra = running && !Comparing ? Extras14() : "";
            return upscaler + "\nRender " + res + " · mode " + mode + "\nCost: " + cost + extra;
        }

        /// 1.4 overlay parts, only what is on: debug view, scope picture motion, dynamic context, game colour input, scope context.
        private static string Extras14()
        {
            string s = "";
            if (FsrFrame.DebugViewShown) s += "\nFSR debug view (key held)";
            if (FsrSettings.ScopeMotionFgOn && LensMotion.LastDrawnFrame >= 0 && Time.frameCount - LensMotion.LastDrawnFrame < 30)
                s += "\nScope picture motion " + LensMotion.LastMvPxX.ToString("F1") + ", " + LensMotion.LastMvPxY.ToString("F1") + " px";
            string parts = "";
            if ((FsrFrame.LastContextFlags & ToastRT.RtNative.FsrfDynamicRes) != 0) parts += "dynamic resolution context";
            if (FsrFrame.GameColourUsed) parts += (parts.Length > 0 ? " · " : "") + "game colour input";
            if (parts.Length > 0) s += "\n" + parts;
            if (FsrBackend.ScopeOutW > 0)
                s += "\nScope FSR " + FsrBackend.ScopeRenderW + "×" + FsrBackend.ScopeRenderH + " → " + FsrBackend.ScopeOutW + "×" + FsrBackend.ScopeOutH +
                     (FsrBackend.ScopeDispatchMs >= 0f ? ", GPU " + FsrBackend.ScopeDispatchMs.ToString("F2") + " ms" : "");
            return s;
        }

        private static void EnsureStyles()
        {
            if (_style != null) return;
            _style = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold, richText = false, wordWrap = false };
            _shadow = new GUIStyle(_style);
        }
    }
}
