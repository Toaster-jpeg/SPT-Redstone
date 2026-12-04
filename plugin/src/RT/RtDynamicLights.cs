// RtDynamicLights.cs - the per-frame dynamic-light registry. Muzzle flashes, explosions, flares, fires, tactical devices,
// vehicle lights and switchable lamps that appear after the raid start: anything the one-time lamp gather of RtLamps cannot
// see. Sources register a UnityEngine.Light (read every frame) or a "manual" light (the caller sets its state, or Spawn: a
// timed light that frees itself). RtLamps.Select merges the selected dynamic lights into the same light ring as the static
// lamps (bounce light only, like the lamps: the game draws their direct light).
//
// API for the light sources (main thread only; O(1); no allocation except when the slot pool grows, x2, up to 4096):
//   int  Register(Light light, RtDynKind kind, object owner = null, float scale = 1f)  -> handle (> 0), 0 = refused (null light /
//        pool full). Idempotent per Light (the same handle; kind / owner / scale updated). The Light's enabled state, transform,
//        colour, intensity, range and spot angles are read every frame; a destroyed Light (Unity-null) or a destroyed Unity owner
//        unregisters itself. A Light with a CullingLightObject (tactical lights, flares) is read unculled: getMaxIntensityFinal() x
//        IntensityMultiplier (the CLO writes 0 into light.intensity while it thinks the light is invisible). pinned = the local
//        player's own lights (never evicted by the top-N; also SetPinned).
//   bool Unregister(int handle) / bool Unregister(Light light) / int UnregisterOwner(object owner) (O(active), e.g. a player died)
//   int  RegisterManual(RtDynKind kind, object owner = null)                -> handle of a light the caller drives:
//   bool SetManual(int handle, Vector3 pos, Color colorGamma, float intensity, float range, bool on)
//   bool SetManualSpot(int handle, Vector3 dir, float spotAngle, float innerSpotAngle)   (spot; spotAngle <= 0 = point again)
//   int  Spawn(RtDynKind kind, Vector3 pos, Color colorGamma, float intensity, float range, int frames, float seconds = 0f)
//        -> a timed manual light, on for `frames` rendered frames (and / or `seconds`), then freed
//   int  SpawnShaped(RtDynKind kind, Vector3 pos, Color colorGamma, float peakIntensity, float range, float lifeSeconds,
//                    float rise = 0.046f, float fall = 0.267f, AnimationCurve curve = null)
//        -> a synthetic light with no Unity Light (explosions: particle Lights-module flashes): peak x shape(age / life)
//   bool SetPinned(int handle, bool pinned)
//   bool SetManualTube(int handle, Vector3 center, Vector3 axis, float halfLength, float radius)
//        -> the manual light becomes an RT_LIGHT_TUBE row (1.4: tracers): centre, unit axis (packed oct), half length (sizeA),
//           radius (sizeB); the reach of the selection grows by the half length. halfLength <= 0 = a point light again.
// Muzzle flashes (kind MuzzleFlash) go through a hold-and-decay envelope ("Muzzle flash hold (s)", 0.08): I = max(I_game,
// I_prev x exp(-dt / tau)), kept in the ring until < 3 % of the peak (the game's own flash lasts only about 4 frames).
//   bool IsValid(int handle); int Registered; int OnCount
// Colours are gamma as the game stores them (Light.color), intensity as Light.intensity: the same convention as the lamps.
//
// Selection (RtLamps.Select -> SelectCore, after the static K): lights within "Lamp range" + their own range, score =
// lum(C) x I x range^2 / max(d^2, 1) x kind priority (x 1.5 hysteresis for kinds that fade), the strongest "Dynamic lights per
// frame" by a min-heap. Rules per kind (Instant / Short tables below):
//   - a light that switched on this frame is emitted at full strength on this frame (no fade-in, no hysteresis wait);
//   - Instant kinds (muzzle flash, explosion, tactical device, switchable): never faded, gone on the frame they end or leave;
//   - other kinds (flare, fire, vehicle, other): 0.3 s fade when they enter / leave the selection while on (the lamp rule);
//   - Short kinds (muzzle flash, explosion) also put history-reset hint spheres after the light rows: on the frame they appear
//     and on the frame after they end (FSR Ray Regeneration has no reactive-mask input; see RtDynHistoryHint in the native
//     prepare.hlsl and reserved0 y/z in ToastRT.h). "Dynamic light denoiser hint" 2 = every dynamic light's on / off; 0 = none.
// Per frame cost: Update reads 1-2 Unity properties of an off light, ~9 of an on light in range (aim: < 0.1 ms with 50 lights).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using UnityEngine;

namespace ToastRT
{
    internal enum RtDynKind { MuzzleFlash = 0, Explosion = 1, Flare = 2, Fire = 3, TacticalDevice = 4, Vehicle = 5, Switchable = 6, Other = 7, Tracer = 8 }

    internal static class RtDynamicLights
    {
        internal const int KindCount = 9, MaxHints = 8, MaxSlots = 4096;   // MaxHints = prepare.hlsl RT_HINT_MAX (each hint row costs GPU time)
        private const int IdxBits = 13, IdxMask = (1 << IdxBits) - 1, GenMask = (1 << 18) - 1;
        private const float MaxPointRange = 40f;
        //                                         Muzzle Explos Flare  Fire   Tact   Vehic  Switch Other  Tracer (1.4: a moving tube, never faded)
        internal static readonly bool[] Instant  = { true,  true,  false, false, true,  false, true,  false, true  };
        internal static readonly bool[] Short    = { true,  true,  false, false, false, false, false, false, false };
        internal static readonly float[] Priority = { 4f,    4f,    1.5f,  1f,    1.5f,  1f,    1f,    1f,    0.5f };
        // hold-and-decay envelope: I_rt = max(I_game, I_prev x exp(-dt / tau)); the light stays in the ring at its last
        // position until I_rt < HoldFloor x its peak. 0 = off. Muzzle flashes: "Muzzle flash hold (s)" (default below).
        internal static readonly float[] Hold     = { 0.08f, 0f,    0f,    0f,    0f,    0f,    0f,    0f,    0f   };
        private const float HoldFloor = 0.03f;

