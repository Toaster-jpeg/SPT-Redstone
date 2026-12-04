// RtSrcTracers.cs - tracer rounds as short moving tube lights (1.4). The game draws a tracer as an HDR
// vertex-coloured mesh and gives it no Light (TracersLight), so it lights nothing. Here the head of each
// tracer becomes one RT_LIGHT_TUBE row of kind Tracer in the dynamic-light registry (bounce light only, like the lamps).
//
// Hook: postfix TracersLight.CreateShotTracer(Shot shot, Vector3 p0, Vector3 p1). TracersLight.Update rebuilds its tracer list every
// frame: for each live tracer shot it calls CreateShotTracer with the last two points of the shot's path (p1 = the head) after
// setting TracersLight.Color = the ammo's tracer colour (HDR, up to 2: red (2, 0.235, 0.235), green (0.457, 1.5, 0.507)). The game's
// mesh runs from p1 back along the flight direction by speed = velocity x _speedModifier (0.005: about 4 m at 800 m/s); its alpha is
// _colorAlphaCurve(time since shot / _maxFlyingTime). Grenade tracers (CreateGrenadeTracer, 0.25 s) are left out.
// Row: a tube on the last min(speed, MaxLength) metres of the mesh (short: the head only), radius Radius, range Range; colour = the
// tracer colour divided by its largest channel (gamma), intensity = largest channel x alpha x Scale.
// Budget: at most MaxTracers tubes at a time (the nearest to the camera win), inside the registry's "Dynamic lights per frame" and
// the shared 256-row budget (the kind has priority 0.5, below every other dynamic kind). Rows are Instant (never faded): a tracer
// not drawn this frame leaves the ring on this frame (Tick, from the registry's frame step, frees every entry not refreshed by
// this frame's Update).
// Setting "Tracers as light" (RT: 6. Lamps, default on; the Quality preset turns it off at Low, on from Medium up), applies live; off frees every tube.
// Cost: per tracer per frame a linear search over MaxTracers entries and two registry calls; nothing allocates after start-up.
// Pure parts (Shape, Track, Sweep) are covered by test/Lights14Test.cs.
using System;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    internal static class RtSrcTracers
    {
        internal const int MaxTracers = 8;
        internal const float MaxLength = 3f, MinLength = 0.25f, Radius = 0.02f, Range = 3f, Scale = 0.75f;

        private struct Entry { public object key; public int handle, stamp; public float d2; }
        private static readonly Entry[] _e = new Entry[MaxTracers];
        private static int _n;
        internal static int Count => _n;

        // stats (one log line every 10 s while tracers fly)
        private static int _stSeen, _stLeftOut, _stRegistered;
        private static float _nextStats;

        // ============================================================================================ pure core (offline tests)
        /// <summary>The tube of one tracer: head p1, flight direction p1 - p0, the game's mesh length `speed` clamped to
        /// [MinLength, MaxLength]; colour = hdr / max channel, intensity = max channel x clamp01(alpha) x Scale. False = no light.</summary>
        internal static bool Shape(Vector3 p0, Vector3 p1, float speed, Color hdr, float alpha, out Vector3 center, out Vector3 axis,
                                   out float halfLen, out Color gamma, out float intensity)
        {
            center = p1; axis = Vector3.forward; halfLen = 0f; gamma = Color.black; intensity = 0f;
            Vector3 d = p1 - p0;
            float m = d.magnitude;
            float mx = Mathf.Max(hdr.r, Mathf.Max(hdr.g, hdr.b));
            float a = Mathf.Clamp01(alpha);
            if (!(m > 1e-4f) || !(mx > 0f) || !(a > 0f)) return false;
            axis = d / m;
            float len = Mathf.Clamp(float.IsNaN(speed) ? MinLength : speed, MinLength, MaxLength);
            halfLen = 0.5f * len;
            center = p1 - axis * halfLen;
            gamma = new Color(Mathf.Max(hdr.r, 0f) / mx, Mathf.Max(hdr.g, 0f) / mx, Mathf.Max(hdr.b, 0f) / mx, 1f);
            intensity = mx * a * Scale;
            return true;
        }

        /// <summary>One tracer seen on `frame` at squared camera distance d2: its entry (kept or new). Full: the farthest entry is
        /// replaced when this one is nearer (its tube freed); -1 = left out.</summary>
        internal static int Track(object key, int frame, float d2)
        {
            for (int i = 0; i < _n; i++)
                if (ReferenceEquals(_e[i].key, key)) { _e[i].stamp = frame; _e[i].d2 = d2; return i; }
            int k;
            if (_n < MaxTracers) k = _n++;
            else
            {
                k = 0;   // an entry not seen yet this frame counts as farthest (its tracer may have ended)
                for (int i = 1; i < _n; i++) if (Far(i, frame) > Far(k, frame)) k = i;
                if (!(d2 < Far(k, frame))) return -1;
                RtDynamicLights.Unregister(_e[k].handle);
            }
            _e[k] = new Entry { key = key, handle = 0, stamp = frame, d2 = d2 };
            return k;
        }

        private static float Far(int i, int frame) => _e[i].stamp == frame ? _e[i].d2 : float.MaxValue;

        /// <summary>The tube of entry `slot` (registered on first use, or again after the registry's raid-end Clear).</summary>
        internal static bool Apply(int slot, Vector3 center, Vector3 axis, float halfLen, Color gamma, float intensity)
        {
            if (slot < 0 || slot >= _n) return false;
            ref Entry e = ref _e[slot];
            if (!RtDynamicLights.IsValid(e.handle)) { e.handle = RtDynamicLights.RegisterManual(RtDynKind.Tracer, null); if (e.handle != 0) _stRegistered++; }
            if (e.handle == 0) return false;
            RtDynamicLights.SetManualTube(e.handle, center, axis, halfLen, Radius);
            return RtDynamicLights.SetManual(e.handle, center, gamma, intensity, Range, true);
        }

        /// <summary>Frees every entry not seen on `frame` (the tracer ended, or TracersLight did not run). Returns how many.</summary>
        internal static int Sweep(int frame)
        {
            int o = 0, gone = 0;
            for (int i = 0; i < _n; i++)
            {
                if (_e[i].stamp != frame) { RtDynamicLights.Unregister(_e[i].handle); gone++; continue; }
                _e[o++] = _e[i];
            }
            for (int i = o; i < _n; i++) _e[i] = default(Entry);
            _n = o;
            return gone;
        }

        /// <summary>Setting off / raid end: every tube freed.</summary>
        internal static int DropAll()
        {
            int n = _n;
            for (int i = 0; i < _n; i++) { RtDynamicLights.Unregister(_e[i].handle); _e[i] = default(Entry); }
            _n = 0;
            return n;
        }

        /// <summary>Offline test (test/Lights14Test.cs, Mono, no Unity): MaxTracers moving tracers for `frames` frames through Track +
        /// Apply + Sweep + the registry's Update + SelectCore. Returns the bytes allocated after a 50-frame warm-up and the ms per frame.</summary>
        internal static string OfflineBench(int frames)
        {
            var desc = new RtLightDesc[RtNative.MaxLights];
            var keys = new object[MaxTracers];
            for (int i = 0; i < MaxTracers; i++) keys[i] = new object();
            int f0 = RtDynamicLights.FrameNow;
            long a0 = 0, t0 = 0;
            for (int f = 1; f <= frames + 50; f++)
            {
                if (f == 51) { a0 = GC.GetAllocatedBytesForCurrentThread(); t0 = System.Diagnostics.Stopwatch.GetTimestamp(); }
                for (int i = 0; i < MaxTracers; i++)
                {
                    int slot = Track(keys[i], f0 + f, 4f + i);
                    Apply(slot, new Vector3(0f, 1f, f * 0.1f + i), Vector3.forward, 1.5f, new Color(1f, 0.12f, 0.12f), 1.5f);
                }
                Sweep(f0 + f);
                RtDynamicLights.Update(f0 + f, f * 0.016f, Vector3.zero, 60f);
                RtDynamicLights.SelectCore(Vector3.zero, 60f, 16, 0.05f, desc, 0, RtNative.MaxLights - RtDynamicLights.MaxHints);
                RtDynamicLights.HintsCore(desc, 0, RtNative.MaxLights, 1.5f);
            }
            long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - t0, alloc = GC.GetAllocatedBytesForCurrentThread() - a0;
            DropAll();
            return "alloc=" + alloc + " ms=" + (ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / frames).ToString("0.00000", System.Globalization.CultureInfo.InvariantCulture);
        }

        // ============================================================================================ Unity side
        private static bool _ok, _errLogged, _settingHooked;

        internal static void Install(Harmony h, Action<string> warn)
        {
            try
            {
                var m = AccessTools.DeclaredMethod(typeof(TracersLight), nameof(TracersLight.CreateShotTracer),
                                                   new[] { typeof(EFT.Ballistics.Shot), typeof(Vector3), typeof(Vector3) });
                if (m == null) throw new MissingMethodException("TracersLight.CreateShotTracer(Shot, Vector3, Vector3)");
                h.Patch(m, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtSrcTracers), nameof(ShotTracerPostfix))));
                _ok = true;
                RtModule.Log("[tracers] postfix on TracersLight.CreateShotTracer installed (up to " + MaxTracers + " tubes of " + MaxLength.ToString("0.#")
                             + " m); \"Tracers as light\" " + (On ? "on" : "off"));
            }
            catch (Exception e) { warn?.Invoke("[tracers] postfix not installed (" + e.Message + "): tracers add no light"); }
            if (!_settingHooked && RtLampsConfig.Tracers != null)
            {
                _settingHooked = true;
                RtLampsConfig.Tracers.SettingChanged += (_, __) => { try { if (!On) RtModule.Log("[tracers] off: " + DropAll() + " tracer tubes freed"); } catch (Exception) { } };
            }
        }

        private static bool On => RtLampsConfig.Tracers != null && RtLampsConfig.Tracers.Value;
        private static bool Live() => _ok && On && RtModule.Up && RtModule.AbActive && RtFrame.Drawing && RtFrame.B(RtDynamicLights.Enabled, true);

        private static void ShotTracerPostfix(TracersLight __instance, EFT.Ballistics.Shot shot, Vector3 p0, Vector3 p1)
        {
            try
            {
                if (__instance == null || shot == null || !Live()) return;
                _stSeen++;
                Camera cam = RtFrame.Cam;
                Vector3 cp = cam != null ? cam.transform.position : p1;
                float reach = RtFrame.F(RtLampsConfig.LampRange, 60f) + Range + MaxLength;
                float d2 = (p1 - cp).sqrMagnitude;
                if (d2 > reach * reach) { _stLeftOut++; return; }
                float t = __instance._maxFlyingTime > 0f ? shot.GetTimeSinceShot / __instance._maxFlyingTime : 0f;
                float alpha = __instance.Color.a * (__instance._colorAlphaCurve != null ? __instance._colorAlphaCurve.Evaluate(t) : 1f);
                float speed = shot.VelocityMagnitude * __instance._speedModifier;
                if (!Shape(p0, p1, speed, __instance.Color, alpha, out Vector3 c, out Vector3 ax, out float hl, out Color g, out float I)) return;
                int slot = Track(shot, Time.frameCount, d2);
                if (slot < 0) { _stLeftOut++; return; }
                Apply(slot, c, ax, hl, g, I);
                Stats();
            }
            catch (Exception x)
            {
                if (!_errLogged) { _errLogged = true; RtModule.Log("[tracers] error in the CreateShotTracer postfix (ignored, logged once): " + x); }
            }
        }

        /// <summary>RtDynamicLights.Frame (once per drawn frame, before the registry reads its slots): tracers not drawn this frame
        /// leave the ring now.</summary>
        internal static void Tick()
        {
            if (_n == 0) return;
            if (!On) { DropAll(); return; }
            Sweep(Time.frameCount);
        }

        private static void Stats()
        {
            float now = Time.unscaledTime;
            if (_nextStats == 0f) { _nextStats = now + 10f; return; }
            if (now < _nextStats) return;
            _nextStats = now + 10f;
            RtModule.Log("[tracers] 10 s: " + _stSeen + " tracer frames seen, " + _stLeftOut + " left out (too far or more than " + MaxTracers
                         + " at once), " + _stRegistered + " tubes started; " + _n + " live now");
            _stSeen = _stLeftOut = _stRegistered = 0;
        }
    }
}
