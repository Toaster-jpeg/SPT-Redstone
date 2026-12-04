// RtShafts.cs - ray-traced light shafts: the game's volumetric halo / cone (VolumetricLight, Sandbox/VolumetricLight) of the most
// important point and spot lamps is drawn by ToastRT with the game's own maths and a ray-traced visibility term, so walls, shelves
// and floors cut it. Needs a ToastRT.dll that announces "light-shafts"; without it nothing here runs (the prefixes pass through).
//
// Per frame (FPS camera only; scopes have their own renderer and are never touched):
//   1. RtCamera.OnPreCull (PreCull): finds the FPS camera's VolumetricLightRenderer and checks everything the add needs (RT drawing
//      this frame, the shared texture RT_SHARED_SHAFTS wrapped, the game's volume buffer at the expected size, Half or Quarter
//      resolution, an ARGBHalf buffer, and in copy mode no volumetric light of the game's own). Then picks up to "Shaft lamps" lamps from VolumetricLightRenderer.Lights:
//      score = lum(C) x I x range² / max(d, range)², 0 outside the view; a lamp picked last frame counts 25 % more (stay bonus); its
//      weight w fades 0 -> 1 over 0.25 s when picked and back when dropped. The lamps with w > 0 form this frame's set. The set is
//      decided here, before every OnPreRender, because the game's VolumetricLightRenderer.OnPreRender may run before or after ours.
//   2. Prefix / postfix on VolumetricLight.SetupSpotLight / SetupPointLight (called from the renderer's OnPreRender): for a lamp in
//      the set and the FPS renderer only, w = 1 clears the light's own AfterShadowMap buffer and skips the game's draw; 0 < w < 1
//      runs it and scales its _LightColor by (1 - w). Every other lamp, and every lamp outside the window OnPreCull .. OnPostRender,
//      is drawn by the game as always.
//   3. RtCamera.Fill (OnPreRender, after the light-shadow rows): one RT_LIGHTF_SHAFT row per lamp of the set (its colour x w), placed
//      after every other row block; shafts have the lowest priority, so they fill only what is left under RT_MAX_LIGHTS. A lamp
//      that does not fit leaves the set at once (the game draws it, if its OnPreRender has not run yet). knobs.w bits 12..31 carry
//      the row count, the resolution code, the map size code and the shadow strength.
//   4. RtCamera.RecordOut (E3): before FRAME_END the game's volume buffer is copied into RT_SHARED_SHAFTS_GAME, native list C
//      merges it with the shafts (shafts-merge), after FRAME_END RT_SHARED_SHAFTS is copied back over the game's buffer; a DLL
//      without shafts-merge: our texture is copied over the buffer while the game draws no volumetric light (exact then).
//      Never with the game's BlitAdd (see RecordAdd). Before the game's blur, upsample and composite at
//      BeforeImageEffects. Quarter resolution: the valid top-left region.
// Sun shafts (RtSunShafts) share the add: the readiness test of step 1 (AddReady, one method for both) also runs when only the
// sun row is wanted, the sun row is budgeted here together with the lamp-shaft rows (Fit: the sun row first, the lamp rows are
// trimmed), and step 4 runs when lamp rows or the sun row were sent.
// Left to the game: directional lights, HEIGHT_FOG and NOISE lights, lights with their own cookie, weapon flashlights and every
// held light (tactical devices, the lights RtDirect treats as flashlights). Full volumetric resolution: no rows (logged once).
// Any exception switches the feature off for the raid with every game draw untouched. Zero GC allocations per frame on the steady
// path (cached arrays, a reference-keyed cache of the renderer's lights, constant strings); main thread well under 0.1 ms.
// A DLL with "shaft-cookie" has no default spot cookie of its own: RtShaftCookie hands the game's over once per session before the
// first lamp row (step 1 sends no lamp rows until then, the sun row is unaffected); if it cannot, the lamp shafts stay off for the
// session. After the hand-over the check is one bool.
// Pure functions (eligibility, score, pick, fade, rows, knobs, budget, prefix decision) are covered by test/ShaftsTest.cs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtShafts
    {
        internal const uint LightfShaft = RtNative.LightfShaft;   // RT_LIGHTF_SHAFT (ToastRT.h)
        internal const int ShaftMax = RtNative.ShaftMax;          // RT_SHAFT_MAX
        internal const int KnobShift = RtNative.KnobsWShaftShift, ResShift = RtNative.KnobsWShaftResShift,
                           MapShift = RtNative.KnobsWShaftMapShift, StrShift = RtNative.KnobsWShaftStrShift;   // RT_KNOBS_W_SHAFT_*
        internal const int ResHalf = 0, ResQuarter = 1, ResOff = -1;                       // knobs.w resolution codes; ResOff = send no rows
        internal const int MapCode512 = 0;                  // map size code (0 = 512, used by every preset)
        internal const float FadeSeconds = 0.25f;
        internal const float StayBonus = 1.25f;             // a picked lamp stays until another scores 25 % more
        internal const int MaxTracked = 48;                 // lamps tracked (candidates of this frame, picked or fading)
        internal const int HeapCap = 32;                    // best candidates looked at per frame
        internal const int RowMargin = 8;                   // rows kept free for the other blocks growing from one frame to the next
        internal const int NewPerFrame = 64;                // renderer lights read for the first time per frame (spreads a big first frame)
        internal const int RefreshPerFrame = 16;            // cached lights re-read round-robin per frame

        // eligibility (census and stats), in the order they are tested
        internal const int Ok = 0, SkipOff = 1, SkipHeld = 2, SkipType = 3, SkipHeightFog = 4, SkipNoise = 5, SkipCookie = 6, SkipCount = 7;
        // what the prefix does with one SetupSpotLight / SetupPointLight call
        internal const int ActPass = 0, ActSkip = 1, ActScale = 2;

        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<int> Lamps;
        internal static ConfigEntry<float> Strength, StartGap;

        /// <summary>Section "RT: 6. Lamps", after the light-shadow rows (RtConfig.Bind, before the presets: "Shaft lamps" is a preset row).</summary>
        internal static void Bind(ConfigFile c)
        {
            int o = 530;
            ConfigDescription D(string t, AcceptableValueBase r = null) => new ConfigDescription(t, r, new Redstone.ConfigurationManagerAttributes { Order = o-- });
            // the section constant at every call: the member check reads each Bind's section and key as string literals
            Enabled = c.Bind(RtLampsConfig.S6, "Light shafts", true, D(
                "The glowing dust halos and light cones of the brightest lamps near you are cut by walls, shelves and floors instead of " +
                "shining through them. Unblocked they look exactly as the game draws them. Flashlight beams stay the game's. Mostly " +
                "visible at night. Small cost."));
            Lamps = c.Bind(RtLampsConfig.S6, "Shaft lamps", 4, D(
                "How many lamps get ray-traced light shafts at a time (the brightest and nearest first). 0 = none. Set by the Quality " +
                "preset: Low 0, Medium 4, High 8, Max 16.", new AcceptableValueRange<int>(0, ShaftMax)));
            Strength = c.Bind(RtLampsConfig.S6, "Shaft shadow strength", 1f, D(
                "How strongly walls and objects block the light shafts (1 = fully, 0 = not at all, like the game).", new AcceptableValueRange<float>(0f, 1f)));
            StartGap = c.Bind(RtLampsConfig.S6, "Shaft start gap (m)", 0.10f, D(
                "The lamp's own housing up to this distance does not block its light shaft. Leave as is.", new AcceptableValueRange<float>(0f, 1f)));
        }

        // ============================================================================================ pure functions (tests)
        /// <summary>Why a renderer light is left to the game (Ok = a candidate). Off: the VolumetricLight or its light is off, the game
        /// does not prerender it, or its intensity is below the game's own 0.001 limit. Held: weapon flashlights and every held light
        /// (they stay on the game's beam). Type: anything but point and spot. Height fog, noise and own cookies: not in this version.</summary>
        internal static int Eligible(bool vlOn, bool needPrerender, bool lightOn, float intensity, LightType type, bool weaponFlashlight, bool held,
                                     bool heightFog, bool noise, bool hasCookie)
        {
            if (!vlOn || !needPrerender || !lightOn || !(intensity >= 0.001f)) return SkipOff;
            if (weaponFlashlight || held) return SkipHeld;
            if (type != LightType.Point && type != LightType.Spot) return SkipType;
            if (heightFog) return SkipHeightFog;
            if (noise) return SkipNoise;
            if (hasCookie) return SkipCookie;
            return Ok;
        }

        /// <summary>Estimated screen contribution: lum(C) x I x range² / max(d, range)² (full inside the range), 0 outside the view.</summary>
        internal static float Score(float lumIntensity, float range, float distance, bool inView)
        {
            if (!inView || !(lumIntensity > 0f) || !(range > 0f)) return 0f;
            float d = Mathf.Max(distance, range);
            return lumIntensity * range * range / (d * d);
        }

        /// <summary>Pick up to cap of n lamps by score; a lamp picked last frame counts StayBonus x its score. picked[] is in/out.
        /// Returns the count.</summary>
        internal static int PickCore(float[] score, bool[] picked, int n, int cap)
        {
            for (int i = 0; i < n; i++) { _eff[i] = score[i] > 0f ? score[i] * (picked[i] ? StayBonus : 1f) : 0f; picked[i] = false; }
            int got = 0;
            for (int r = 0; r < cap; r++)
            {
                int best = -1;
                for (int i = 0; i < n; i++) if (!picked[i] && _eff[i] > 0f && (best < 0 || _eff[i] > _eff[best])) best = i;
                if (best < 0) break;
                picked[best] = true; got++;
            }
            return got;
        }
        private static readonly float[] _eff = new float[MaxTracked];

        /// <summary>knobs.w resolution code of the game's VolumetricLightRenderer.Resolution (enum Full 0, Half 1, Quarter 2):
        /// Half 0, Quarter 1, Full ResOff (no rows).</summary>
        internal static int ResolutionCode(int resolution) => resolution == 1 ? ResHalf : resolution == 2 ? ResQuarter : ResOff;

        /// <summary>The game's volume buffer size for a resolution code at render size w x h (integer division, as the game).</summary>
        internal static void BufferSize(int w, int h, int resCode, out int bw, out int bh)
        {
            int div = resCode == ResQuarter ? 4 : 2;
            bw = w / div; bh = h / div;
        }

        /// <summary>RtFrameConstants.knobs.w: bits 0..11 kept, 12..19 row count (0..16), 20..21 resolution code, 22..23 map size code,
        /// 24..31 shadow strength x 255. No row = w0 unchanged (feature off this frame).</summary>
        internal static uint KnobsW(uint w0, int rows, int resCode, int mapCode, float strength)
        {
            if (rows <= 0 || resCode < 0) return w0;
            uint s = (uint)Mathf.RoundToInt(Mathf.Clamp01(strength) * 255f);
            return (w0 & 0xFFFu) | ((uint)Mathf.Min(rows, ShaftMax) << KnobShift) | ((uint)(resCode & 3) << ResShift)
                   | ((uint)(mapCode & 3) << MapShift) | (s << StrShift);
        }

        /// <summary>Shaft rows that fit after `otherRows` rows of the earlier blocks (shafts are last in priority).</summary>
        internal static int Fit(int otherRows, int want) => Fit(otherRows, want, false);

        /// <summary>Lamp-shaft rows that fit after `otherRows` rows of the earlier blocks when the sun-shaft row also wants a place:
        /// one budget for both, the sun row has priority (it keeps the row after the lamp-shaft rows while any row is left), the
        /// lamp-shaft rows are trimmed first.</summary>
        internal static int Fit(int otherRows, int want, bool sunRow)
        {
            int left = RtNative.MaxLights - Mathf.Max(otherRows, 0);
            if (sunRow && left > 0) left--;
            return Mathf.Clamp(want, 0, Mathf.Min(ShaftMax, Mathf.Max(0, left)));
        }

        /// <summary>The pick cap in OnPreCull, before this frame's other rows are known: the lamps setting, at most RT_SHAFT_MAX, and
        /// what last frame's other rows left free minus RowMargin.</summary>
        internal static int PickCap(int lamps, int lastOtherRows) =>
            Mathf.Clamp(lamps, 0, Mathf.Min(ShaftMax, Mathf.Max(0, RtNative.MaxLights - Mathf.Max(lastOtherRows, 0) - RowMargin)));

        /// <summary>What the prefix does with one call: the game's draw is only changed for the FPS renderer (not a scope) and only
        /// for a lamp in this frame's set; w = 1 skips it, 0 &lt; w &lt; 1 scales it.</summary>
        internal static int PrefixAction(bool isOptic, bool fpsRenderer, bool inSet, float w)
        {
            if (isOptic || !fpsRenderer || !inSet || !(w > 0f)) return ActPass;
            return w >= 1f ? ActSkip : ActScale;
        }

        /// <summary>The game's _LightColor for a lamp at weight w: light.color x light.intensity x (1 - w).</summary>
        internal static Color GameColor(Color c, float intensity, float w) => c * (intensity * (1f - Mathf.Clamp01(w)));

        /// <summary>A shaft row (ToastRT.h "light shafts"): colour = C x I x w (raw gamma, the game's _LightColor); spot cone
        /// cos((angle + 1) / 2), cookie projection cos(angle / 2), right axis packed like the light-shadow rows; the VolumetricLight's
        /// scattering, extinction, Mie g and step count; hardness = the start gap; cookie = the stable light id (never 0).</summary>
        internal static RtLightDesc Row(Vector3 pos, Vector3 forward, Vector3 right, bool spot, float range, float spotAngle, Color color,
                                        float intensity, float w, float scattering, float extinction, float mieG, int sampleCount, float startGap, uint id)
        {
            float k = intensity * Mathf.Clamp01(w);
            return new RtLightDesc
            {
                px = pos.x, py = pos.y, pz = pos.z, range = range,
                r = color.r * k, g = color.g * k, b = color.b * k,
                typeFlags = (spot ? RtNative.LightSpot : RtNative.LightPoint) | LightfShaft,
                dx = spot ? forward.x : 0f, dy = spot ? forward.y : 0f, dz = spot ? forward.z : 0f,
                cosOuter = spot ? Mathf.Cos((spotAngle + 1f) * 0.5f * Mathf.Deg2Rad) : -1f,
                cosInner = spot ? Mathf.Cos(spotAngle * 0.5f * Mathf.Deg2Rad) : -1f,
                sizeA = scattering, sizeB = extinction,
                tangentOct = spot ? RtDirect.PackOct(right) : 0u,
                boxX = mieG, boxY = (float)sampleCount, hardness = Mathf.Max(startGap, 0f),
                cookie = id == 0u ? 1u : id,
            };
        }

        /// <summary>Stable light id: the lamp table's id (RtDirect.LampId) when the light is a gathered lamp, else bit 30 + the light's
        /// instance id (never 0, never a lamp id, never a dynamic light's id with bit 31).</summary>
        internal static uint LightId(int lampIndex, int instanceId)
        {
            if (lampIndex >= 0) return RtDirect.LampId(lampIndex);
            uint v = 0x40000000u | ((uint)instanceId & 0x3FFFFFFFu);
            return v == 0x40000000u ? 0x40000001u : v;
        }

        // ============================================================================================ state
        private sealed class RefCmp : IEqualityComparer<VolumetricLight>
        {
            internal static readonly RefCmp I = new RefCmp();
            public bool Equals(VolumetricLight a, VolumetricLight b) => ReferenceEquals(a, b);
            public int GetHashCode(VolumetricLight o) => RuntimeHelpers.GetHashCode(o);
        }

        // cache of the renderer's lights (reference-keyed; the renderer's list is reordered whenever lights switch on and off)
        private struct Cand
        {
            public VolumetricLight vl; public Light light;
            public int reason, seen;                  // seen = frame counter of the last frame the light was in the renderer's list
            public Vector3 pos; public float range, lumI;
            public bool held, weapon, cookie;         // read once
        }
        private static Cand[] _c = new Cand[256];
        private static int _cN, _refresh, _frame;
        private static readonly Dictionary<VolumetricLight, int> _cIdx = new Dictionary<VolumetricLight, int>(256, RefCmp.I);

        // tracked lamps
        private static readonly VolumetricLight[] _sVl = new VolumetricLight[MaxTracked];
        private static readonly Light[] _sLight = new Light[MaxTracked];
        private static readonly float[] _sW = new float[MaxTracked], _sScore = new float[MaxTracked];
        private static readonly bool[] _sPicked = new bool[MaxTracked], _sSpot = new bool[MaxTracked];
        private static readonly uint[] _sId = new uint[MaxTracked];
        private static readonly int[] _sIdGen = new int[MaxTracked];
        private static int _sN;

        // this frame's set (slot indices, priority order) and its window (OnPreCull .. OnPostRender)
        private static readonly int[] _set = new int[ShaftMax];
        private static readonly bool[] _on = new bool[ShaftMax];
        private static int _setN;
        private static bool _commit, _filled;
        private static int _resCode = ResOff;
        private static bool _addOk;                         // this frame's readiness test passed (AddReady): the add may run
        private static VolumetricLightRenderer _renderer;   // the FPS camera's renderer (validated this frame)
        private static Camera _rendererCam;
        private static RenderTexture _volBuf;               // the game's volume buffer of this frame
        private static float _lastTime = -1f;
        private static int _lastOther;

        private static readonly RtLightDesc[] _rows = new RtLightDesc[ShaftMax];
        internal static int RowCount;        // rows of this frame (Fill -> knobs.w, RtLamps.Submit appends them before the sun row)

        /// <summary>The add can run this frame (RtSunShafts reads it in its OnPreCull, after ours).</summary>
        internal static bool AddReadyNow => _addOk && !Broken;
        /// <summary>The game buffer's resolution code of this frame (0 half, 1 quarter; valid while AddReadyNow).</summary>
        internal static int ResCode => _resCode;

        // heap of the best candidates
        private static readonly int[] _hi = new int[HeapCap];
        private static readonly float[] _hs = new float[HeapCap];
        private static readonly Plane[] _planes = new Plane[6];

        // add resources
        private static bool _fmtLogged;
        private static RenderTexture _quarterRT;

        // stats
        private static readonly int[] _stSkip = new int[SkipCount];
        private static int _stFrames, _stPicked, _stFading, _stRows, _stTrim, _stList, _stSkipped, _stGameFirst, _stOursFirst;
        private static long _stTicks;
        private static float _lastLog = -100f;
        private static string _whyOff = "", _whyLogged = "";   // constant strings only
        private static bool _censusDone, _orderLogged, _fullLogged, _sizeLogged;

        internal static bool Broken;
        private static bool Native => RtHost.NativeLightShafts;
        private static bool Wanted => Native && !Broken && !(RtHost.NativeShaftCookie && RtShaftCookie.Failed) && Enabled != null && Enabled.Value
                                      && RtFrame.I(Lamps, 4) > 0;

        /// <summary>RT_FF_LIGHTS: the native side copies the light rows only with it (also with lamp bounce off).</summary>
        internal static uint FrameFlags() => _setN > 0 || RowCount > 0 ? RtNative.FfLights : RtSunShafts.FrameFlags();   // ... or the sun-shaft row

        // ---- field refs (bound by Install; nothing in the type initializer touches the game)
        private static AccessTools.FieldRef<VolumetricLight, CommandBuffer> _cbRef;
        private static AccessTools.FieldRef<VolumetricLight, Material> _matRef;
        private static AccessTools.FieldRef<VolumetricLight, Light> _lightRef;
        private static AccessTools.FieldRef<VolumetricLight, bool> _weaponRef;
        private static AccessTools.FieldRef<VolumetricLightRenderer, Material> _blitRef;
        private static int _lightColorId = -1;
        internal static bool Hooked;

        // ============================================================================================ guarded entry points
        /// <summary>RtCamera.OnPreCull (frame decided to draw): validate the add, pick, fade, decide this frame's set.</summary>
        internal static void SafePreCull(Camera cam)
        {
            _setN = 0; _commit = false; _filled = false; RowCount = 0; _addOk = false;
            if (Broken || !Native || !Hooked) return;
            try { PreCull(cam); }
            catch (Exception e) { Fault("PreCull", e); }
        }

        /// <summary>RtCamera.Fill (after RtDirect.SafeFill): this frame's rows, trimmed to the rows left; knobs.w bits 12..31.</summary>
        internal static void SafeFill(ref RtFrameConstants g)
        {
            RowCount = 0;
            if (Broken || !_commit) { _filled = true; return; }
            try { Fill(ref g); }
            catch (Exception e) { Fault("Fill", e); RowCount = 0; g.knobs.w &= 0xFFFu; }
            _filled = true;
        }

        /// <summary>RtCamera.RecordOut, right after FRAME_END: add the shafts into the game's volume buffer.</summary>
        internal static void RecordAdd(CommandBuffer b)
        {
            bool lamps = _commit && RowCount > 0, sun = RtSunShafts.RowSent;
            if (Broken || !_addOk || !(lamps || sun)) return;
            try
            {
                Texture2D src = RtFrame.ShaftsTex;
                if (src == null || _volBuf == null) { EndFrame(); return; }
                // Never the game's Hidden/BlitAdd: that shader reads its destination through a named GrabPass ("_SourceTex"),
                // which Unity grabs only once per frame, at the first draw that uses it. An add of ours would be that first draw,
                // so the game's own composite (BlitAdd of the volume buffer onto the frame at BeforeImageEffects) would reuse our
                // grab of the half-resolution volume buffer instead of the frame: frame = shafts + 0, a black picture.
                // No built-in shader in the game's build adds a texture (checked in game: Legacy Particles/Additive draws nothing,
                // Particles/Standard Unlit replaces, the others are absent), so the add is texture copies: the native merge
                // (shafts-merge), or without it a copy, exact while the game draws no volumetric light (its buffer then holds
                // just its clear (0, 0, 0, 1) and our texture is (rgb, a = 1)). Quarter resolution: the valid top-left region.
                if (_mergeNow)
                {
                    // shafts-merge: texture 8 now holds the game's buffer + our shafts (native list C, at FRAME_END): copy it back
                    b.CopyTexture(src, 0, 0, 0, 0, _volBuf.width, _volBuf.height, _volBuf, 0, 0, 0, 0);
                }
                else b.CopyTexture(src, 0, 0, 0, 0, _volBuf.width, _volBuf.height, _volBuf, 0, 0, 0, 0);   // copy mode (no merge)
            }
            catch (Exception e) { Fault("RecordAdd", e); }
        }

        /// <summary>RtCamera.OnPostRender, and the PreRender paths that record nothing: the window closes, every game draw is the
        /// game's again.</summary>
        internal static void EndFrame() { _setN = 0; _commit = false; RtSunShafts.EndFrame(); }

        /// <summary>Detach / RT off / A-B: every game draw untouched, fades forgotten (the next start fades in again).</summary>
        internal static void Reset()
        {
            ResetLamps();
            _addOk = false;
            _renderer = null; _rendererCam = null; _volBuf = null;
            try { RtSunShafts.Reset(); } catch (Exception) { }   // the sun row too (fades in again at the next start)
        }

        /// <summary>The lamp part only (the add stays ready for the sun row): no set, tracked lamps and fades forgotten.</summary>
        private static void ResetLamps()
        {
            _setN = 0; _commit = false; RowCount = 0;
            for (int i = 0; i < MaxTracked; i++) { _sVl[i] = null; _sLight[i] = null; _sW[i] = 0f; _sPicked[i] = false; _sScore[i] = 0f; }
            _sN = 0; _lastTime = -1f; _lastOther = 0;
        }

        /// <summary>RtScene raid end: forget the raid's lights (no reference to destroyed objects kept), census again next raid.</summary>
        internal static void EndRaid()
        {
            Reset();
            for (int i = 0; i < _cN; i++) _c[i] = default(Cand);
            _cN = 0; _refresh = 0; _cIdx.Clear();
            _censusDone = false; _orderLogged = false; _fullLogged = false; _sizeLogged = false;
            Broken = false;   // off for one raid only
            FreeQuarter();
            try { RtSunShafts.EndRaid(); } catch (Exception) { }   // sun shafts: census again, an error forgotten
        }

        private static void Fault(string where, Exception e)
        {
            if (Broken) return;
            Broken = true;
            try { Reset(); } catch (Exception) { }
            RtModule.Log("[shafts] error in " + where + ", ray-traced light shafts (lamps and sun) off for this raid (the game's own light shafts stay): " + e);
        }

        // ============================================================================================ OnPreCull
        private static void PreCull(Camera cam)
        {
            long t0 = Stopwatch.GetTimestamp();
            _frame++;
            float now = Time.unscaledTime, dt = _lastTime < 0f ? 0f : Mathf.Min(now - _lastTime, 0.25f);
            _lastTime = now;
            VolumetricLightRenderer r = Renderer(cam);
            if (r == null) { Idle("the game's volumetric lights are off"); return; }
            if (!_censusDone) { _censusDone = true; Census(r); }
            bool lamps = Wanted;
            if (!lamps && !RtSunShafts.WantsAdd) { Idle(Broken ? "off after an error" : "off"); return; }
            string why = AddReady(r);   // one readiness test for the lamp rows and the sun row
            _addOk = why == null;
            if (!lamps) { Idle(Broken ? "off after an error" : "off"); return; }
            if (why != null) { Idle(why); return; }
            // shaft-cookie: no lamp row before the DLL has the game's spot cookie (the sun row does not need it; the add stays ready)
            if (RtHost.NativeShaftCookie && !RtShaftCookie.Ensure(r)) { Idle(RtShaftCookie.Failed ? "the spot-light cookie could not be read" : "waiting for the spot-light cookie"); return; }

            List<VolumetricLight> list = r.Lights;
            _stList += list != null ? list.Count : 0;
            int hn = Candidates(cam, list);
            Track(hn);
            int cap = PickCap(RtFrame.I(Lamps, 4), _lastOther);
            _stPicked += PickCore(_sScore, _sPicked, _sN, cap);
            for (int i = 0; i < _sN; i++) _sW[i] = RtDirect.FadeStep(_sW[i], _sPicked[i], dt, FadeSeconds);
            BuildSet();
            Compact();
            _commit = _setN > 0;
            _stFrames++;
            _stTicks += Stopwatch.GetTimestamp() - t0;
            StatsTick();
        }

        private static void Idle(string why)
        {
            _whyOff = why;
            if (_sN > 0) ResetLamps();   // the add (renderer, buffer) stays for the sun row
            StatsTick();
        }

        /// <summary>The FPS camera's VolumetricLightRenderer, if it renders: GetComponent once per camera.</summary>
        private static VolumetricLightRenderer Renderer(Camera cam)
        {
            if (cam == null || !ReferenceEquals(cam, RtFrame.Cam)) return null;
            if (!ReferenceEquals(cam, _rendererCam) || _renderer == null)
            {
                _rendererCam = cam;
                _renderer = cam.GetComponent<VolumetricLightRenderer>();
            }
            VolumetricLightRenderer r = _renderer;
            if (r == null || !r.isActiveAndEnabled || !r.IsOn || r.IsOptic) return null;
            return r;
        }

        /// <summary>Everything the add needs this frame; null = ready, else the reason (constant strings).</summary>
        private static string AddReady(VolumetricLightRenderer r)
        {
            _resCode = ResolutionCode((int)r.Resolution);
            if (_resCode == ResOff)
            {
                if (!_fullLogged) { _fullLogged = true; RtModule.Log("[shafts] the game's volumetric lights run at Full resolution: light shafts stay the game's (only Half and Quarter are supported)"); }
                return "volumetric resolution Full";
            }
            Texture2D tex = RtFrame.ShaftsTex;
            if (tex == null) return "no shafts texture";
            int w = RtFrame.W, h = RtFrame.H, bw, bh;
            if (tex.width != w / 2 || tex.height != h / 2) return "shafts texture size";
            BufferSize(w, h, _resCode, out bw, out bh);
            RenderTexture vb = r.GetVolumeLightBuffer();
            if (vb == null || vb.width != bw || vb.height != bh)
            {
                if (!_sizeLogged)
                {
                    _sizeLogged = true;
                    RtModule.Log("[shafts] the game's volume buffer is " + (vb == null ? "missing" : vb.width + "x" + vb.height) + ", expected " + bw + "x" + bh
                                 + " at render size " + w + "x" + h + ": light shafts stay the game's while it differs");
                }
                return "volume buffer size";
            }
            bool merge = MergeAvailable;
            if (merge && vb.format != RenderTextureFormat.ARGBHalf)
            {
                if (!_fmtLogged) { _fmtLogged = true; RtModule.Log("[shafts] the game's volume buffer is " + vb.format + ", not ARGBHalf: no merge (texture copies)"); }
                merge = false;
            }
            if (merge) { _volBuf = vb; return null; }   // exact also with the game's own volumetric lights present
            {
                // copy mode (no additive material passed the check): exact only for an ARGBHalf buffer that holds just the game's
                // clear, i.e. while the game draws no volumetric light of its own this frame; otherwise the shafts stay the game's
                if (vb.format != RenderTextureFormat.ARGBHalf)
                {
                    if (!_fmtLogged) { _fmtLogged = true; RtModule.Log("[shafts] the game's volume buffer is " + vb.format + ", not ARGBHalf: shafts stay the game's (copy mode)"); }
                    return "volume buffer format";
                }
                List<VolumetricLight> gameLights = r.Lights;
                if (gameLights != null && gameLights.Count > 0) return "the game draws volumetric lights (copy mode)";
            }
            AddMode = "copy";
            _volBuf = vb;
            return null;
        }

        internal static string AddMode = "-";   // "merge" (native shafts-merge) or "copy"

        // ---- shafts-merge (feature "shafts-merge"; without it the copy mode): before FRAME_END the
        // game's volume buffer is copied into RT_SHARED_SHAFTS_GAME, native list C writes RT_SHARED_SHAFTS = that copy + this
        // frame's shafts (lights.w bit 30), and after FRAME_END RT_SHARED_SHAFTS is copied back over the game's buffer. Exact with
        // or without the game's own volumetric lights; texture copies only (no blend, no GrabPass).
        private static bool _mergeNow;   // this frame's add goes through the merge (FillMerge -> RecordPreEnd / RecordAdd)
        internal static bool MergeAvailable => RtHost.NativeShaftsMerge && RtFrame.ShaftsGameTex != null && RtFrame.ShaftsTex != null
                                               && RtFrame.ShaftsGameTex.width == RtFrame.ShaftsTex.width && RtFrame.ShaftsGameTex.height == RtFrame.ShaftsTex.height;

        /// <summary>RtCamera.Fill, after RtShafts.SafeFill and RtSunShafts.SafeFill: lights.w bit 30 when this frame adds through the
        /// merge (rows sent, add ready, no additive material).</summary>
        internal static void FillMerge(ref RtFrameConstants g)
        {
            _mergeNow = false;
            bool lamps = _commit && RowCount > 0, sun = RtSunShafts.RowSent;
            if (Broken || !_addOk || !(lamps || sun) || !MergeAvailable || _volBuf == null) return;
            g.lights.w |= RtNative.LightsWShaftMerge;
            _mergeNow = true;
            AddMode = "merge";
        }

        /// <summary>RtCamera.RecordOut, right before the FRAME_END event: the game's volume buffer (its own volumetric lights of this
        /// frame) into RT_SHARED_SHAFTS_GAME for the native merge.</summary>
        internal static void RecordPreEnd(CommandBuffer b)
        {
            if (!_mergeNow) return;
            try
            {
                Texture2D game = RtFrame.ShaftsGameTex;
                if (game == null || _volBuf == null) { _mergeNow = false; return; }
                b.CopyTexture(_volBuf, 0, 0, 0, 0, _volBuf.width, _volBuf.height, game, 0, 0, 0, 0);
            }
            catch (Exception e) { Fault("RecordPreEnd", e); _mergeNow = false; }
        }

        private static void FreeQuarter()
        {
            if (_quarterRT != null) { if (_quarterRT.IsCreated()) _quarterRT.Release(); UnityEngine.Object.Destroy(_quarterRT); }
            _quarterRT = null;
        }

        // ---- candidates: one pass over the renderer's list against the cache; the best HeapCap into _hi / _hs
        private static int Candidates(Camera cam, List<VolumetricLight> list)
        {
            if (list == null) return 0;
            Vector3 cp = cam.transform.position;
            GeometryUtility.CalculateFrustumPlanes(cam, _planes);
            int hn = 0, fresh = 0;
            for (int j = 0; j < list.Count; j++)
            {
                VolumetricLight vl = list[j];
                if (ReferenceEquals(vl, null)) continue;
                int i;
                if (!_cIdx.TryGetValue(vl, out i))
                {
                    if (fresh >= NewPerFrame) continue;   // read on a later frame
                    fresh++;
                    i = NewCand(vl);
                    if (i < 0) continue;
                }
                ref Cand c = ref _c[i];
                c.seen = _frame;
                _stSkip[c.reason]++;
                if (c.reason != Ok) continue;
                float s = Score(c.lumI, c.range, Vector3.Distance(c.pos, cp), RtDirect.SphereInFrustum(_planes, c.pos, c.range));
                if (s > 0f) RtDirect.HeapAdd(_hi, _hs, ref hn, HeapCap, i, s);
            }
            // round-robin refresh of the cache (lamps switching, moving, changing colour)
            for (int k = 0; k < RefreshPerFrame && _cN > 0; k++)
            {
                if (_refresh >= _cN) _refresh = 0;
                Refresh(ref _c[_refresh++]);
            }
            return hn;
        }

        private static int NewCand(VolumetricLight vl)
        {
            // grows a few times per raid at most; never purged here (the heap of this pass holds cache indices; StatsTick purges)
            if (_cN >= _c.Length) { Cand[] a = new Cand[_c.Length * 2]; Array.Copy(_c, a, _cN); _c = a; }
            int i = _cN++;
            _c[i] = new Cand { vl = vl, seen = _frame };
            ref Cand c = ref _c[i];
            c.light = _lightRef != null ? _lightRef(vl) : null;
            c.weapon = _weaponRef != null && _weaponRef(vl);
            c.cookie = c.light != null && c.light.cookie != null;
            c.held = c.light != null && (c.light.GetComponentInParent<TacticalComboVisualController>() != null || RtSrcTactical.DirectBeams.Contains(c.light));
            Refresh(ref c);
            _cIdx[vl] = i;
            return i;
        }

        private static void Refresh(ref Cand c)
        {
            VolumetricLight vl = c.vl;
            Light l = c.light;
            if (vl == null || l == null) { c.reason = SkipOff; return; }
            if (!c.held && RtSrcTactical.DirectBeams.Contains(l)) c.held = true;
            Color col = l.color;
            float I = l.intensity;
            c.reason = Eligible(vl.isActiveAndEnabled, vl.NeedToPrerender, l.isActiveAndEnabled, I, l.type, c.weapon, c.held, vl.HeightFog, vl.Noise, c.cookie);
            c.pos = l.transform.position;
            c.range = l.range;
            c.lumI = (0.2126f * col.r + 0.7152f * col.g + 0.0722f * col.b) * I;
        }

        /// <summary>Drops cache entries not in the renderer's list for 300 frames (no allocation: the dictionary is re-filled).</summary>
        private static void Purge()
        {
            int o = 0;
            for (int i = 0; i < _cN; i++)
            {
                if (_c[i].vl == null || _frame - _c[i].seen > 300) continue;
                if (o != i) _c[o] = _c[i];
                o++;
            }
            for (int i = o; i < _cN; i++) _c[i] = default(Cand);
            _cN = o; _refresh = 0;
            _cIdx.Clear();
            for (int i = 0; i < _cN; i++) _cIdx[_c[i].vl] = i;
        }

        // ---- tracked lamps: heap members get a slot and their score; every tracked lamp is checked live
        private static void Track(int hn)
        {
            for (int i = 0; i < _sN; i++) _sScore[i] = 0f;
            for (int h = 0; h < hn; h++)
            {
                ref Cand c = ref _c[_hi[h]];
                int s = Slot(c.vl, c.light);
                if (s >= 0) _sScore[s] = _hs[h];
            }
            int gen = RtLamps.Generation;
            for (int i = 0; i < _sN; i++)
            {
                if (!(_sScore[i] > 0f) && !(_sW[i] > 0f) && !_sPicked[i]) continue;
                VolumetricLight vl = _sVl[i];
                Light l = _sLight[i];
                bool live = vl != null && l != null && vl.isActiveAndEnabled && vl.NeedToPrerender && l.isActiveAndEnabled && l.intensity >= 0.001f;
                if (!live) { _sScore[i] = 0f; _sW[i] = 0f; _sPicked[i] = false; continue; }   // switched off / destroyed: gone at once
                if (_sIdGen[i] != gen) { _sIdGen[i] = gen; _sId[i] = LightId(RtLamps.LampIndexOfLight(l), l.GetInstanceID()); }
            }
        }

        private static int Slot(VolumetricLight vl, Light l)
        {
            for (int i = 0; i < _sN; i++) if (ReferenceEquals(_sVl[i], vl)) return i;
            if (_sN >= MaxTracked || l == null) return -1;
            int k = _sN++;
            _sVl[k] = vl; _sLight[k] = l; _sW[k] = 0f; _sPicked[k] = false; _sScore[k] = 0f;
            _sSpot[k] = l.type == LightType.Spot;
            _sIdGen[k] = RtLamps.Generation;
            _sId[k] = LightId(RtLamps.LampIndexOfLight(l), l.GetInstanceID());
            return k;
        }

        /// <summary>This frame's set: picked lamps by score, then lamps fading out by weight, at most RT_SHAFT_MAX; a fading lamp that
        /// does not fit goes back to the game at once.</summary>
        private static void BuildSet()
        {
            _setN = 0;
            for (int pass = 0; pass < 2; pass++)
                while (_setN < ShaftMax)
                {
                    int best = -1;
                    for (int i = 0; i < _sN; i++)
                    {
                        if (!(_sW[i] > 0f) || _sPicked[i] != (pass == 0) || InSet(i)) continue;
                        float k = pass == 0 ? _sScore[i] : _sW[i];
                        if (best < 0 || k > (pass == 0 ? _sScore[best] : _sW[best])) best = i;
                    }
                    if (best < 0) break;
                    _on[_setN] = true;
                    _set[_setN++] = best;
                    if (pass == 1) _stFading++;
                }
            for (int i = 0; i < _sN; i++) if (_sW[i] > 0f && !InSet(i)) _sW[i] = 0f;
        }

        private static bool InSet(int slot)
        {
            for (int k = 0; k < _setN; k++) if (_set[k] == slot) return true;
            return false;
        }

        private static void Compact()
        {
            int o = 0;
            for (int i = 0; i < _sN; i++)
            {
                bool keep = _sVl[i] != null && (_sW[i] > 0f || _sPicked[i] || _sScore[i] > 0f);
                if (!keep) continue;
                if (o != i)
                {
                    _sVl[o] = _sVl[i]; _sLight[o] = _sLight[i]; _sW[o] = _sW[i]; _sScore[o] = _sScore[i]; _sPicked[o] = _sPicked[i];
                    _sSpot[o] = _sSpot[i]; _sId[o] = _sId[i]; _sIdGen[o] = _sIdGen[i];
                    for (int k = 0; k < _setN; k++) if (_set[k] == i) _set[k] = o;
                }
                o++;
            }
            for (int i = o; i < _sN; i++) { _sVl[i] = null; _sLight[i] = null; _sW[i] = 0f; _sPicked[i] = false; _sScore[i] = 0f; }
            _sN = o;
        }

        // ============================================================================================ rows
        /// <summary>The rows before the shaft block this frame: lamps (lights.x), hints (reserved0.y), the light-shadow rows and the
        /// area-light records (2 rows each; RtAreaShadows.SafeFill runs before). = RtShaftFirst() - lights.z on the native side.</summary>
        internal static int OtherRows(ref RtFrameConstants g) => OtherRows((int)g.lights.x, (int)g.reserved0.y, RtDirect.RowCount + RtDirect.ManyCount, RtAreaShadows.RecordCount);

        /// <summary>Pure: lamps + hints + light-shadow rows + 2 x area records.</summary>
        internal static int OtherRows(int lamps, int hints, int directRows, int areaRecords) =>
            Mathf.Max(lamps, 0) + Mathf.Max(hints, 0) + Mathf.Max(directRows, 0) + 2 * Mathf.Max(areaRecords, 0);

        private static void Fill(ref RtFrameConstants g)
        {
            long t0 = Stopwatch.GetTimestamp();
            int other = OtherRows(ref g);
            _lastOther = other;
            int fit = Fit(other, _setN, RtSunShafts.Wanted), n = 0;   // the sun row keeps its place; lamp rows are trimmed first
            float gap = RtFrame.F(StartGap, 0.10f);
            for (int k = 0; k < _setN; k++)
            {
                int i = _set[k];
                VolumetricLight vl = _sVl[i];
                Light l = _sLight[i];
                if (n >= fit || vl == null || l == null) { _on[k] = false; if (n >= fit) { _stTrim++; _sW[i] = 0f; } continue; }   // the game draws it again
                Transform t = l.transform;
                _rows[n++] = Row(t.position, t.forward, t.right, _sSpot[i], l.range, l.spotAngle, l.color, l.intensity, _sW[i],
                                 vl.ScatteringCoef, vl.ExtinctionCoef, vl.MieG, vl.SampleCount, gap, _sId[i]);
            }
            RowCount = n;
            if (n == 0) { _commit = false; _setN = 0; }
            g.knobs.w = KnobsW(g.knobs.w, n, _resCode, MapCode512, RtFrame.F(Strength, 1f));
            _stRows += n;
            _stTicks += Stopwatch.GetTimestamp() - t0;
        }

        /// <summary>RtLamps.Submit: append this frame's rows at desc[start..] (after every other block); returns how many.</summary>
        internal static int CopyRows(RtLightDesc[] desc, int start)
        {
            int n = 0;
            for (int i = 0; i < RowCount && start + n < desc.Length; i++) desc[start + n++] = _rows[i];
            return n;
        }

        // ============================================================================================ the game's draw (Harmony)
        /// <summary>Called by RtModule: prefix + postfix on VolumetricLight.SetupSpotLight and SetupPointLight. Never throws; without
        /// them the feature stays off (the game draws every light shaft).</summary>
        internal static void Install(Harmony h, Action<string> warn)
        {
            try
            {
                _cbRef = AccessTools.FieldRefAccess<VolumetricLight, CommandBuffer>("_commandBuffer");
                _matRef = AccessTools.FieldRefAccess<VolumetricLight, Material>("_volumetricMaterial");
                _lightRef = AccessTools.FieldRefAccess<VolumetricLight, Light>("_light");
                _weaponRef = AccessTools.FieldRefAccess<VolumetricLight, bool>("_weaponFlashlight");
                _blitRef = AccessTools.FieldRefAccess<VolumetricLightRenderer, Material>("_blitAddMaterial");
                Type[] args = { typeof(VolumetricLightRenderer), typeof(Matrix4x4) };
                var spot = AccessTools.DeclaredMethod(typeof(VolumetricLight), nameof(VolumetricLight.SetupSpotLight), args);
                var point = AccessTools.DeclaredMethod(typeof(VolumetricLight), nameof(VolumetricLight.SetupPointLight), args);
                if (spot == null || point == null) throw new MissingMethodException("VolumetricLight.SetupSpotLight / SetupPointLight(VolumetricLightRenderer, Matrix4x4)");
                var pre = new HarmonyMethod(AccessTools.Method(typeof(RtShafts), nameof(SetupPrefix)));
                var post = new HarmonyMethod(AccessTools.Method(typeof(RtShafts), nameof(SetupPostfix)));
                h.Patch(spot, prefix: pre, postfix: post);
                h.Patch(point, prefix: pre, postfix: post);
                Hooked = true;
                RtModule.Log("[shafts] hooks installed (VolumetricLight.SetupSpotLight / SetupPointLight)");
            }
            catch (Exception e)
            {
                Hooked = false;
                warn?.Invoke("[shafts] hooks not installed (" + e.Message + "): ray-traced light shafts off, the game draws its own");
            }
        }

        /// <summary>The slot of a lamp in this frame's set for the FPS renderer, or -1 (cheap: at most 16 reference compares).</summary>
        private static int SetSlot(VolumetricLight vl)
        {
            for (int k = 0; k < _setN; k++) if (_on[k] && ReferenceEquals(_sVl[_set[k]], vl)) return _set[k];
            return -1;
        }

        // VolumetricLightRenderer.OnPreRender -> VolumetricLightPreRender -> SetupSpotLight / SetupPointLight (every camera with a
        // renderer, scopes included). false = the game's draw of this lamp is skipped this frame.
        private static bool SetupPrefix(VolumetricLight __instance, VolumetricLightRenderer renderer)
        {
            if (_setN == 0 || !_commit || Broken) return true;
            try
            {
                if (renderer == null || renderer.IsOptic || !ReferenceEquals(renderer, _renderer)) return true;   // scopes: untouched
                int s = SetSlot(__instance);
                if (s < 0) return true;
                int act = PrefixAction(renderer.IsOptic, true, true, _sW[s]);
                if (!_orderLogged) { _orderLogged = true; RtModule.Log("[shafts] the game's volumetric pass runs " + (_filled ? "after" : "before") + " our frame setup (both are handled)"); }
                if (_filled) _stOursFirst++; else _stGameFirst++;
                if (act != ActSkip) return true;
                CommandBuffer cb = _cbRef != null ? _cbRef(__instance) : null;
                if (cb != null) cb.Clear();   // the light's own AfterShadowMap buffer must not keep last frame's draw
                _stSkipped++;
                return false;
            }
            catch (Exception e) { Fault("SetupPrefix", e); return true; }
        }

        // after the game's draw of a lamp fading in or out: its colour x (1 - w), set the way the game sets it
        private static void SetupPostfix(VolumetricLight __instance, VolumetricLightRenderer renderer)
        {
            if (_setN == 0 || !_commit || Broken) return;
            try
            {
                if (renderer == null || renderer.IsOptic || !ReferenceEquals(renderer, _renderer)) return;
                int s = SetSlot(__instance);
                if (s < 0 || PrefixAction(false, true, true, _sW[s]) != ActScale) return;
                Material m = _matRef != null ? _matRef(__instance) : null;
                Light l = _lightRef != null ? _lightRef(__instance) : null;
                if (m == null || l == null) return;
                if (_lightColorId == -1) _lightColorId = Shader.PropertyToID("_LightColor");
                Color c = GameColor(l.color, l.intensity, _sW[s]);
                if (_sSpot[s]) m.SetVector(_lightColorId, c); else m.SetColor(_lightColorId, c);   // SetupSpotLight: SetVector, SetupPointLight: SetColor
            }
            catch (Exception e) { Fault("SetupPostfix", e); }
        }

        // ============================================================================================ log
        /// <summary>Once per raid (first frame with the FPS renderer): every VolumetricLight of the scene by kind. Allocates: once.</summary>
        private static void Census(VolumetricLightRenderer r)
        {
            try
            {
                long hs = RtHitch.Begin();
                VolumetricLight[] all = RtScene.VolumetricLightsNow() ?? UnityEngine.Object.FindObjectsOfType<VolumetricLight>(true);   // 1.4: the read's census + the players' lights (search only as the fallback)
                RtHitch.End(hs, "search.shafts-census");
                int point = 0, spot = 0, dir = 0, other = 0, cookie = 0, fog = 0, noise = 0, shadows = 0, weapon = 0, held = 0, active = 0;
                int[] hist = new int[5];   // sample count <= 4, 5-8, 9-16, 17-32, 33-64
                foreach (VolumetricLight vl in all)
                {
                    if (vl == null) continue;
                    Light l = vl.GetComponent<Light>();
                    if (l == null) { other++; continue; }
                    if (l.type == LightType.Point) point++; else if (l.type == LightType.Spot) spot++; else if (l.type == LightType.Directional) dir++; else other++;
                    if (l.cookie != null) cookie++;
                    if (vl.HeightFog) fog++;
                    if (vl.Noise) noise++;
                    if (l.shadows != LightShadows.None) shadows++;
                    if (_weaponRef != null && _weaponRef(vl)) weapon++;
                    if (l.GetComponentInParent<TacticalComboVisualController>(true) != null) held++;
                    if (vl.isActiveAndEnabled && vl.NeedToPrerender) active++;
                    int sc = vl.SampleCount;
                    hist[sc <= 4 ? 0 : sc <= 8 ? 1 : sc <= 16 ? 2 : sc <= 32 ? 3 : 4]++;
                }
                var sb = new StringBuilder(400);
                sb.Append("[shafts] census: ").Append(all.Length).Append(" volumetric lights (").Append(active).Append(" drawn now, ")
                  .Append(r.Lights != null ? r.Lights.Count : 0).Append(" in the renderer's list): point ").Append(point).Append(", spot ").Append(spot)
                  .Append(", directional ").Append(dir).Append(", other ").Append(other).Append("; own cookie ").Append(cookie).Append(", no cookie ").Append(all.Length - cookie)
                  .Append("; height fog ").Append(fog).Append(", noise ").Append(noise).Append("; game shadows on ").Append(shadows).Append(", off ").Append(all.Length - shadows)
                  .Append("; weapon flashlights ").Append(weapon).Append(", held devices ").Append(held)
                  .Append("; sample counts <=4 ").Append(hist[0]).Append(", 5-8 ").Append(hist[1]).Append(", 9-16 ").Append(hist[2]).Append(", 17-32 ").Append(hist[3]).Append(", 33-64 ").Append(hist[4])
                  .Append("; resolution ").Append(r.Resolution).Append("; feature ").Append(Wanted ? "on, up to " + RtFrame.I(Lamps, 4) + " lamps" : "off");
                RtModule.Log(sb.ToString());
            }
            catch (Exception e) { RtModule.Log("[shafts] census failed: " + e.Message); }
        }

        private static readonly string[] SkipName = { "candidates", "off", "held", "type", "height fog", "noise", "own cookie" };

        private static void StatsTick()
        {
            float now = Time.unscaledTime;
            if (now - _lastLog < 10f) return;
            _lastLog = now;
            if (_stFrames > 0)
            {
                float f = _stFrames;
                double ms = _stTicks * 1000.0 / Stopwatch.Frequency / f;
                var sb = new StringBuilder(320);   // once per 10 s
                sb.Append("[shafts] ").Append(_stFrames).Append(" frames: rows ").Append((_stRows / f).ToString("0.00")).Append(" per frame (picks ").Append(_stPicked)
                  .Append(", fading ").Append((_stFading / f).ToString("0.00")).Append(" per frame), trimmed by the 256-row budget ").Append(_stTrim)
                  .Append(", game draws skipped ").Append((_stSkipped / f).ToString("0.00")).Append(" per frame; renderer lights ").Append((_stList / f).ToString("0.0")).Append(" per frame:");
                for (int i = 0; i < SkipCount; i++) sb.Append(i == 0 ? " " : ", ").Append(SkipName[i]).Append(' ').Append((_stSkip[i] / f).ToString("0.0"));
                sb.Append("; add ").Append(AddMode).Append("; resolution ").Append(_resCode == ResQuarter ? "quarter" : _resCode == ResHalf ? "half" : "full (off)")
                  .Append("; game pass before / after our setup ").Append(_stGameFirst).Append(" / ").Append(_stOursFirst)
                  .Append("; main thread ").Append(ms.ToString("0.000")).Append(" ms per frame; up to ").Append(RtFrame.I(Lamps, 4)).Append(" lamps");
                RtModule.Log(sb.ToString());
            }
            else if (!ReferenceEquals(_whyOff, _whyLogged) && Native && Enabled != null && Enabled.Value && RtFrame.I(Lamps, 4) > 0 && _censusDone)
            {
                _whyLogged = _whyOff;   // each reason once, when it changes
                RtModule.Log("[shafts] not running: " + _whyOff);
            }
            _stFrames = _stPicked = _stFading = _stRows = _stTrim = _stList = _stSkipped = _stGameFirst = _stOursFirst = 0;
            for (int i = 0; i < SkipCount; i++) _stSkip[i] = 0;
            _stTicks = 0;
            if (_cN > 0) Purge();
        }
    }
}