        private struct Slot
        {
            public int gen; public bool used, manual;
            public RtDynKind kind; public object owner; public Light light; public Transform tr; public float scale;
            public int next;                 // free list
            public int activePos;            // index in _active
            // live state (gamma colour, Unity intensity)
            public uint type; public Vector3 pos, dir; public Color color; public float intensity, range, cosOuter, cosInner;
            public bool on;
            public int onFrame;              // frame it last switched on
            public int lastSel;              // frame last in the selection
            public int emitted;              // frame last emitted into the ring
            public float presence;           // 0..1 (fading kinds)
            public int lifeFrames, spawnFrame; public float lifeEnd;   // Spawn: timed lights (spawnFrame -1 = not seen by Update yet)
            public bool pinned;              // never evicted by the top-N (the local player's own lights)
            public CullingLightObject clo;   // the Light's culling component (tactical lights, flares): unculled intensity from it
            public float rawI;               // the source's own intensity this frame (before the hold envelope)
            public float envI, envPeak, envT, peakI;   // hold envelope state (peakI: SpawnShaped peak)
            public bool rawOn;               // the source itself is on (the envelope may keep the row after it ends)
            public float spawnTime, lifeS, rise, fall; public AnimationCurve curve;   // SpawnShaped: synthetic light shape
            public uint tubeOct; public float halfLen, radius;   // RT_LIGHT_TUBE (SetManualTube): unit axis (oct), half length, radius
        }

        private sealed class RefEq : IEqualityComparer<Light>
        {
            internal static readonly RefEq I = new RefEq();
            public bool Equals(Light a, Light b) => ReferenceEquals(a, b);
            public int GetHashCode(Light l) => RuntimeHelpers.GetHashCode(l);
        }

        private static Slot[] _s = new Slot[64];
        private static int[] _active = new int[64];
        private static int _activeN, _hw, _free = -1, _onN;
        private static readonly Dictionary<Light, int> _byLight = new Dictionary<Light, int>(64, RefEq.I);

        // per frame
        private static int[] _heapI = new int[72]; private static float[] _heapS = new float[72];
        private static readonly int[] _pin = new int[8]; private static int _pinN;   // pinned lights of this frame (own lights)
        private struct Hint { public Vector3 pos; public float range; }
        private static readonly Hint[] _hints = new Hint[MaxHints];
        private static int _hintN, _hintDropped;
        private static int _frame;
        internal static int HintCount;          // rows written after the light rows this frame (RtCamera -> reserved0.y)
        internal static int Selected;           // dynamic rows emitted this frame

        // stats
        private static long _stTicks; private static int _stFrames, _stSel, _stHints, _stOn;
        // per kind, for the stats line: registered / on now, on + selected summed over the stats frames
        private static readonly int[] _kReg = new int[KindCount], _kOn = new int[KindCount], _stKOn = new int[KindCount], _stKSel = new int[KindCount];

        // ============================================================================================ config
        internal static ConfigEntry<bool> Enabled, TestSpawn;
        internal static ConfigEntry<int> PerFrame, HintMode, TestFrames;
        internal static ConfigEntry<float> HintRadius, MuzzleHold;
        internal static ConfigEntry<RtDynKind> TestKind;

        internal static void Bind(ConfigFile c)
        {
            int o = 560;
            ConfigDescription D(string t, AcceptableValueBase r = null) => new ConfigDescription(t, r, new Redstone.ConfigurationManagerAttributes { Order = o-- });
            Enabled = c.Bind(RtLampsConfig.S6, "Dynamic lights", true, D("Lights that appear during the raid (muzzle flashes, explosions, flares, fires, flashlights) add bounce light too, like the lamps."));
            PerFrame = c.Bind(RtLampsConfig.S6, "Dynamic lights per frame", -1, D("How many of those lights are used at a time, on top of the lamps. -1 = half of \"Lamps per frame\".", new AcceptableValueRange<int>(-1, 64)));
            HintMode = c.Bind(RtLampsConfig.S6, "Dynamic light denoiser hint", 1, D("Makes short flashes (shots, explosions) show at once and leave no trail: 0 = off, 1 = short flashes, 2 = every light switching on or off.", new AcceptableValueRange<int>(0, 2)));
            HintRadius = c.Bind(RtLampsConfig.S6, "Dynamic light hint radius", 1.5f, D("How large an area around a flash is refreshed. Leave as is.", new AcceptableValueRange<float>(0.5f, 4f)));
            MuzzleHold = c.Bind(RtLampsConfig.S6, "Muzzle flash hold (s)", 0.08f, D("How long the light of a muzzle flash lingers, so automatic fire gives a steady glow instead of a smeared flicker (0 = as short as the game's flash).", new AcceptableValueRange<float>(0f, 0.3f)));
            int d = 300;
            ConfigDescription Dd(string t, AcceptableValueBase r = null) => new ConfigDescription(t, r, new Redstone.ConfigurationManagerAttributes { Order = d-- });
            TestSpawn = c.Bind(RtConfig.S5, "Test: spawn dynamic light", false, Dd("For testing: places one light 2 m in front of you, then switches itself off."));
            TestKind = c.Bind(RtConfig.S5, "Test: dynamic light kind", RtDynKind.MuzzleFlash, Dd("For testing: the kind of that light."));
            TestFrames = c.Bind(RtConfig.S5, "Test: dynamic light frames", 2, Dd("For testing: how many frames that light stays on.", new AcceptableValueRange<int>(1, 3600)));
        }

