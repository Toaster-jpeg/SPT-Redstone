// The overlay's pure parts (no Unity, no BepInEx): frame times over the last 5 s, a rolling ratio over the last 30
// one-second samples, the corner placement and the short form of a status text. Fixed arrays only: nothing is allocated
// after construction (Add / Read run every frame while the overlay is shown). test/OverlayCoreTest.cs runs them.
using System;

namespace Redstone
{
    public enum OverlayCorner { TopLeft, TopRight, BottomLeft, BottomRight }

    /// <summary>Frame times in one-second buckets: the current second and the 4 before it (about 5 s).</summary>
    internal sealed class FrameWindow
    {
        internal const int Seconds = 5;
        private readonly long[] _sec = new long[Seconds];
        private readonly double[] _sum = new double[Seconds];
        private readonly float[] _max = new float[Seconds];
        private readonly int[] _count = new int[Seconds];

        internal FrameWindow() { Reset(); }

        internal void Reset()
        {
            for (int i = 0; i < Seconds; i++) { _sec[i] = long.MinValue; _sum[i] = 0; _max[i] = 0f; _count[i] = 0; }
        }

        /// <summary>now = realtime in seconds, dt = this frame's unscaled time in seconds (ignored unless finite and > 0).</summary>
        internal void Add(float now, float dt)
        {
            if (!(dt > 0f) || float.IsInfinity(dt) || float.IsNaN(now)) return;
            long s = (long)Math.Floor(now);
            int i = (int)(((s % Seconds) + Seconds) % Seconds);
            if (_sec[i] != s) { _sec[i] = s; _sum[i] = 0; _max[i] = 0f; _count[i] = 0; }
            _count[i]++;
            _sum[i] += dt;
            if (dt > _max[i]) _max[i] = dt;
        }

        /// <summary>false = no frame in the window. fps = frames / time, avgMs = mean frame ms, worstMs = longest frame ms.</summary>
        internal bool Read(float now, out float fps, out float avgMs, out float worstMs)
        {
            fps = avgMs = worstMs = 0f;
            long s = (long)Math.Floor(now);
            int frames = 0; double total = 0; float worst = 0f;
            for (int i = 0; i < Seconds; i++)
            {
                if (_sec[i] > s || _sec[i] <= s - Seconds) continue;   // stale (or a clock step back)
                frames += _count[i]; total += _sum[i]; if (_max[i] > worst) worst = _max[i];
            }
            if (frames == 0 || total <= 0) return false;
            fps = (float)(frames / total);
            avgMs = (float)(total * 1000.0 / frames);
            worstMs = worst * 1000f;
            return true;
        }
    }

    /// <summary>Sum of a numerator over the sum of a denominator across the last N samples (one sample per second).</summary>
    internal sealed class RollingRatio
    {
        private readonly double[] _num, _den;
        private int _next, _filled;

        internal RollingRatio(int samples) { _num = new double[samples]; _den = new double[samples]; }

        internal int Samples => _filled;

        internal void Clear() { _next = 0; _filled = 0; for (int i = 0; i < _num.Length; i++) _num[i] = _den[i] = 0; }

        internal void Add(double num, double den)
        {
            if (double.IsNaN(num) || double.IsNaN(den) || num < 0 || den < 0) { num = 0; den = 0; }
            _num[_next] = num; _den[_next] = den;
            _next = (_next + 1) % _num.Length;
            if (_filled < _num.Length) _filled++;
        }

        /// <summary>Σnum / Σden over the samples held; -1 when Σden is 0 (nothing to divide).</summary>
        internal double Ratio
        {
            get
            {
                double n = 0, d = 0;
                for (int i = 0; i < _filled; i++) { n += _num[i]; d += _den[i]; }
                return d > 0 ? n / d : -1;
            }
        }
    }

    internal static class OverlayText
    {
        /// <summary>One line, at most max characters (cut with "..."); null/empty = "?".</summary>
        internal static string Compact(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "?";
            if (s.IndexOf('\n') >= 0) s = s.Replace('\n', ' ');
            if (max < 4) max = 4;
            return s.Length <= max ? s : s.Substring(0, max - 3) + "...";
        }

        /// <summary>Top-left position of a w x h box in the given corner of a screen, margin pixels from its edges.</summary>
        internal static void Place(OverlayCorner c, float screenW, float screenH, float w, float h, float margin, out float x, out float y)
        {
            bool right = c == OverlayCorner.TopRight || c == OverlayCorner.BottomRight;
            bool bottom = c == OverlayCorner.BottomLeft || c == OverlayCorner.BottomRight;
            x = right ? Math.Max(0f, screenW - w - margin) : margin;
            y = bottom ? Math.Max(0f, screenH - h - margin) : margin;
        }
    }
}
