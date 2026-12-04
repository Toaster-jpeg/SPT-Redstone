// RtHitch: main-thread time probe for the plugin's own per-frame work.
//
// Answers "is a slow frame ours?": every timed section adds its time to the current frame. When a frame takes 50 ms or more
// (Time.unscaledDeltaTime, read one frame later), one [hitch] line says how much of it was this plugin and which section was
// the largest. A single section of 5 ms or more is logged on its own. The [stats] line gets the window's largest section.
// Costs two Stopwatch reads per section; allocates only when it logs (rate-limited).
// 1.4: the [stats] line also gets window MEANS (the maxima alone could not give a raid's averages):
//   plugin_frame_mean_ms (this plugin's timed main-thread work per frame), plugin_top (the 5 sections with the most time,
//   name:mean ms per frame), and from the stats polls (4 per second, frame-weighted): gpu_total_mean_ms (ray tracing's D3D12
//   total per traced frame), fsr_gpu_mean_ms (the main FSR 4 dispatch per upscaled frame), scope_gpu_mean_ms (view 1 total +
//   the scope's FSR 4 dispatch per scope frame), ours_gpu_mean_ms (all of them per frame of the window), scope_frames and
//   scope_lens_off_frames (RtScopeLens), prerender_max_ms / prerender_max_part (RtCamera: the window's slowest prerender and
//   its largest part). "-" = nothing of that kind ran in the window.
using System;
using System.Diagnostics;
using UnityEngine;

namespace ToastRT
{
    /// <summary>Limits a whole-scene search (FindObjectsOfType walks every object: about 45 ms on a raid map) to a few tries per
    /// camera. A new raid or the hideout brings a new FPS camera, so each place gets its own tries; in between, no searches.</summary>
    internal sealed class SearchGate
    {
        private Camera _cam;
        private int _tries;
        private float _next;
        private readonly int _max;
        private readonly float _spacing;
        internal SearchGate(int maxTries, float spacingS) { _max = maxTries; _spacing = spacingS; }
        internal bool Allow(Camera cam, float now)
        {
            if (!ReferenceEquals(cam, _cam)) { _cam = cam; _tries = 0; _next = 0f; }
            if (_tries >= _max || now < _next) return false;
            _tries++; _next = now + _spacing;
            return true;
        }
    }

    internal static class RtHitch
    {
        private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;
        private const double SectionLogMs = 5.0, FrameLogMs = 50.0;
        private const int MaxLines = 200;

        private static int _frame = -1, _lines, _gcAtFrame;
        private static long _frameTicks, _frameMaxTicks, _prevTicks, _prevMaxTicks;
        private static string _frameMaxName = "", _prevMaxName = "";
        private static long _winMaxTicks, _winFrameMaxTicks;
        private static string _winMaxName = "";
        private static int _winSlow, _winSlowOurs;
        private static float _lastLog;

        // window means (reset by AppendStats)
        private const int MaxSections = 24, TopSections = 5;
        private static readonly string[] _secName = new string[MaxSections];
        private static readonly long[] _secTicks = new long[MaxSections];
        private static readonly int[] _top = new int[TopSections];
        private static int _secN, _winFrames;
        private static long _winSumTicks;
        private static float _lastPoll = -1f;
        private static int _pollFrame = -1;
        private static uint _rtFramesSeen, _scopeFramesSeen;
        private static int _scopeFsrSeen;
        private static double _rtSum, _fsrSum, _scopeSum;     // GPU ms x frames
        private static long _rtN, _fsrN, _scopeN;

        internal static long Begin() => Stopwatch.GetTimestamp();

        internal static void End(long t0, string name)
        {
            long d = Stopwatch.GetTimestamp() - t0;
            Roll();
            _frameTicks += d;
            if (d > _frameMaxTicks) { _frameMaxTicks = d; _frameMaxName = name; }
            if (d > _winMaxTicks) { _winMaxTicks = d; _winMaxName = name; }
            AddSection(name, d);
            double ms = d * TickMs;
            if (ms >= SectionLogMs && _lines < MaxLines)
            {
                _lines++;
                int gcs = System.GC.CollectionCount(0) - _gcAtFrame;   // a garbage collection in this frame (before or in the section)
                RtModule.Log("[hitch] section " + name + " took " + ms.ToString("F1") + " ms (frame " + Time.frameCount + ")"
                             + (gcs > 0 ? "; " + gcs + " garbage collection(s) in this frame so far" : ""));
            }
        }