        // ============================================================================================ source API
        internal static int Registered => _activeN;
        internal static int OnCount => _onN;

        internal static int Register(Light light, RtDynKind kind, object owner = null, float scale = 1f, bool pinned = false)
        {
            if (ReferenceEquals(light, null)) return 0;
            int h;
            if (_byLight.TryGetValue(light, out h) && IsValid(h))
            {
                ref Slot e = ref _s[(h & IdxMask) - 1];
                if (e.kind != kind) { _kReg[(int)e.kind]--; _kReg[(int)kind]++; if (e.on) { _kOn[(int)e.kind]--; _kOn[(int)kind]++; } }   // per-kind stats
                e.kind = kind; e.owner = owner; e.scale = scale; e.pinned = pinned;
                return h;
            }
            int i = Alloc(kind, owner, false);
            if (i < 0) return 0;
            ref Slot s = ref _s[i];
            s.light = light; s.tr = light.transform; s.scale = scale; s.pinned = pinned;
            s.clo = light.GetComponent<CullingLightObject>();   // once, at registration (light.intensity is 0 while the CLO culls it)
            h = Handle(i);
            _byLight[light] = h;
            return h;
        }

        internal static int RegisterManual(RtDynKind kind, object owner = null, bool pinned = false)
        {
            int i = Alloc(kind, owner, true);
            if (i >= 0) _s[i].pinned = pinned;
            return i < 0 ? 0 : Handle(i);
        }

        /// <summary>Pin / unpin (the local player's own flashlight, helmet light, muzzle flash: never evicted by the top-N).</summary>
        internal static bool SetPinned(int handle, bool pinned)
        {
            int i = Index(handle);
            if (i < 0) return false;
            _s[i].pinned = pinned;
            return true;
        }

        /// <summary>A synthetic light with no Unity Light (explosions are particle Lights-module lights, invisible to C#): peak
        /// intensity x shape(t / lifeSeconds), shape = linear 0 -> 1 by `rise`, 1 -> 0 by `fall` (fractions of the life; the
        /// defaults follow the game's explosion particle alpha: rise 0.046, fall 0.267), or `curve` (0..1 -> multiplier) when
        /// given. Freed after lifeSeconds.</summary>
        internal static int SpawnShaped(RtDynKind kind, Vector3 pos, Color colorGamma, float peakIntensity, float range, float lifeSeconds,
                                        float rise = 0.046f, float fall = 0.267f, AnimationCurve curve = null)
        {
            if (!(lifeSeconds > 0f)) return 0;
            int h = RegisterManual(kind, null);
            if (h == 0) return 0;
            ref Slot s = ref _s[(h & IdxMask) - 1];
            s.lifeS = lifeSeconds; s.rise = Mathf.Clamp01(rise); s.fall = Mathf.Clamp(fall, s.rise + 1e-4f, 1f); s.curve = curve;
            s.spawnFrame = -1; s.lifeEnd = lifeSeconds; s.peakI = peakIntensity;
            s.pos = pos; s.color = colorGamma; s.range = Mathf.Min(range, MaxPointRange); s.rawI = 0f;
            return h;
        }

        /// <summary>Shape of a SpawnShaped light at x = age / life (pure function, covered by the offline test).</summary>
        internal static float Shape(float x, float rise, float fall)
        {
            if (x <= 0f || x >= fall) return x <= 0f && rise <= 0f ? 1f : 0f;
            return x < rise ? x / rise : 1f - (x - rise) / (fall - rise);
        }

        internal static bool SetManual(int handle, Vector3 pos, Color colorGamma, float intensity, float range, bool on)
        {
            int i = Index(handle);
            if (i < 0 || !_s[i].manual) return false;
            ref Slot s = ref _s[i];
            s.pos = pos; s.color = colorGamma; s.rawI = intensity; s.range = Mathf.Min(range, MaxPointRange);
            s.rawOn = on && intensity > 0f && range > 0f;
            if (!_inUpdate && Hold[(int)s.kind] <= 0f) { s.intensity = intensity; SetOn(ref s, s.rawOn); }   // no envelope: at once
            return true;
        }

        internal static bool SetManualSpot(int handle, Vector3 dir, float spotAngle, float innerSpotAngle)
        {
            int i = Index(handle);
            if (i < 0 || !_s[i].manual) return false;
            ref Slot s = ref _s[i];
            s.halfLen = 0f; s.radius = 0f; s.tubeOct = 0u;
            if (spotAngle <= 0f) { s.type = RtNative.LightPoint; s.cosOuter = -1f; s.cosInner = -1f; return true; }
            s.type = RtNative.LightSpot; s.dir = dir.sqrMagnitude > 1e-8f ? dir.normalized : Vector3.down;
            s.cosOuter = Mathf.Cos(0.5f * spotAngle * Mathf.Deg2Rad);
            s.cosInner = Mathf.Cos(0.5f * Mathf.Min(innerSpotAngle, spotAngle) * Mathf.Deg2Rad);
            return true;
        }

