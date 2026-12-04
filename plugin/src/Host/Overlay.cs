// The overlay: one compact panel with the FSR and RT state, drawn by the host (so it also works when the FSR part is idle on
// an unsupported card, inactive because of a conflict, failed at start, or switched off).
// Key and switch: the FSR module's "FSR: 2. Display > Overlay key" (Left Ctrl+F4) and "Show overlay"; when the FSR module
// is not started (its settings are not bound) Left Ctrl+F4 toggles the panel for this session only.
// Setting: "FSR: 2. Display > Overlay corner" (TopLeft default).
// What it reads (nothing is written, nothing is patched, nothing is sent; no one else sees it):
//   module statuses   the host's read-only "<Module>: 0. Module > Status" entries
//   FSR               Redstone.Fsr.Status.FsrOverlayText / IdleFsrText
//   RT                the "RT: 0. Module > Status" entry + ToastRT.RtOverlayInfo (state, provider, GPU ms per stage, D3D11 waits,
//                     VRAM used / budget and per group, scene counts, build seconds; formatted by RtOverlayInfo.Append)
//   conflicts         Redstone.Conflicts.Summary
// Cost: per frame (only while shown) one FrameWindow.Add and two GUI.Label + one GUI.DrawTexture with a cached GUIContent:
// no allocation. The text is rebuilt 4 times a second. Any error switches only the overlay off for the session (logged once).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BepInEx.Configuration;
using Redstone.Fsr;
using UnityEngine;

namespace Redstone
{
    /// <summary>Added by the host (Plugin.Awake) to its own GameObject after the modules.</summary>
    internal sealed class OverlayBehaviour : MonoBehaviour
    {
        private void Awake() { useGUILayout = false; Overlay.Bind(); }
        private void Update() => Overlay.Update();
        private void OnGUI() => Overlay.OnGUI();
    }

    internal static class Overlay
    {
        internal static ConfigEntry<OverlayCorner> Corner;
        private static bool _localShown, _broken;
        private static readonly KeyboardShortcut FallbackKey = new KeyboardShortcut(KeyCode.F4, KeyCode.LeftControl);

        private static readonly FrameWindow _frames = new FrameWindow();
        private static float _nextText;

        internal static void Bind()
        {
            try
            {
                Corner = Plugin.SharedConfig.Bind(FsrSettings.DisplaySection, "Overlay corner", OverlayCorner.TopLeft, new ConfigDescription(
                    "Screen corner where the overlay is shown.", null, new ConfigurationManagerAttributes { Order = 38 }));
                F12Menu.Apply(Plugin.SharedConfig);   // F12 layout
            }
            catch (Exception e) { Plugin.Log.LogWarning("[overlay] corner setting not bound (top left is used): " + e.Message); }
        }

        private static bool Shown => FsrSettings.ShowOverlay != null ? FsrSettings.ShowOverlay.Value : _localShown;

        // ------------------------------------------------------------------ per frame
        internal static void Update()
        {
            if (_broken) return;
            try
            {
                float now = Time.realtimeSinceStartup;
                // RtHotkey: only the shortcut's own keys count (IsDown() is false while W is held)
                if (FsrSettings.OverlayKey != null ? ToastRT.RtHotkey.Pressed(FsrSettings.OverlayKey) : FallbackKey.IsDown())
                {
                    if (FsrSettings.ShowOverlay != null) FsrSettings.ShowOverlay.Value = !FsrSettings.ShowOverlay.Value;
                    else _localShown = !_localShown;
                    _frames.Reset();
                    _nextText = 0f;
                }
                if (Shown) _frames.Add(now, Time.unscaledDeltaTime);
            }
            catch (Exception e) { Broken(e); }
        }

        // ------------------------------------------------------------------ drawing
        private static GUIStyle _small, _smallShadow;
        private static Texture2D _bg;
        private static readonly GUIContent _content = new GUIContent();
        private static Vector2 _size;
        private static int _font = -1;
        private static readonly StringBuilder _sb = new StringBuilder(1024);

        internal static void OnGUI()
        {
            if (_broken) return;
            try
            {
                if (Event.current.type != EventType.Repaint || !Shown) return;
                if (_small == null)
                {
                    _small = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.UpperLeft, richText = false, wordWrap = false };
                    _small.normal.textColor = Color.white;
                    _smallShadow = new GUIStyle(_small);
                    _smallShadow.normal.textColor = new Color(0, 0, 0, 0.9f);
                    _bg = new Texture2D(1, 1);
                    _bg.SetPixel(0, 0, new Color(0, 0, 0, 0.5f));
                    _bg.Apply();
                }
                float now = Time.realtimeSinceStartup;
                int size = Mathf.Clamp(Screen.height / 80, 11, 24);
                if (now >= _nextText || size != _font)
                {
                    _nextText = now + 0.25f;
                    _font = size;
                    _small.fontSize = _smallShadow.fontSize = size;
                    _content.text = BuildText(now);
                    _size = _small.CalcSize(_content);
                }
                float w = _size.x + 16f, h = _size.y + 10f, x, y;
                OverlayText.Place(Corner != null ? Corner.Value : OverlayCorner.TopLeft, Screen.width, Screen.height, w, h, 10f, out x, out y);
                GUI.DrawTexture(new Rect(x, y, w, h), _bg);
                GUI.Label(new Rect(x + 9f, y + 6f, _size.x, _size.y), _content, _smallShadow);
                GUI.Label(new Rect(x + 8f, y + 5f, _size.x, _size.y), _content, _small);
            }
            catch (Exception e) { Broken(e); }
        }

