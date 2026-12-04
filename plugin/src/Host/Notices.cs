// One-time on-screen notices. Notices.Once(key, text) shows one short line on screen for about 4 s (fade in, fade out in the
// last second), several stacked, top-centre by default or in a corner picked in F12; each key at most once per game session.
// Callable from any thread (it only queues under a lock); drawing happens on the main thread in this file's own components on
// the host's GameObject (the BepInEx manager object, kept across scenes, so it works in menus and raids), so it does not depend
// on the FSR overlay. Draws only: no input is taken and nothing in the game is touched.
// Cost while nothing is shown: NoticeWatch.Update reads one volatile int; NoticeDraw is disabled (Unity does not call its
// OnGUI). No per-frame allocation while showing either (texts and GUIContents are set when a notice becomes visible).
// Settings: "SPT-Redstone: 0. General > Show notices" (default on), "... > Notice position" (default TopCentre).
// The queue logic (NoticeQueue) uses no Unity type and is tested offline by test/NoticeTest.cs.
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace Redstone
{
    internal enum NoticePosition { TopCentre, TopLeft, TopRight, BottomLeft, BottomRight }

    internal static class Notices
    {
        public const string Section = Sections.General;

        /// <summary>The session's queue (static: Once may run before Init, e.g. from a module's static code).</summary>
        internal static readonly NoticeQueue Queue = new NoticeQueue();
        internal static ConfigEntry<bool> Show;
        internal static ConfigEntry<NoticePosition> Position;

        /// <summary>Shows text on screen once per key and game session (later calls with the same key do nothing). Any thread;
        /// never throws. The text is also written to the BepInEx log once (source "SPT-Redstone").</summary>
        internal static void Once(string key, string text)
        {
            try
            {
                bool off = Show != null && !Show.Value;
                if (!Queue.Offer(key, text, !off)) return;
                var log = Plugin.Log;
                if (log != null) log.LogInfo("[notice] " + (off ? "(not shown: " + Section + " > Show notices is off) " : "") + text);
            }
            catch (Exception) { }
        }

        /// <summary>Host hook (Plugin.Awake): binds the settings and adds the two components to the host's GameObject. Never throws.
        /// bindSettings false (the start guard refused): no setting is bound (the cfg file is not touched), notices are shown.</summary>
        internal static void Init(ConfigFile cfg, GameObject host, bool bindSettings = true)
        {
            if (bindSettings) try
            {
                Show = cfg.Bind(Section, "Show notices", true, new ConfigDescription(
                    "Short messages on screen (about 4 s) when something needs your attention, e.g. ray tracing could not start and why. " +
                    "Each at most once per game session; also written to the BepInEx log.", null,
                    new ConfigurationManagerAttributes { Order = 20 }));
                Position = cfg.Bind(Section, "Notice position", NoticePosition.TopCentre, new ConfigDescription(
                    "Where the notices appear: top centre or a screen corner.", null,
                    new ConfigurationManagerAttributes { Order = 19 }));
            }
            catch (Exception e) { var l = Plugin.Log; if (l != null) l.LogError("[notice] settings could not be bound (notices are shown): " + e.Message); }
            try
            {
                var draw = host.AddComponent<NoticeDraw>();
                draw.enabled = false;
                host.AddComponent<NoticeWatch>().Draw = draw;
            }
            catch (Exception e) { var l = Plugin.Log; if (l != null) l.LogError("[notice] could not start (no notices this session): " + e.Message); }
        }
    }

    /// <summary>Once-per-key queue: pending (FIFO, capped) and up to MaxVisible visible notices with their age. No Unity type;
    /// Offer is thread-safe, Pump and the readers are for one (the main) thread. The display clock advances by the frame time,
    /// capped per frame, so a loading hitch does not use up a notice's 4 s unseen.</summary>
    internal sealed class NoticeQueue
    {
        public const float Duration = 4f, FadeIn = 0.15f, FadeOut = 1f, MaxStep = 0.1f;
        public const int MaxVisible = 4, MaxPending = 32, MaxText = 240;

        private readonly object gate = new object();
        private readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        private readonly Queue<string> pending = new Queue<string>();
        private readonly string[] text = new string[MaxVisible];
        private readonly float[] age = new float[MaxVisible];
        private readonly int[] id = new int[MaxVisible];
        private int visible, nextId;
        private volatile int work;   // pending + visible: read without the lock by NoticeWatch.Update

        /// <summary>Something is pending or visible.</summary>
        public bool HasWork => work > 0;
        public int Visible => visible;
        public int Pending { get { lock (gate) return pending.Count; } }

        /// <summary>true = key seen for the first time (show = queue it). false = key empty, already seen, or text empty.</summary>
        public bool Offer(string key, string text, bool show = true)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(text)) return false;
            lock (gate)
            {
                if (!seen.Add(key)) return false;
                if (show && pending.Count < MaxPending)
                {
                    pending.Enqueue(text.Length > MaxText ? text.Substring(0, MaxText - 3) + "..." : text);
                    work = pending.Count + visible;
                }
                return true;
            }
        }

        /// <summary>Main thread, once per frame while HasWork: ages the visible notices by dt (capped), drops the expired ones
        /// (order kept) and moves pending ones into free slots. Allocates nothing.</summary>
        public void Pump(float dt)
        {
            if (!(dt > 0f)) dt = 0f; else if (dt > MaxStep) dt = MaxStep;
            lock (gate)
            {
                int w = 0;
                for (int r = 0; r < visible; r++)
                {
                    float a = age[r] + dt;
                    if (a >= Duration) continue;
                    text[w] = text[r]; age[w] = a; id[w] = id[r]; w++;
                }
                for (int i = w; i < visible; i++) text[i] = null;
                visible = w;
                while (visible < MaxVisible && pending.Count > 0)
                {
                    text[visible] = pending.Dequeue(); age[visible] = 0f; id[visible] = ++nextId; visible++;
                }
                work = pending.Count + visible;
            }
        }

        /// <summary>Drops what is pending and visible (the keys stay seen).</summary>
        public void Clear()
        {
            lock (gate)
            {
                pending.Clear();
                for (int i = 0; i < visible; i++) text[i] = null;
                visible = 0; work = 0;
            }
        }

        public string Text(int i) => text[i];
        /// <summary>Unique per shown notice (the drawer re-measures a slot when it changes).</summary>
        public int Id(int i) => id[i];
        public float Alpha(int i)
        {
            float a = age[i];
            float v = Math.Min(1f, Math.Min(a / FadeIn, (Duration - a) / FadeOut));
            return v < 0f ? 0f : v;
        }
    }

    /// <summary>Always enabled; one volatile read per frame while idle. Runs the queue and switches the drawer on and off.</summary>
    internal sealed class NoticeWatch : MonoBehaviour
    {
        internal NoticeDraw Draw;   // added disabled by Notices.Init
        private bool _on;

        private void Update()
        {
            NoticeQueue q = Notices.Queue;
            if (!q.HasWork) { if (_on) SetDraw(false); return; }
            try
            {
                if (Notices.Show != null && !Notices.Show.Value) { q.Clear(); SetDraw(false); return; }
                q.Pump(Time.unscaledDeltaTime);
                SetDraw(q.Visible > 0);
            }
            catch (Exception) { q.Clear(); }
        }

        private void SetDraw(bool on)
        {
            if (on == _on) return;
            _on = on;
            if (Draw != null) Draw.enabled = on;
        }
    }

    /// <summary>Enabled only while a notice is visible. White bold text with a shadow on a dark half-transparent box: readable
    /// over bright and dark scenes.</summary>
    internal sealed class NoticeDraw : MonoBehaviour
    {
        private static GUIStyle _style, _shadow;
        private static Texture2D _bg;
        private readonly GUIContent[] _content = new GUIContent[NoticeQueue.MaxVisible];
        private readonly int[] _measuredId = new int[NoticeQueue.MaxVisible];
        private readonly Vector2[] _size = new Vector2[NoticeQueue.MaxVisible];
        private int _font = -1, _screenW = -1;
        private bool _broken;

        private void Awake()
        {
            useGUILayout = false;   // GUI.* only: no per-frame GUILayout pass
            for (int i = 0; i < _content.Length; i++) _content[i] = new GUIContent();
        }

        private void OnGUI()
        {
            if (_broken || Event.current.type != EventType.Repaint) return;
            try { DrawAll(); }
            catch (Exception e)
            {
                _broken = true;   // never spam: one log line, then this session draws no notices
                var l = Plugin.Log; if (l != null) l.LogError("[notice] drawing failed (no more notices this session): " + e.Message);
            }
        }

        private void DrawAll()
        {
            NoticeQueue q = Notices.Queue;
            int n = q.Visible;
            if (n == 0) return;
            EnsureStyles();
            int size = Mathf.Clamp(Screen.height / 54, 13, 36);
            if (size != _font || Screen.width != _screenW)
            {
                _font = size; _screenW = Screen.width;
                _style.fontSize = _shadow.fontSize = size;
                for (int i = 0; i < _measuredId.Length; i++) _measuredId[i] = 0;
            }
            float pad = size * 0.6f, gap = size * 0.35f, margin = size * 1.2f, maxW = Screen.width * 0.6f;
            NoticePosition pos = Notices.Position != null ? Notices.Position.Value : NoticePosition.TopCentre;
            bool bottom = pos == NoticePosition.BottomLeft || pos == NoticePosition.BottomRight;
            float y = bottom ? Screen.height - margin : (pos == NoticePosition.TopCentre ? Screen.height * 0.12f : margin);
            Color old = GUI.color;
            for (int i = 0; i < n; i++)
            {
                if (_measuredId[i] != q.Id(i))
                {
                    _measuredId[i] = q.Id(i);
                    _content[i].text = q.Text(i);
                    Vector2 s = _style.CalcSize(_content[i]);
                    if (s.x > maxW) s = new Vector2(maxW, _style.CalcHeight(_content[i], maxW));
                    _size[i] = s;
                }
                float w = _size[i].x + 2 * pad, h = _size[i].y + pad;
                float x = pos == NoticePosition.TopCentre ? (Screen.width - w) * 0.5f
                        : (pos == NoticePosition.TopLeft || pos == NoticePosition.BottomLeft) ? margin : Screen.width - margin - w;
                if (bottom) y -= h;
                var box = new Rect(x, y, w, h);
                var r = new Rect(x + pad, y + pad * 0.5f, _size[i].x, _size[i].y);
                GUI.color = new Color(1f, 1f, 1f, q.Alpha(i));
                GUI.DrawTexture(box, _bg);
                GUI.Label(new Rect(r.x + 1.5f, r.y + 1.5f, r.width, r.height), _content[i], _shadow);
                GUI.Label(r, _content[i], _style);
                y = bottom ? y - gap : y + h + gap;
            }
            GUI.color = old;
        }

        private static void EnsureStyles()
        {
            if (_style == null)
            {
                _style = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.UpperLeft, fontStyle = FontStyle.Bold, richText = false, wordWrap = true };
                _style.normal.textColor = Color.white;
                _shadow = new GUIStyle(_style);
                _shadow.normal.textColor = new Color(0f, 0f, 0f, 0.9f);
            }
            if (_bg == null)   // Unity null: also after an unload
            {
                _bg = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
                _bg.SetPixel(0, 0, new Color(0f, 0f, 0f, 0.62f));
                _bg.Apply();
            }
        }
    }
}