        /// <summary>1.4: the manual light as an RT_LIGHT_TUBE row (Lights.hlsli TUBE: the game's Hidden/TubeLight attenuation over
        /// `range`, two-endpoint N.L): centre, axis (any length, normalised here), half length (sizeA) and radius (sizeB). halfLength
        /// &lt;= 0 or a zero axis = a point light again.</summary>
        internal static bool SetManualTube(int handle, Vector3 center, Vector3 axis, float halfLength, float radius)
        {
            int i = Index(handle);
            if (i < 0 || !_s[i].manual) return false;
            ref Slot s = ref _s[i];
            s.pos = center;
            if (!(halfLength > 0f) || axis.sqrMagnitude < 1e-12f)
            {
                s.type = RtNative.LightPoint; s.halfLen = 0f; s.radius = 0f; s.tubeOct = 0u; s.cosOuter = -1f; s.cosInner = -1f;
                return true;
            }
            s.type = RtNative.LightTube; s.cosOuter = -1f; s.cosInner = -1f;
            s.halfLen = Mathf.Min(halfLength, MaxPointRange); s.radius = Mathf.Max(radius, 0f);
            s.tubeOct = PackOct(axis);
            return true;
        }

        /// <summary>RtPackSnorm16x2(RtOctEncodeSigned(v)): low 16 bits = x (Bindings.hlsli RtUnpackTriNormal; the same packing as
        /// RtLamps' tube rows). Own copy: the offline test runs this class without Unity.</summary>
        internal static uint PackOct(Vector3 v)
        {
            float s = Mathf.Abs(v.x) + Mathf.Abs(v.y) + Mathf.Abs(v.z);
            if (s < 1e-8f) return 0u;
            float x = v.x / s, y = v.y / s, z = v.z / s;
            if (z < 0f)
            {
                float ox = (1f - Mathf.Abs(y)) * (x >= 0f ? 1f : -1f), oy = (1f - Mathf.Abs(x)) * (y >= 0f ? 1f : -1f);
                x = ox; y = oy;
            }
            int ix = Mathf.Clamp(Mathf.RoundToInt(x * 32767f), -32767, 32767), iy = Mathf.Clamp(Mathf.RoundToInt(y * 32767f), -32767, 32767);
            return ((uint)ix & 0xFFFFu) | (((uint)iy & 0xFFFFu) << 16);
        }

        internal static int Spawn(RtDynKind kind, Vector3 pos, Color colorGamma, float intensity, float range, int frames, float seconds = 0f)
        {
            int h = RegisterManual(kind, null);
            if (h == 0) return 0;
            ref Slot s = ref _s[(h & IdxMask) - 1];
            s.lifeFrames = Math.Max(frames, 0); s.lifeEnd = seconds; s.spawnFrame = -1;   // seconds: relative until Update sees it
            if (s.lifeFrames == 0 && seconds <= 0f) s.lifeFrames = 1;
            SetManual(h, pos, colorGamma, intensity, range, true);
            return h;
        }

        internal static bool Unregister(Light light)
        {
            int h;
            return !ReferenceEquals(light, null) && _byLight.TryGetValue(light, out h) && Unregister(h);
        }

        internal static bool Unregister(int handle)
        {
            int i = Index(handle);
            if (i < 0) return false;
            Free(i);
            return true;
        }

        internal static int UnregisterOwner(object owner)
        {
            if (owner == null) return 0;
            int n = 0;
            for (int a = _activeN - 1; a >= 0; a--) { int i = _active[a]; if (ReferenceEquals(_s[i].owner, owner)) { Free(i); n++; } }
            return n;
        }

        internal static bool IsValid(int handle) => Index(handle) >= 0;

        /// <summary>Raid end: every registration dropped (the pool's arrays are kept).</summary>
        internal static void Clear()
        {
            for (int a = _activeN - 1; a >= 0; a--) Free(_active[a]);
            _byLight.Clear(); _hintN = 0; HintCount = 0; Selected = 0; _onN = 0;
            Array.Clear(_kOn, 0, KindCount); Array.Clear(_kReg, 0, KindCount);
            // 1.4 light sources: their bookkeeping of this raid (the registrations are gone already)
            try { RtSrcTracers.DropAll(); } catch (Exception) { }
            try { RtSrcFires.EndRaid(); } catch (Exception) { }
            try { RtSrcVehicles.EndRaid(); } catch (Exception) { }
        }

        // ============================================================================================ pool
        private static int Handle(int i) => (_s[i].gen << IdxBits) | (i + 1);

        private static int Index(int handle)
        {
            int i = (handle & IdxMask) - 1;
            if (i < 0 || i >= _hw) return -1;
            return _s[i].used && (handle >> IdxBits) == _s[i].gen ? i : -1;
        }

        private static int Alloc(RtDynKind kind, object owner, bool manual)
        {
            int i;
            if (_free >= 0) { i = _free; _free = _s[i].next; }
            else
            {
                if (_hw >= MaxSlots) return -1;
                if (_hw >= _s.Length)   // growth: the only allocation of the registry (registration time, never per frame)
                {
                    int n = Math.Min(_s.Length * 2, MaxSlots);
                    Array.Resize(ref _s, n); Array.Resize(ref _active, n);
                }
                i = _hw++;
            }
            ref Slot s = ref _s[i];
            int gen = s.gen;
            s = default(Slot);
            s.gen = gen == 0 ? 1 : gen;
            s.used = true; s.manual = manual; s.kind = kind; s.owner = owner; s.scale = 1f;
            _kReg[(int)kind]++;
            s.type = RtNative.LightPoint; s.cosOuter = -1f; s.cosInner = -1f;
            s.lastSel = int.MinValue / 2; s.emitted = int.MinValue / 2; s.onFrame = int.MinValue / 2;
            s.activePos = _activeN; _active[_activeN++] = i;
            return i;
        }