        private static void Broken(Exception e)
        {
            _broken = true;
            try { Plugin.Log.LogWarning("[overlay] the overlay is off for this session after an error: " + e); } catch { }
        }

        // ------------------------------------------------------------------ text (4 times a second while shown)
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly Dictionary<string, ConfigEntry<string>> _status = new Dictionary<string, ConfigEntry<string>>();
        private static string _gpu;

        private static string StatusOf(string id, string key = "Status")
        {
            string k = id + "|" + key;
            ConfigEntry<string> e;
            if (!_status.TryGetValue(k, out e))
            {
                Plugin.SharedConfig.TryGetEntry(Modules.Get(id).StatusSection, key, out e);
                _status[k] = e;   // null = not bound (stays null)
            }
            return e != null ? e.Value ?? "" : "";
        }

        private static bool Active(string st) => st.StartsWith("active", StringComparison.Ordinal);

        /// "active" plus the skipped parts in short, or the whole status in short.
        private static void Word(string st)
        {
            if (st.Length == 0) { _sb.Append("not started"); return; }
            if (Active(st) && st.Length > 8) { _sb.Append("active (").Append(OverlayText.Compact(st.Substring(8), 70)).Append(')'); return; }
            _sb.Append(OverlayText.Compact(st, 100));
        }

        private static string BuildText(float now)
        {
            StringBuilder sb = _sb;
            sb.Length = 0;
            KeyboardShortcut key = FsrSettings.OverlayKey != null ? FsrSettings.OverlayKey.Value : FallbackKey;
            sb.Append(Plugin.Name).Append(' ').Append(Plugin.DisplayVersion).Append("   (").Append(key.ToString()).Append(": overlay on/off)\n");

            // frame times
            float fps, avg, worst;
            sb.Append("Frame: ");
            if (_frames.Read(now, out fps, out avg, out worst))
                sb.Append(fps.ToString("F0", Inv)).Append(" fps · ").Append(avg.ToString("F1", Inv)).Append(" ms · worst ").Append(worst.ToString("F1", Inv)).Append(" ms (last 5 s)");
            else sb.Append("-");
            sb.Append('\n');

            FsrLines();
            try { ToastRT.RtOverlayInfo.Append(sb, StatusOf(Modules.Rt)); }   // the RT lines
            catch (Exception) { sb.Append("RT: ?\n"); }
            if (!string.IsNullOrEmpty(ToastRT.RtOverlayInfo.Preset)) sb.Append("     preset ").Append(ToastRT.RtOverlayInfo.Preset).Append('\n');   // empty preset = no line

            if (_gpu == null)
            {
                try { _gpu = SystemInfo.graphicsDeviceName + " · " + SystemInfo.graphicsMemorySize.ToString(Inv) + " MB VRAM (total)"; }
                catch (Exception) { _gpu = "?"; }
            }
            sb.Append("GPU: ").Append(_gpu);
            string c = Conflicts.Summary;
            if (!string.IsNullOrEmpty(c)) sb.Append("\nConflicts: ").Append(OverlayText.Compact(c, 160));
            return sb.ToString();
        }

        private static void FsrLines()
        {
            StringBuilder sb = _sb;
            string st = StatusOf(Modules.Fsr);
            sb.Append("FSR: ");
            bool started = Active(st) || st.StartsWith("idle", StringComparison.Ordinal);
            if (!started) Word(st);
            else
            {
                string fsr;
                try
                {
                    if (Redstone.Fsr.Plugin.Idle) fsr = Redstone.Fsr.Status.IdleFsrText();
                    else if (Redstone.Fsr.Plugin.Fatal != null) fsr = "did not start (see BepInEx/LogOutput.log): the game's own FSR 3 is used";
                    else if (Availability.Conflict) fsr = "inactive: " + Availability.Reason;
                    else fsr = Redstone.Fsr.Status.FsrOverlayText();
                }
                catch (Exception) { fsr = "?"; }
                sb.Append(fsr.Replace("\n", "\n     "));
            }
            sb.Append('\n');

        }
    }
}