        /// <summary>Once per frame, first thing in RtModule.Update: judges the previous frame.</summary>
        internal static void FrameStart()
        {
            Roll();
            _winFrames++;   // frames of the [stats] window (the means' denominator)
            float dt = Time.unscaledDeltaTime * 1000f;
            if (dt < FrameLogMs || Time.frameCount < 10) return;
            double ours = _prevTicks * TickMs;
            _winSlow++;
            if (ours >= dt * 0.25) _winSlowOurs++;
            float now = Time.unscaledTime;
            if (_lines >= MaxLines || now - _lastLog < 0.5f) return;
            _lastLog = now; _lines++;
            RtModule.Log("[hitch] frame " + (Time.frameCount - 1) + " took " + dt.ToString("F1") + " ms; this plugin's main-thread work in it "
                         + ours.ToString("F2") + " ms (largest: " + (_prevMaxName.Length > 0 ? _prevMaxName + " " + (_prevMaxTicks * TickMs).ToString("F2") + " ms" : "none")
                         + ")" + (ours < dt * 0.25 ? " -> not this plugin" : " -> this plugin"));
        }

        private static void Roll()
        {
            int f = Time.frameCount;
            if (f == _frame) return;
            if (_frameTicks > _winFrameMaxTicks) _winFrameMaxTicks = _frameTicks;
            _winSumTicks += _frameTicks;
            _prevTicks = _frameTicks; _prevMaxTicks = _frameMaxTicks; _prevMaxName = _frameMaxName;
            _frameTicks = 0; _frameMaxTicks = 0; _frameMaxName = "";
            _frame = f;
            _gcAtFrame = System.GC.CollectionCount(0);
        }

        // Per-section window sums. Section names are string literals (one instance each): a reference compare finds
        // them; an equal string from elsewhere still lands in the same row. No allocation.
        private static void AddSection(string name, long d)
        {
            for (int i = 0; i < _secN; i++)
                if (ReferenceEquals(_secName[i], name)) { _secTicks[i] += d; return; }
            for (int i = 0; i < _secN; i++)
                if (string.Equals(_secName[i], name)) { _secTicks[i] += d; return; }
            if (_secN < MaxSections) { _secName[_secN] = name; _secTicks[_secN] = d; _secN++; }
        }

        /// <summary>Every frame (RtModule.Update, after RtHost.Tick): on a new stats poll (4 per second) adds the GPU
        /// times since the previous poll, weighted by the frames each covers. Reads only what the polls already copied.</summary>
        internal static void SampleGpu()
        {
            float poll = RtOverlayInfo.LastPoll;
            if (poll == _lastPoll) return;
            int f = Time.frameCount;
            int df = _pollFrame < 0 ? 0 : f - _pollFrame;
            bool first = _lastPoll < 0f;
            _lastPoll = poll; _pollFrame = f;

            RtStats s = RtOverlayInfo.Stats;   // struct copy (array references): no allocation
            uint rf = s.framesRendered;
            float rt = s.gpuMsAvg != null && s.gpuMsAvg.Length > 7 ? s.gpuMsAvg[7] : -1f;   // RT_STAGE_D3D12_TOTAL
            uint drf = rf >= _rtFramesSeen ? rf - _rtFramesSeen : 0u;
            _rtFramesSeen = rf;
            if (!first && rt >= 0f && drf > 0u && drf < 100000u) { _rtSum += rt * (double)drf; _rtN += drf; }

            // the main FSR 4 dispatch: FsrBackend's latest mean, for the frames since the last poll while FSR 4 upscaled
            if (!first && df > 0 && RtOverlayInfo.FsrRunning && RtOverlayInfo.FsrDispatchMs >= 0f) { _fsrSum += RtOverlayInfo.FsrDispatchMs * (double)df; _fsrN += df; }

            // the scope: view 1 (its own frame counter and 60-frame mean) + the scope's FSR 4 dispatch (frames it took)
            RtViewStats v = RtScope.Stats;
            uint sf = v.framesRendered;
            float sv = v.gpuMsAvg != null && v.gpuMsAvg.Length > 7 ? v.gpuMsAvg[7] : -1f;
            uint dsf = sf >= _scopeFramesSeen ? sf - _scopeFramesSeen : 0u;
            _scopeFramesSeen = sf;
            int fsf = Redstone.Fsr.ScopeFsr.Frames;
            int dfs = fsf >= _scopeFsrSeen ? fsf - _scopeFsrSeen : 0;
            _scopeFsrSeen = fsf;
            if (first) return;
            float sfsr = Redstone.Fsr.ScopeFsr.GpuMs;
            if (sv >= 0f && dsf > 0u && dsf < 100000u) _scopeSum += sv * (double)dsf;
            if (sfsr > 0f && dfs > 0) _scopeSum += sfsr * (double)dfs;
            long scopeFrames = Math.Max((long)(dsf < 100000u ? dsf : 0u), dfs);
            _scopeN += scopeFrames;
        }