        private static void Free(int i)
        {
            ref Slot s = ref _s[i];
            if (!s.used) return;
            Tombstone(ref s);                                   // emitted last frame: its bounce must leave without a trail
            if (s.on) { _onN--; _kOn[(int)s.kind]--; }
            _kReg[(int)s.kind]--;
            if (!ReferenceEquals(s.light, null)) { int h; if (_byLight.TryGetValue(s.light, out h) && h == Handle(i)) _byLight.Remove(s.light); }
            int last = _active[--_activeN];                     // O(1) removal from the active list
            _active[s.activePos] = last; _s[last].activePos = s.activePos;
            int g = (s.gen + 1) & GenMask;
            s = default(Slot);
            s.gen = g == 0 ? 1 : g;
            s.next = _free; _free = i;
        }

        private static void SetOn(ref Slot s, bool on)
        {
            if (on == s.on) return;
            if (on) { s.onFrame = _inUpdate ? _frame : _frame + 1; _onN++; _kOn[(int)s.kind]++; }   // the frame whose selection first sees it on
            else { _onN--; _kOn[(int)s.kind]--; Tombstone(ref s); }
            s.on = on;
        }

        /// <summary>History-reset hint for a light that was in the ring on the frame before this one and is leaving it.</summary>
        private static void Tombstone(ref Slot s)
        {
            if (s.emitted < _frame - 1 || !WantsHint(s.kind)) return;
            AddHint(s.pos, s.range);
            s.emitted = int.MinValue / 2;
        }

        private static int _hintModeNow = 1;
        private static bool WantsHint(RtDynKind k) => _hintModeNow == 2 || (_hintModeNow == 1 && Short[(int)k]);

        private static void AddHint(Vector3 pos, float range)
        {
            if (_hintN >= MaxHints) { _hintDropped++; return; }
            _hints[_hintN].pos = pos; _hints[_hintN].range = range; _hintN++;
        }

        // ============================================================================================ per frame
        /// <summary>RtLamps.Select (main thread, once per rendered frame): debug spawn, Unity state of registered Lights, timed
        /// lights, then the selection into desc[count..] and the hint rows after it. Returns the new light count.</summary>
        internal static int Frame(Vector3 cam, float R, float step, RtLightDesc[] desc, int count)
        {
            long t0 = Stopwatch.GetTimestamp();
            bool on = RtFrame.B(Enabled, true);
            _hintModeNow = Mathf.Clamp(RtFrame.I(HintMode, 1), 0, 2);
            DebugSpawn();
            SourceTicks();
            Update(_frame + 1, Time.unscaledTime, cam, R);
            int kd = RtFrame.I(PerFrame, -1);
            if (kd < 0) kd = RtFrame.I(RtLampsConfig.LampsPerFrame, 32) / 2;   // half the lamp budget, so it follows the Quality preset
            int n = SelectCore(cam, R, on ? Mathf.Clamp(kd, 0, 64) : 0, step, desc, count, RtNative.MaxLights - MaxHints);
            HintCount = HintsCore(desc, n, RtNative.MaxLights, RtFrame.F(HintRadius, 1.5f));
            _stTicks += Stopwatch.GetTimestamp() - t0; _stFrames++; _stSel += Selected; _stHints += HintCount; _stOn += _onN;
            for (int k = 0; k < KindCount; k++) _stKOn[k] += _kOn[k];
            return n;
        }

        /// <summary>1.4: the light sources' once-per-frame work, before the registry reads its slots: tracers not drawn this frame
        /// leave, the night-vision edge for IR lights, the fires' registry sweep. Each guarded on its own (never throws).</summary>
        private static void SourceTicks()
        {
            try { RtSrcTracers.Tick(); } catch (Exception e) { ReportSourceFault("tracers", e); }
            try { RtSrcTactical.NvTick(); } catch (Exception e) { ReportSourceFault("tactical", e); }
            try { RtSrcFires.Tick(); } catch (Exception e) { ReportSourceFault("fires", e); }
            try { RtSrcVehicles.Tick(); } catch (Exception e) { ReportSourceFault("vehicles", e); }
        }
        private static int _sourceFaultLogged;   // 0 until the first source fault is logged
        private static void ReportSourceFault(string who, Exception e)
        {
            if (System.Threading.Interlocked.Exchange(ref _sourceFaultLogged, 1) != 0) return;
            RtModule.Log("[dynlights] " + who + " tick failed (ignored, logged once): " + e.Message);
        }

        /// <summary>RtCamera.Fill after RtGameMatch (which writes reserved0): y = hint rows after the lights, z = mode bits (3).</summary>
        internal static void FillHint(ref RtFrameConstants g)
        {
            g.reserved0.y = (uint)HintCount;
            g.reserved0.z = HintCount > 0 ? 3u : 0u;
        }

        /// <summary>Unity side + timers. frame = the frame being prepared. Light-backed slots read the Light (main thread).</summary>
        internal static void Update(int frame, float now, Vector3 cam, float R)
        {
            _frame = frame; _inUpdate = true;
            try { UpdateSlots(frame, now, cam, R); } finally { _inUpdate = false; }
        }
        private static bool _inUpdate;

        private static void UpdateSlots(int frame, float now, Vector3 cam, float R)
        {
            for (int a = _activeN - 1; a >= 0; a--)
            {
                int i = _active[a];
                ref Slot s = ref _s[i];
                if (s.manual)
                {
                    if (s.lifeFrames > 0 || s.lifeEnd > 0f)
                    {
                        if (s.spawnFrame < 0) { s.spawnFrame = frame; s.spawnTime = now; if (s.lifeEnd > 0f) s.lifeEnd += now; }
                        bool expired = (s.lifeFrames > 0 && frame >= s.spawnFrame + s.lifeFrames) || (s.lifeEnd > 0f && now >= s.lifeEnd && s.lifeFrames == 0);
                        if (expired) { Free(i); continue; }
                    }
                    if (s.lifeS > 0f)                                  // SpawnShaped
                    {
                        float x = (now - s.spawnTime) / s.lifeS;
                        float k = !ReferenceEquals(s.curve, null) ? Mathf.Max(0f, s.curve.Evaluate(x)) : Shape(x, s.rise, s.fall);
                        s.rawI = s.peakI * k; s.rawOn = s.rawI > 1e-3f;
                    }
                    Envelope(ref s, now);
                    continue;
                }
                ReadLight(i, ref s, cam, R);
                Envelope(ref s, now);
            }
        }

        private static void ReadLight(int i, ref Slot s, Vector3 cam, float R)
        {
            Light l = s.light;
            if (l == null) { Free(i); return; }                                        // destroyed (Unity-null: managed cached-ptr check)
            UnityEngine.Object uo = s.owner as UnityEngine.Object;
            if (!ReferenceEquals(uo, null) && uo == null) { Free(i); return; }         // destroyed owner
            s.rawOn = false;
            if (!l.isActiveAndEnabled) return;
            CullingLightObject clo = s.clo;   // unculled: max x multiplier (switch state, flare fade curve); the CLO keeps light.enabled on
            float I = !ReferenceEquals(clo, null) && clo != null && clo.enabled ? clo.getMaxIntensityFinal() * clo.IntensityMultiplier : l.intensity;
            if (!(I > 0f)) return;
            Vector3 p = s.tr.position;
            float r = Mathf.Min(l.range, MaxPointRange), cut = R + r;
            if ((p - cam).sqrMagnitude > cut * cut) { s.pos = p; return; }   // out of reach: counts as off
            LightType t = l.type;
            if (t != LightType.Point && t != LightType.Spot) return;
            s.pos = p; s.range = r; s.rawI = I * s.scale; s.color = l.color; s.rawOn = true;
            if (t == LightType.Spot)
            {
                s.type = RtNative.LightSpot; s.dir = s.tr.forward;
                float sa = l.spotAngle;
                s.cosOuter = Mathf.Cos(0.5f * sa * Mathf.Deg2Rad);
                s.cosInner = Mathf.Cos(0.5f * Mathf.Min(l.innerSpotAngle, sa) * Mathf.Deg2Rad);
            }
            else { s.type = RtNative.LightPoint; s.cosOuter = -1f; s.cosInner = -1f; }
        }

        /// <summary>rawI / rawOn -> intensity / on, through the kind's hold-and-decay envelope when it has one.</summary>
        private static void Envelope(ref Slot s, float now)
        {
            float tau = Hold[(int)s.kind];
            if (s.kind == RtDynKind.MuzzleFlash && MuzzleHold != null) tau = Mathf.Max(0f, MuzzleHold.Value);
            // Without the end-of-light hint, the held tail leaves a denoiser trail of more than 30 frames; with the hint there is
            // none. So the hold runs only while this kind gets hints.
            if (!WantsHint(s.kind)) tau = 0f;
            if (tau <= 0f) { s.intensity = s.rawI; SetOn(ref s, s.rawOn); return; }
            float dt = Mathf.Clamp(now - s.envT, 0f, 0.25f); s.envT = now;
            float decayed = s.envI * Mathf.Exp(-dt / tau);
            if (s.rawOn && s.rawI >= decayed) { s.envI = s.rawI; s.envPeak = s.rawI; }
            else s.envI = decayed;
            bool on = s.rawOn || s.envI > HoldFloor * s.envPeak;
            if (!on) s.envI = 0f;
            s.intensity = s.envI;
            SetOn(ref s, on && s.envI > 0f);
        }