        /// <summary>[stats] fields for the window, then reset.</summary>
        internal static void AppendStats(System.Text.StringBuilder sb)
        {
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            sb.Append(" plugin_frame_max_ms=").Append((_winFrameMaxTicks * TickMs).ToString("F2", inv))
              .Append(" plugin_section_max_ms=").Append((_winMaxTicks * TickMs).ToString("F2", inv))
              .Append(" plugin_section_max=").Append(_winMaxName.Length > 0 ? _winMaxName : "-")
              .Append(" slow_frames=").Append(_winSlow).Append(" slow_frames_ours=").Append(_winSlowOurs);
            _winMaxTicks = 0; _winFrameMaxTicks = 0; _winMaxName = ""; _winSlow = 0; _winSlowOurs = 0;

            // window means
            int frames = _winFrames;
            sb.Append(" plugin_frame_mean_ms=").Append(frames > 0 ? (_winSumTicks * TickMs / frames).ToString("F3", inv) : "-");
            sb.Append(" plugin_top=");
            int nTop = TopIndices(_secTicks, _secN, _top);
            if (nTop == 0 || frames <= 0) sb.Append('-');
            for (int k = 0; k < nTop && frames > 0; k++)
                sb.Append(k == 0 ? "" : ",").Append(_secName[_top[k]]).Append(':').Append((_secTicks[_top[k]] * TickMs / frames).ToString("F3", inv));
            sb.Append(" gpu_total_mean_ms=").Append(_rtN > 0 ? (_rtSum / _rtN).ToString("F2", inv) : "-")
              .Append(" fsr_gpu_mean_ms=").Append(_fsrN > 0 ? (_fsrSum / _fsrN).ToString("F2", inv) : "-")
              .Append(" scope_gpu_mean_ms=").Append(_scopeN > 0 ? (_scopeSum / _scopeN).ToString("F2", inv) : "-")
              .Append(" ours_gpu_mean_ms=").Append(frames > 0 && (_rtN > 0 || _fsrN > 0 || _scopeN > 0)
                                                       ? ((_rtSum + _fsrSum + _scopeSum) / frames).ToString("F2", inv) : "-")
              .Append(" scope_frames=").Append(_scopeN)
              .Append(" scope_lens_off_frames=").Append(RtScopeLens.SkippedFrames);
            RtCamera.AppendPreStats(sb);   // prerender_max_ms / prerender_max_part: the slowest camera.prerender of the window, split
            _winFrames = 0; _winSumTicks = 0;
            for (int i = 0; i < _secN; i++) _secTicks[i] = 0;
            _rtSum = _fsrSum = _scopeSum = 0.0; _rtN = _fsrN = _scopeN = 0;
            RtScopeLens.SkippedFrames = 0;
        }

        /// <summary>Pure (offline test): the indices of the largest non-zero values of v[0..n), largest first, into top;
        /// returns how many (at most top.Length).</summary>
        internal static int TopIndices(long[] v, int n, int[] top)
        {
            int m = 0;
            for (int i = 0; i < n; i++)
            {
                if (v[i] <= 0) continue;
                int at = m < top.Length ? m : top.Length;
                while (at > 0 && v[top[at - 1]] < v[i]) at--;
                if (at >= top.Length) continue;
                int last = m < top.Length ? m : top.Length - 1;
                for (int k = last; k > at; k--) top[k] = top[k - 1];
                top[at] = i;
                if (m < top.Length) m++;
            }
            return m;
        }

        /// <summary>New raid: the per-raid line budget starts again.</summary>
        internal static void ResetRaid() { _lines = 0; RtScopeLens.ResetRaid(); }
    }
}