        private static float Lum(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;

        /// <summary>Selection + emission (pure: no Unity call). desc[count..] get the dynamic rows; returns the new count.</summary>
        internal static int SelectCore(Vector3 cam, float R, int KD, float step, RtLightDesc[] desc, int count, int maxCount)
        {
            int frame = _frame;
            if (_heapI.Length < KD + 8) { _heapI = new int[KD + 8]; _heapS = new float[KD + 8]; }   // config change only (+ 8 pinned)
            int hn = 0;
            if (KD > 0)
                for (int a = 0; a < _activeN; a++)
                {
                    int i = _active[a];
                    ref Slot s = ref _s[i];
                    if (!s.on) continue;
                    Vector3 dv = s.pos - cam;
                    float d2 = dv.sqrMagnitude, cut = R + s.range + s.halfLen;   // a tube reaches half its length further
                    if (d2 > cut * cut) continue;
                    if (s.pinned) { if (_pinN < _pin.Length) _pin[_pinN++] = i; continue; }   // pinned: always, outside the top-N
                    int k = (int)s.kind;
                    float sc = Lum(s.color) * s.intensity * s.range * s.range / Mathf.Max(d2, 1f) * Priority[k];
                    if (!Instant[k] && s.lastSel == frame - 1) sc *= 1.5f;   // hysteresis only for the fading kinds
                    if (!(sc > 0f)) continue;
                    if (hn < KD) { _heapI[hn] = i; _heapS[hn] = sc; SiftUp(hn++); }
                    else if (sc > _heapS[0]) { _heapI[0] = i; _heapS[0] = sc; SiftDown(0, hn); }
                }
            int sel = 0;
            for (int p = 0; p < _pinN; p++) _heapI[hn++] = _pin[p];   // pinned after the top-N (_heapI holds KD + 8; heap order not needed below)
            _pinN = 0;
            for (int h = 0; h < hn; h++)
            {
                ref Slot s = ref _s[_heapI[h]];
                int k = (int)s.kind;
                bool justOn = s.onFrame >= frame;                       // switched on for this frame: full at once
                if (Instant[k] || justOn) s.presence = 1f;
                else s.presence = Mathf.Min(1f, s.presence + step);
                if (justOn && s.emitted < frame - 1 && WantsHint(s.kind)) AddHint(s.pos, s.range);   // appears: no stale history
                s.lastSel = frame;
                if (count < maxCount) { Emit(ref s, _heapI[h], desc, count++); s.emitted = frame; sel++; _stKSel[k]++; }
            }
            // leaving the selection while on (fading kinds): fade out over 0.3 s; Instant kinds / off lights: gone now
            for (int a = 0; a < _activeN; a++)
            {
                ref Slot s = ref _s[_active[a]];
                if (s.lastSel == frame || s.presence <= 0f) continue;
                if (!s.on || Instant[(int)s.kind]) { s.presence = 0f; continue; }
                s.presence -= step;
                if (s.presence <= 0f || count >= maxCount) { s.presence = 0f; continue; }
                Emit(ref s, _active[a], desc, count++); s.emitted = frame; sel++; _stKSel[(int)s.kind]++;
            }
            // off / deselected short lights that were in the ring last frame and not now: tombstone hint (once)
            for (int a = 0; a < _activeN; a++)
            {
                ref Slot s = ref _s[_active[a]];
                if (s.emitted == frame - 1) Tombstone(ref s);
            }
            Selected = sel;
            return count;
        }

        /// <summary>Row of slot <paramref name="index"/>; cookie = 0x80000000 | its handle, the light's stable id across frames.</summary>
        private static void Emit(ref Slot s, int index, RtLightDesc[] desc, int at)
        {
            float k = s.intensity * s.presence;
            RtLightDesc d = default(RtLightDesc);
            d.px = s.pos.x; d.py = s.pos.y; d.pz = s.pos.z; d.range = s.range;
            d.r = s.color.r * k; d.g = s.color.g * k; d.b = s.color.b * k;
            d.typeFlags = s.type | RtNative.LightfShadow | RtNative.LightfDynamic;
            d.dx = s.dir.x; d.dy = s.dir.y; d.dz = s.dir.z;
            d.cosOuter = s.cosOuter; d.cosInner = s.cosInner; d.sizeA = 0.05f;
            if (s.type == RtNative.LightTube) { d.sizeA = s.halfLen; d.sizeB = s.radius; d.tangentOct = s.tubeOct; }   // Lights.hlsli TUBE
            d.cookie = 0x80000000u | ((uint)(s.gen & 0x3FFFF) << 13) | (uint)(index + 1);
            desc[at] = d;
        }

        /// <summary>The pending hint spheres as rows desc[at..] (never read as lights). Returns the number written; clears the list.</summary>
        internal static int HintsCore(RtLightDesc[] desc, int at, int max, float radiusScale)
        {
            int n = 0;
            for (int h = 0; h < _hintN && at + n < max && n < MaxHints; h++)
            {
                RtLightDesc d = default(RtLightDesc);
                d.px = _hints[h].pos.x; d.py = _hints[h].pos.y; d.pz = _hints[h].pos.z;
                d.range = _hints[h].range * radiusScale;
                d.typeFlags = RtNative.LightPoint | RtNative.LightfDynamic | RtNative.LightfHint;
                d.cosOuter = -1f; d.cosInner = -1f;
                desc[at + n++] = d;
            }
            _hintN = 0;
            return n;
        }

        private static void SiftUp(int i)
        {
            while (i > 0) { int p = (i - 1) >> 1; if (_heapS[p] <= _heapS[i]) break; Swap(i, p); i = p; }
        }
        private static void SiftDown(int i, int n)
        {
            while (true)
            {
                int l = 2 * i + 1, r = l + 1, s = i;
                if (l < n && _heapS[l] < _heapS[s]) s = l;
                if (r < n && _heapS[r] < _heapS[s]) s = r;
                if (s == i) return;
                Swap(i, s); i = s;
            }
        }
        private static void Swap(int a, int b)
        {
            int ti = _heapI[a]; _heapI[a] = _heapI[b]; _heapI[b] = ti;
            float ts = _heapS[a]; _heapS[a] = _heapS[b]; _heapS[b] = ts;
        }

        // ============================================================================================ debug spawn
        /// <summary>Per-kind look of the test light (gamma colour, intensity, range m).</summary>
        internal static void KindLook(RtDynKind k, out Color c, out float I, out float r)
        {
            switch (k)
            {
                case RtDynKind.MuzzleFlash: c = new Color(1f, 0.75f, 0.45f); I = 3f; r = 6f; break;
                case RtDynKind.Explosion: c = new Color(1f, 0.6f, 0.3f); I = 6f; r = 15f; break;
                case RtDynKind.Flare: c = new Color(1f, 0.25f, 0.2f); I = 3f; r = 20f; break;
                case RtDynKind.Fire: c = new Color(1f, 0.55f, 0.25f); I = 2f; r = 8f; break;
                case RtDynKind.TacticalDevice: c = new Color(0.95f, 0.95f, 1f); I = 2f; r = 20f; break;
                case RtDynKind.Vehicle: c = new Color(1f, 0.9f, 0.75f); I = 3f; r = 25f; break;
                case RtDynKind.Tracer: c = new Color(1f, 0.12f, 0.12f); I = 1.5f; r = 3f; break;
                default: c = new Color(1f, 1f, 1f); I = 1.5f; r = 8f; break;
            }
        }

        private static void DebugSpawn()
        {
            if (TestSpawn == null || !TestSpawn.Value) return;
            TestSpawn.Value = false;
            Camera cam = RtFrame.Cam;
            if (cam == null) { RtModule.Log("[dynlights] test light: no camera"); return; }
            RtDynKind k = TestKind != null ? TestKind.Value : RtDynKind.MuzzleFlash;
            Color c; float I, r; KindLook(k, out c, out I, out r);
            Transform t = cam.transform;
            Vector3 p = t.position + t.forward * 2f;
            int frames = Mathf.Max(1, RtFrame.I(TestFrames, 2));
            int h = Spawn(k, p, c, I, r, frames);
            if (h != 0 && k == RtDynKind.TacticalDevice) SetManualSpot(h, t.forward, 50f, 30f);
            if (h != 0 && k == RtDynKind.Tracer) SetManualTube(h, p, t.right, 1.5f, 0.02f);   // 3 m across the view
            RtModule.Log("[dynlights] test light " + k + " at " + p.ToString("F2") + " for " + frames + " frames, range " + r.ToString("0.#")
                         + " m, intensity " + I.ToString("0.#") + (h == 0 ? " REFUSED (pool full)" : ""));
        }

        // ============================================================================================ logs / offline bench
        /// <summary>RtLamps' 10 s stats line: the dynamic part.</summary>
        internal static string StatsText()
        {
            if (_stFrames == 0) return "";
            double ms = _stTicks * 1000.0 / Stopwatch.Frequency / _stFrames;
            string t = "; dynamic: " + _activeN + " registered, " + (_stOn / (float)_stFrames).ToString("0.0") + " on, "
                       + (_stSel / (float)_stFrames).ToString("0.0") + " selected, " + (_stHints / (float)_stFrames).ToString("0.00") + " hints/frame"
                       + (_hintDropped > 0 ? " (" + _hintDropped + " hints dropped)" : "") + ", " + ms.ToString("0.0000") + " ms/frame";
            // per kind "name registered/on/selected", only kinds that had any
            string byKind = "";
            for (int k = 0; k < KindCount; k++)
            {
                if (_kReg[k] == 0 && _stKOn[k] == 0 && _stKSel[k] == 0) continue;
                byKind += (byKind.Length == 0 ? " [by kind reg/on/sel per frame: " : ", ") + (RtDynKind)k + " " + _kReg[k] + "/" + (_stKOn[k] / (float)_stFrames).ToString("0.0") + "/" + (_stKSel[k] / (float)_stFrames).ToString("0.0");
            }
            if (byKind.Length > 0) t += byKind + "]";
            Array.Clear(_stKOn, 0, KindCount); Array.Clear(_stKSel, 0, KindCount);
            _stTicks = 0; _stFrames = 0; _stSel = 0; _stHints = 0; _stOn = 0; _hintDropped = 0;
            return t;
        }

        /// <summary>Offline test (test/DynLightsTest.cs, Mono, no Unity): `frames` frames of `lights` manual lights moving + flickering,
        /// half of them muzzle flashes, through Update + SelectCore + HintsCore. Returns bytes allocated and ms per frame.</summary>
        internal static string OfflineBench(int lights, int frames)
        {
            var desc = new RtLightDesc[RtNative.MaxLights];
            var hs = new int[lights];
            for (int k = 0; k < lights; k++) hs[k] = RegisterManual(k % 2 == 0 ? RtDynKind.MuzzleFlash : RtDynKind.Fire, null);
            int f0 = _frame;
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            int total = 0;
            for (int f = 1; f <= frames; f++)
            {
                for (int k = 0; k < lights; k++)
                    SetManual(hs[k], new Vector3(k * 0.7f + f * 0.01f, 1f, (k % 7) * 1.3f), new Color(1f, 0.8f, 0.6f), 2f, 6f, ((f + k) % 3) != 0);
                Update(f0 + f, f * 0.016f, Vector3.zero, 60f);
                int n = SelectCore(Vector3.zero, 60f, 16, 0.05f, desc, 32, RtNative.MaxLights - MaxHints);
                total += n + HintsCore(desc, n, RtNative.MaxLights, 1.5f);
            }
            long ticks = Stopwatch.GetTimestamp() - t0;
            long alloc = GC.GetAllocatedBytesForCurrentThread() - a0;
            for (int k = 0; k < lights; k++) Unregister(hs[k]);
            return "alloc=" + alloc + " ms=" + (ticks * 1000.0 / Stopwatch.Frequency / frames).ToString("0.00000", System.Globalization.CultureInfo.InvariantCulture) + " rows=" + total;
        }

        // test access (offline test by reflection; no Unity)
        internal static int FrameNow => _frame;
        internal static int RegisteredOf(RtDynKind k) => _kReg[(int)k];
        internal static int OnOf(RtDynKind k) => _kOn[(int)k];
        internal static int PendingHints => _hintN;
        internal static int SlotCapacity => _s.Length;
        internal static int HighWater => _hw;
    }
}
