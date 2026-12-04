// RtAreaShadows.cs - ray-traced shadows for the game's AreaLight panels (The Lab's ceiling lights). The game keeps drawing
// every panel (Hidden/AreaLight, CameraEvent.AfterImageEffectsOpaque, after our composite); this file picks the panels whose light
// gets a shadow, sends them to ToastRT.dll as "records" of two light rows, and owns the second apply point, where the native side
// takes the shadowed part of each panel's light out of the colour: colour = max(colour - f x sum_i w_i B_i, 0) (ToastRT.h, "area-light shadows
// area-light shadows"). No game state is changed.
//
// Panels: the AreaLights of RtLamps' table (no scene scan of our own). Eligible: not m_Spot, not m_Shadows (the game's own shadow
// map), not ambient / negative (RtLamps already leaves those out), no ShadowRendererToDraw (its stencil cannot be reproduced), not an
// empty ShadowCube. The static data (geometry, ShadowCube / InvertedShadowCube boxes, feathers, specular) is read once per raid,
// sliced to 0.5 ms per frame, into a panel table; the census is logged once as "[area] ...". The geometry comes from world space
// (TransformVector of the local axes), so a scaled parent scales the panel and its clip box as in the game. A ShadowCube with
// IsShadowCubeAnimated is read again every frame the panel is near.
// Per frame (FPS camera OnPreRender, RtCamera.Fill, after the lights' own PreCull; m_Intensity is the value the game draws with):
//   a panel is a candidate while m_Intensity > 0, it is active and enabled, its clip box (and its ShadowCube, if any) meets the view
//   and the clip box is within ReachMetres; score = m_Intensity x lum(m_Color) x panel area / max(d², 1). Up to "Area-light panels
//   per frame" are picked, last frame's picks at StayBonus x their score; weights fade in and out over FadeSeconds; w = fade x
//   "Area-light shadow strength" (main row cosOuter). Picked records first (by score), then the ones fading out.
// Row budget (shared 256 rows, RtDirect.RowBudget): lamps > hints > exact > area > stochastic. The records are trimmed from the
//   lowest score; the trimmed count is in the stats line.
// reserved0.z: bits 0..7 stay the hint mode (RtDynamicLights.FillHint), bits 16..23 records, 24..26 exact panels per pixel, 27
//   checkerboard, 28..31 history / 4. Only with a ToastRT.dll that announces "area-shadows"; otherwise nothing is sent.
// Lookup tables: a DLL that announces "area-lut" has no copy of the game's area-light tables; RtAreaLut reads them from the game and
//   hands them over once per session before the first record (if that fails, the feature is off for the session: Wanted false).
// Apply point: the command buffer "SPT-Redstone RT area shadows" on the FPS camera at CameraEvent.BeforeForwardAlpha, kept FIRST in
// that event (after every area-light buffer at AfterImageEffectsOpaque, before the game's glass-refraction copy); its place is
// re-checked when the camera's buffer count changes and every 300 frames (GetCommandBuffers allocates: never on a steady frame).
// It is recorded only on frames with records (Blit camera target -> shared colour, RT_EVENT_AREA_APPLY, Blit back, colour + depth
// bound again) and empty otherwise; it is removed when ray tracing is off or paused, so the picture is then exactly the game's.
// Scopes (other cameras) keep the game's look.
// 1.4: panels with the game's own shadow map (m_Shadows) re-render a 2048 shadow map with their own camera
// every frame. The census logs "[area] panels with game shadow maps: N". With "Area lights: replace the panel shadow maps"
// (RT: 6. Lamps, default on since 1.4.0) such panels are eligible too: while one is picked, its m_Shadows is set false (and the game's cached
// pass / frustum, AreaLight.bool_4, cleared so CalculateDefaultValues picks the unshadowed pass and clip box, the shape our record
// models) and our record replaces its shadow at full weight (no fade: half a shadow would leak). The game reads m_Shadows in its
// Camera.onPreCull, before our OnPreRender: so the first frame only switches (no record, the game's shadow still draws), and the
// frame a panel leaves still sends its record while m_Shadows is set back. Switched panels go first in the record order (the
// 256-row budget trims the others first). Every switched panel is set back when the feature is off, ray tracing pauses or stops,
// the frame is not drawn, on an error and at the raid end (RestoreAll). One frame of double or missing shadow per switch remains.
// Pure functions (rows, packing, budget, reserved0.z, frustum / distance tests, pick, presets) are separate from the Unity layer:
// test/AreaTest.cs. No allocation per frame.
using System;
using System.Diagnostics;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtAreaShadows
    {
        // ---- ToastRT.h "area-light shadows"
        internal const uint LightfAreaDirect = 0x8000u;        // RT_LIGHTF_AREA_DIRECT (main row)
        internal const uint LightfAreaExt = 0x02000000u;       // RT_LIGHTF_AREA_EXT (extension row)
        internal const uint ExtCube = 0x00010000u;             // RT_AREA_EXT_CUBE
        internal const uint ExtInvCube = 0x00020000u;          // RT_AREA_EXT_INVCUBE
        internal const uint ExtSpecular = 0x00040000u;         // RT_AREA_EXT_SPECULAR
        internal const int NativeMax = 48;                     // RT_AREA_MAX records (96 rows)
        internal const int CountShift = 16, ExactShift = 24, HistShift = 28;   // RT_AREA_COUNT_SHIFT / EXACT_SHIFT / HIST_SHIFT
        internal const uint CheckerboardBit = 0x08000000u;     // RT_AREA_CB
        internal const int HistDefault = 20;                   // RT_AREA_HIST_DEFAULT
        internal const int ExactMax = 4;

        internal const float ReachMetres = 35f;                // the game's own fade distance of these panels is about this
        internal const float FadeSeconds = 0.3f;
        internal const float StayBonus = 1.5f;                 // a picked panel stays until another scores 50 % more
        internal const float EndBias = 0f;                     // main row cosInner: 0 = the native default (RT_AREA_END_BIAS_DEFAULT)
        internal const int MaxSlots = 96;                      // panels kept per frame (picked or fading)
        private const double BuildSliceMs = 0.5;

        // ---- quality presets (Low, Medium, High, Max): the one table RtPresets reads. The Lab is small, so Medium
        // uses the High panel budget.
        internal static readonly int[] PresetPanels = { 0, 32, 32, 48 };
        internal static readonly int[] PresetExact = { 2, 3, 3, 4 };   // Medium = High: measured no cost difference (area-light shadows A10), Labs prefers quality
        internal static readonly bool[] PresetCheckerboard = { false, false, false, false };

        internal static ConfigEntry<bool> Enabled, Checkerboard;
        internal static ConfigEntry<int> PerFrame, Exact, History;
        internal static ConfigEntry<float> Strength;

        private static int _order;
        private static ConfigDescription D(string text, AcceptableValueBase range = null) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = _order-- });

        /// <summary>Section "RT: 6. Lamps" (RtConfig.Bind, before the presets: three rows are preset rows).</summary>
        internal static void Bind(ConfigFile c)
        {
            _order = 530;
            Enabled = c.Bind(RtLampsConfig.S6, "Area-light shadows", true, D(
                "The ceiling light panels of The Lab cast ray-traced soft shadows (under desks, behind pillars and containers) and no " +
                "longer shine through walls. Lit surfaces keep the game's brightness. Off on the Low preset (no panels)."));
            Strength = c.Bind(RtLampsConfig.S6, "Area-light shadow strength", 1f, D(
                "How much of the panels' shadowed light is taken away: 1 = all of it, 0 = none (as without the feature). No cost.",
                new AcceptableValueRange<float>(0f, 1f)));
            PerFrame = c.Bind(RtLampsConfig.S6, "Area-light panels per frame", PresetPanels[1], D(
                "How many of the nearest, brightest panels in view get shadows at a time. 0 = none. Set by the Quality preset: Low " +
                PresetPanels[0] + ", Medium " + PresetPanels[1] + ", High " + PresetPanels[2] + ", Max " + PresetPanels[3] + ".",
                new AcceptableValueRange<int>(0, NativeMax)));
            Exact = c.Bind(RtLampsConfig.S6, "Area-light exact panels per pixel", PresetExact[1], D(
                "How many of the panels lighting a spot are traced exactly; the others share one ray. More = less grain where several " +
                "panels overlap, more cost. Set by the Quality preset: Medium " + PresetExact[1] + ", High " + PresetExact[2] + ", Max " +
                PresetExact[3] + ".", new AcceptableValueRange<int>(0, ExactMax)));
            Checkerboard = c.Bind(RtLampsConfig.S6, "Area-light checkerboard", PresetCheckerboard[1], D(
                "Traces the panel shadows for half the pixels each frame: about half the cost, slower to settle. Set by the Quality preset."));
            History = c.Bind(RtLampsConfig.S6, "Area-light history frames", HistDefault, D(
                "How many frames the panel shadows are averaged over: more = smoother, slower to follow a change. Leave as is.",
                new AcceptableValueRange<int>(4, 60)));
        }

        // ============================================================================================ pure functions (tests)
        /// <summary>The Duff et al. 2017 orthonormal basis (t, b) of a unit vector f (Bindings.hlsli RtBasis).</summary>
        internal static void Basis(Vector3 f, out Vector3 t, out Vector3 b)
        {
            float s = f.z >= 0f ? 1f : -1f, a = -1f / (s + f.z), k = f.x * f.y * a;
            t = new Vector3(1f + s * f.x * f.x * a, s * k, -s * f.x);
            b = new Vector3(k, s + f.y * f.y * a, -f.y);
        }

        /// <summary>psi(F, U): the angle of up around forward in F's Duff basis, atan2(dot(U, b), dot(U, t)) in radians (a plain
        /// float: no packed bits in float fields). The native side rebuilds U = cos(psi) t + sin(psi) b.</summary>
        internal static float Psi(Vector3 f, Vector3 u)
        {
            float m = f.magnitude;
            if (!(m > 0f)) return 0f;
            Vector3 t, b;
            Basis(f / m, out t, out b);
            return Mathf.Atan2(Vector3.Dot(u, b), Vector3.Dot(u, t));
        }

        internal static float Lum(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;

        /// <summary>Score of a panel: m_Intensity x lum(m_Color) x area / max(d², 1) (0 = never picked).</summary>
        internal static float Score(float intensity, Color color, float area, float distance)
        {
            if (!(intensity > 0f) || !(area > 0f)) return 0f;
            float l = Lum(color);
            if (!(l > 0f)) return 0f;
            float d = Mathf.Max(distance, 1f);
            return intensity * l * area / (d * d);
        }

        /// <summary>The panel's world geometry from its scaled world axes (TransformVector of local x / y / z), as the game builds it:
        /// the corners at TransformPoint((+-x, +-y, 0.01) / 2) with (x, y, z) = (length x size, size, depth), the clip box
        /// = max(m_ClipBoxSize, (x, y, z)) (AreaLight.CalculateSize) scaled by the transform. tangent = the unit local x axis.</summary>
        internal static void Geometry(Vector3 ax, Vector3 ay, Vector3 az, float length, float size, float depth, Vector3 clip,
                                      out Vector3 tangent, out float sizeA, out float sizeB, out float boxX, out float boxY, out float range)
        {
            Vector3 v = new Vector3(length * size, size, depth);
            Vector3 box = Vector3.Max(clip, v);
            float lx = ax.magnitude, ly = ay.magnitude, lz = az.magnitude;
            tangent = lx > 0f ? ax / lx : Vector3.right;
            sizeA = 0.5f * v.x * lx; sizeB = 0.5f * v.y * ly;
            boxX = 0.5f * box.x * lx; boxY = 0.5f * box.y * ly; range = box.z * lz;
        }

        /// <summary>A ShadowCube as a box, from its transform as AreaLight.FillShadowCubePlanes reads it: centre = position, axes
        /// X = cross(forward, up) (the game's plane 3), U = up, F = forward, half sizes = lossyScale / 2 (x along X, y along U, z along F).</summary>
        internal static void CubeBox(Vector3 position, Vector3 forward, Vector3 up, Vector3 lossyScale, out Vector3 c, out Vector3 x, out Vector3 h)
        {
            c = position;
            x = Vector3.Cross(forward, up);
            h = 0.5f * lossyScale;
        }

        /// <summary>The main row of a record (RT_LIGHT_RECT | RT_LIGHTF_SHADOW | RT_LIGHTF_AREA_DIRECT).</summary>
        internal static RtLightDesc MainRow(Vector3 pos, Vector3 forward, Vector3 tangent, float sizeA, float sizeB, float boxX, float boxY, float range,
                                            float hardness, Color color, float intensity, float w, float endBias, uint id)
        {
            return new RtLightDesc
            {
                px = pos.x, py = pos.y, pz = pos.z, range = range,
                r = color.r * intensity, g = color.g * intensity, b = color.b * intensity,   // the game's _LightColor (gamma space, as is)
                typeFlags = RtNative.LightRect | RtNative.LightfShadow | LightfAreaDirect,
                dx = forward.x, dy = forward.y, dz = forward.z,
                cosOuter = Mathf.Clamp01(w), cosInner = Mathf.Max(endBias, 0f),
                sizeA = sizeA, sizeB = sizeB, tangentOct = RtDirect.PackOct(tangent),
                boxX = boxX, boxY = boxY, hardness = hardness, cookie = id == 0u ? 1u : id,
            };
        }

        /// <summary>The extension row of a record: the ShadowCube and InvertedShadowCube boxes (centre c, forward F, up U, half sizes
        /// h), their feathers, m_SpecularScale and m_Specular, packed as ToastRT.h describes: forward as oct in a uint field, up as
        /// the angle psi(F, U) in a float field (every float field stays a finite number).</summary>
        internal static RtLightDesc ExtRow(bool cube, Vector3 cC, Vector3 cF, Vector3 cU, Vector3 cH, float cFeather,
                                           bool inv, Vector3 iC, Vector3 iF, Vector3 iU, Vector3 iH, float iFeather,
                                           float specularScale, bool specular)
        {
            var d = new RtLightDesc { typeFlags = LightfAreaExt | (specular ? ExtSpecular : 0u), cosInner = specularScale };
            if (cube)
            {
                d.typeFlags |= ExtCube;
                d.px = cC.x; d.py = cC.y; d.pz = cC.z;
                d.dx = cH.x; d.dy = cH.y; d.dz = cH.z;
                d.range = cFeather;
                d.tangentOct = RtDirect.PackOct(cF);
                d.boxY = Psi(cF, cU);
            }
            if (inv)
            {
                d.typeFlags |= ExtInvCube;
                d.r = iC.x; d.g = iC.y; d.b = iC.z;
                d.sizeA = iH.x; d.sizeB = iH.y; d.boxX = iH.z;
                d.cosOuter = iFeather;
                d.cookie = RtDirect.PackOct(iF);
                d.hardness = Psi(iF, iU);
            }
            return d;
        }

        /// <summary>RtFrameConstants.reserved0.z: bits 0..7 (the hint mode) kept, bits 8..15 = 0; with records: count << 16, exact
        /// panels per pixel (0..4) << 24, checkerboard bit 27, history / 4 (1..15; 0 = native default 20) << 28. No record = all area
        /// bits 0 (off).</summary>
        internal static uint Reserved0Z(uint z0, int records, int exact, bool checkerboard, int history)
        {
            uint z = z0 & 0xFFu;
            if (records <= 0) return z;
            uint h = history <= 0 ? 0u : (uint)Mathf.Clamp(history / 4, 1, 15);
            return z | ((uint)Mathf.Min(records, NativeMax) << CountShift) | ((uint)Mathf.Clamp(exact, 0, ExactMax) << ExactShift)
                     | (checkerboard ? CheckerboardBit : 0u) | (h << HistShift);
        }

        /// <summary>Does an oriented box (centre c, unit axes x / y / z, half sizes h) touch the frustum (planes pointing inwards)?</summary>
        internal static bool BoxInFrustum(Plane[] planes, Vector3 c, Vector3 x, Vector3 y, Vector3 z, Vector3 h)
        {
            if (planes == null) return true;
            for (int i = 0; i < planes.Length; i++)
            {
                Vector3 n = planes[i].normal;
                float r = Mathf.Abs(Vector3.Dot(n, x)) * Mathf.Abs(h.x) + Mathf.Abs(Vector3.Dot(n, y)) * Mathf.Abs(h.y) + Mathf.Abs(Vector3.Dot(n, z)) * Mathf.Abs(h.z);
                if (Vector3.Dot(n, c) + planes[i].distance < -r) return false;
            }
            return true;
        }

        /// <summary>Distance from p to an oriented box (0 inside).</summary>
        internal static float BoxDistance(Vector3 p, Vector3 c, Vector3 x, Vector3 y, Vector3 z, Vector3 h)
        {
            Vector3 d = p - c;
            float ex = Mathf.Max(Mathf.Abs(Vector3.Dot(d, x)) - Mathf.Abs(h.x), 0f);
            float ey = Mathf.Max(Mathf.Abs(Vector3.Dot(d, y)) - Mathf.Abs(h.y), 0f);
            float ez = Mathf.Max(Mathf.Abs(Vector3.Dot(d, z)) - Mathf.Abs(h.z), 0f);
            return Mathf.Sqrt(ex * ex + ey * ey + ez * ez);
        }

        /// <summary>Pick up to cap of n slots by score, last frame's picks (sel in) at StayBonus x their score. sel[] in/out.</summary>
        internal static int PickCore(float[] score, bool[] sel, int n, int cap)
        {
            for (int i = 0; i < n; i++) { _eff[i] = score[i] > 0f ? score[i] * (sel[i] ? StayBonus : 1f) : 0f; sel[i] = false; }
            int got = 0;
            for (int r = 0; r < cap; r++)
            {
                int best = -1;
                for (int i = 0; i < n; i++) if (!sel[i] && _eff[i] > 0f && (best < 0 || _eff[i] > _eff[best])) best = i;
                if (best < 0) break;
                sel[best] = true; got++;
            }
            return got;
        }
        private static readonly float[] _eff = new float[MaxSlots];

        /// <summary>Records sent at most for a panel cap: the cap plus a quarter for panels fading out, never above RT_AREA_MAX.</summary>
        internal static int RecordLimit(int cap) => Mathf.Clamp(cap + cap / 4, 0, NativeMax);

        // ============================================================================================ panel table
        private struct Panel
        {
            public AreaLight al; public uint id; public bool alive;
            public Vector3 pos, fwd, tangent, fN, upN;           // light position, transform.forward, unit local x, unit clip-box z / y axes
            public float sizeA, sizeB, boxX, boxY, range, hardness, area;
            public Vector3 clipC, clipH; public float radius;   // clip box centre / half sizes, bounding radius around clipC
            public bool cube, inv, animated, specular; public float specScale, cFeather, iFeather;
            public MeshRenderer cubeR, invR;
            public Vector3 cC, cF, cU, cX, cH, iC, iF, iU, iH;
            public bool gameShadow, flipped;                     // 1.4: m_Shadows panel (replace mode) / its m_Shadows is ours now
        }
        private static Panel[] _p = new Panel[0];
        private static int _pn, _bk, _gen = int.MinValue;
        private static bool _built, _censusLogged;
        private static int[] _slotOf = new int[0];              // panel index -> slot + 1 (checked against _sp)
        private static int _flippedN, _flips;                   // 1.4: panels switched now / switches this raid
        private static bool _replaceBuilt;                      // the table was built with the replace setting on
        private static int _cTotal, _cSpot, _cShadowed, _cRenderer, _cEmptyCube, _cAmb, _cNeg, _cGone, _cScaled, _cCube, _cInv, _cAnim, _buildFrames;
        private static double _buildMs;

        // ---- selection state (slots)
        private static readonly int[] _sp = new int[MaxSlots];          // panel index
        private static readonly float[] _sScore = new float[MaxSlots], _sFade = new float[MaxSlots];
        private static readonly bool[] _sSel = new bool[MaxSlots];
        private static int _sn;
        private static float _lastTime = -1f;
        private static readonly Plane[] _planes = new Plane[6];
        private static readonly int[] _ord = new int[MaxSlots];

        // ---- this frame
        private static readonly RtLightDesc[] _rows = new RtLightDesc[2 * NativeMax];
        /// <summary>Records prepared this frame before the row budget (RtDirect.Fill reads it for the shared budget).</summary>
        internal static int WantRecords;
        /// <summary>Records sent this frame (after the budget): reserved0.z bits 16..23; RtLamps.Submit appends 2 rows each.</summary>
        internal static int RecordCount;

        // ---- apply buffer
        private const CameraEvent Ev = CameraEvent.BeforeForwardAlpha;
        private static CommandBuffer _cb;
        private static Camera _cbCam;
        private static bool _attached, _first, _moveLogged;
        private static int _orderCount = -1, _orderFrame, _moves;

        // ---- stats
        private static int _stFrames, _stSent, _stView, _stTrim, _stFading, _stSlotsFull;
        private static long _stTicks;
        private static float _lastLog = -100f;
        private static bool _offLogged;

        internal static bool Broken;

        /// <summary>The feature is wanted this frame: a DLL with "area-shadows", the setting on, a strength above 0 and panels to send.</summary>
        internal static bool Wanted => !Broken && RtHost.NativeAreaShadows && !RtAreaLut.Failed && RtFrame.B(Enabled, true) && RtFrame.F(Strength, 1f) > 0f
                                       && RtFrame.I(PerFrame, PresetPanels[1]) > 0;

        /// <summary>RT_FF_LIGHTS is needed for the native to read the rows even when lamp bounce is off.</summary>
        internal static uint FrameFlags() => RecordCount > 0 || _sn > 0 ? RtNative.FfLights : 0u;

        // ============================================================================================ guarded entry points (RtCamera)
        /// <summary>RtCamera.Fill, before RtDirect.SafeFill: pick this frame's records and build their rows (WantRecords).</summary>
        internal static void SafePrepare(Camera cam)
        {
            WantRecords = 0; RecordCount = 0;
            if (Broken) return;
            try { Prepare(cam); }
            catch (Exception e) { Fault("Prepare", e); }
        }

        /// <summary>RtCamera.Fill, after RtDirect.SafeFill (which used WantRecords for the shared budget): the record count after the
        /// budget and reserved0.z bits 16..31.</summary>
        internal static void SafeFill(ref RtFrameConstants g)
        {
            RecordCount = 0;
            if (Broken || !RtHost.NativeAreaShadows) return;   // a DLL without "area-shadows" gets nothing of this
            try
            {
                int e, a, m;
                RtDirect.RowBudget((int)g.lights.x, (int)g.reserved0.y, RtDirect.RowCount, WantRecords, 0, out e, out a, out m);
                RecordCount = a;
                _stTrim += WantRecords - a;
                g.reserved0.z = Reserved0Z(g.reserved0.z, a, RtFrame.I(Exact, PresetExact[1]), RtFrame.B(Checkerboard, false), RtFrame.I(History, HistDefault));
                if (WantRecords > 0 || _sn > 0) { _stFrames++; _stSent += a; }
                StatsTick();
            }
            catch (Exception e) { Fault("Fill", e); g.reserved0.z &= 0xFFu; }
        }

        /// <summary>RtLamps.Submit: append this frame's rows (main, extension per record) at desc[start..]; returns how many.</summary>
        internal static int CopyRows(RtLightDesc[] desc, int start)
        {
            int rows = 2 * RecordCount, room = desc.Length - start;
            if (rows > room) rows = Mathf.Max(room, 0) & ~1;   // whole records only (the budget already keeps it within 256)
            for (int i = 0; i < rows; i++) desc[start + i] = _rows[i];
            return rows;
        }

        /// <summary>RtCamera.PreRender, after the frame was submitted: the apply buffer on the FPS camera (first at
        /// BeforeForwardAlpha), recorded for this frame's records or empty.</summary>
        internal static void SafeApply(Camera cam, int slot)
        {
            if (Broken || cam == null || !Wanted) { Detach(); return; }
            try
            {
                if (_cb == null) _cb = new CommandBuffer { name = "SPT-Redstone RT area shadows" };
                if (!_attached || !ReferenceEquals(cam, _cbCam))
                {
                    Detach();
                    cam.AddCommandBuffer(Ev, _cb);
                    _cbCam = cam; _attached = true; _orderCount = -1;
                }
                _cb.Clear();
                if (RecordCount > 0)
                {
                    _cb.Blit(BuiltinRenderTextureType.CameraTarget, RtFrame.ColorRT);
                    _cb.IssuePluginEventAndData(RtHost.EventFunc, RtNative.EventAreaApply, (IntPtr)slot);
                    _cb.Blit(RtFrame.ColorRT, BuiltinRenderTextureType.CameraTarget);
                    // colour + depth bound again for the game's transparent pass (a Blit leaves colour only)
                    _cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
                }
                EnsureFirst(cam);
            }
            catch (Exception e) { Fault("Apply", e); }
        }

        /// <summary>The apply buffer off the camera (RT off / paused / frame not drawn / feature off). Never throws.</summary>
        internal static void Detach()
        {
            RestoreAll();
            if (_attached && _cbCam != null && _cb != null) { try { _cbCam.RemoveCommandBuffer(Ev, _cb); } catch (Exception) { } }
            _attached = false; _cbCam = null; _orderCount = -1; _first = false;
            RecordCount = 0;
        }

        /// <summary>RtCamera.DetachAll: buffer off and the selection forgotten (the next start fades in again); the panel table stays.</summary>
        internal static void Reset()
        {
            Detach();
            _sn = 0; _lastTime = -1f; WantRecords = 0; RecordCount = 0;
        }

        /// <summary>RtLamps.EndRaid: everything of this raid dropped (the next raid's table is built from its lamp table).</summary>
        internal static void EndRaid()
        {
            Reset();
            RestoreAll();
            _p = new Panel[0]; _pn = 0; _bk = 0; _gen = int.MinValue; _built = false; _censusLogged = false; _slotOf = new int[0];
            _moveLogged = false; _moves = 0; _flips = 0;
        }

        private static void Fault(string where, Exception e)
        {
            if (Broken) return;
            Broken = true;
            try { RestoreAll(); } catch (Exception) { }
            try { Detach(); } catch (Exception) { }
            WantRecords = 0; RecordCount = 0;
            RtModule.Log("[area] error in " + where + ", area-light shadows off for this session (the game's own panel light stays): " + e);
        }

        // ============================================================================================ per frame
        private static void Prepare(Camera cam)
        {
            if (!RtHost.NativeAreaShadows)
            {
                if (!_offLogged && RtFrame.B(Enabled, true)) { _offLogged = true; RtModule.Log("[area] area-light shadows not available with this ToastRT.dll (no \"area-shadows\" feature): the game's own panel light stays"); }
                return;
            }
            if (!Wanted || cam == null || !RtLamps.AreaReady) { RestoreAll(); _sn = 0; _lastTime = -1f; return; }
            if (RtHost.NativeAreaLut && !RtAreaLut.Ensure()) { _sn = 0; _lastTime = -1f; return; }   // the game's tables first (once per session)
            long t0 = Stopwatch.GetTimestamp();
            if (RtLamps.Generation != _gen || (_built && _replaceBuilt != ReplaceOn)) { RestoreAll(); StartBuild(); }   // the replace setting changes the table
            if (!_built) { BuildStep(); _stTicks += Stopwatch.GetTimestamp() - t0; if (!_built) return; }

            float now = Time.unscaledTime, dt = _lastTime < 0f ? 0f : Mathf.Min(now - _lastTime, 0.25f);
            _lastTime = now;
            int cap = Mathf.Clamp(RtFrame.I(PerFrame, PresetPanels[1]), 0, NativeMax);
            Vector3 cp = cam.transform.position;
            GeometryUtility.CalculateFrustumPlanes(cam, _planes);

            for (int s = 0; s < _sn; s++) _sScore[s] = 0f;
            int inView = 0;
            for (int i = 0; i < _pn; i++)
            {
                ref Panel p = ref _p[i];
                if (!p.alive) continue;
                float lim = ReachMetres + p.radius;
                if ((p.clipC - cp).sqrMagnitude > lim * lim) continue;                   // managed only: most panels stop here
                AreaLight al = p.al;
                float I = al.m_Intensity;
                if (!(I > 0f)) continue;                                                 // the game does not draw it
                if (!BoxInFrustum(_planes, p.clipC, p.tangent, p.upN, p.fN, p.clipH)) continue;
                if (BoxDistance(cp, p.clipC, p.tangent, p.upN, p.fN, p.clipH) > ReachMetres) continue;
                if (p.animated) ReadCubes(ref p);
                if (p.cube && !BoxInFrustum(_planes, p.cC, p.cX, p.cU, p.cF, p.cH)) continue;   // its light is confined to the ShadowCube
                if (al == null) { p.alive = false; continue; }                           // destroyed
                if (!al.isActiveAndEnabled) continue;
                inView++;
                float sc = Score(I, al.m_Color, p.area, (p.pos - cp).magnitude);
                if (!(sc > 0f)) continue;
                int slot = SlotOf(i);
                if (slot < 0) { _stSlotsFull++; continue; }
                _sScore[slot] = sc;
            }
            _stView += inView;

            PickCore(_sScore, _sSel, _sn, cap);
            float step = Mathf.Max(dt, 0f) / FadeSeconds;
            int o = 0;
            for (int s = 0; s < _sn; s++)
            {
                _sFade[s] = Mathf.Clamp01(_sSel[s] ? _sFade[s] + step : _sFade[s] - step);
                if (!_sSel[s] && _sFade[s] <= 0f && !_p[_sp[s]].flipped) continue;   // a switched panel stays until it is set back
                if (o != s) { _sp[o] = _sp[s]; _sFade[o] = _sFade[s]; _sScore[o] = _sScore[s]; _sSel[o] = _sSel[s]; }
                _slotOf[_sp[o]] = o + 1;
                o++;
            }
            _sn = o;

            // order: picked by score, then the ones fading out by score; rows for up to RecordLimit(cap)
            for (int s = 0; s < _sn; s++)
            {
                int k = s;
                while (k > 0 && Before(s, _ord[k - 1])) { _ord[k] = _ord[k - 1]; k--; }
                _ord[k] = s;
            }
            float strength = Mathf.Clamp01(RtFrame.F(Strength, 1f));
            int limit = RecordLimit(cap), n = 0, fading = 0;
            int jEnd = 0;
            for (int j = 0; j < _sn && n < limit; j++, jEnd = j)
            {
                int s = _ord[j];
                ref Panel p = ref _p[_sp[s]];
                AreaLight al = p.al;
                if (al == null || !al.isActiveAndEnabled) { Flip(ref p, false); _sFade[s] = 0f; continue; }   // switched off / destroyed: gone at once
                float I = al.m_Intensity;
                if (!(I > 0f)) { Flip(ref p, false); _sFade[s] = 0f; continue; }
                float w = _sFade[s] * strength;
                if (p.gameShadow)                                    // 1.4 replace mode: full weight while switched (see the header)
                {
                    if (_sSel[s]) { if (!p.flipped) { Flip(ref p, true); continue; } w = 1f; }
                    else { if (!p.flipped) { _sFade[s] = 0f; continue; } Flip(ref p, false); w = 1f; _sFade[s] = 0f; }
                }
                if (!(w > 0f)) continue;
                if (_sFade[s] < 1f) fading++;
                _rows[2 * n] = MainRow(p.pos, p.fwd, p.tangent, p.sizeA, p.sizeB, p.boxX, p.boxY, p.range, p.hardness, al.m_Color, I, w, EndBias, p.id);
                _rows[2 * n + 1] = ExtRow(p.cube, p.cC, p.cF, p.cU, p.cH, p.cFeather, p.inv, p.iC, p.iF, p.iU, p.iH, p.iFeather, p.specScale, p.specular);
                n++;
            }
            WantRecords = n;
            if (_flippedN > 0)                                       // switched panels past the record limit: their shadow back to the game
                for (int j = jEnd; j < _sn; j++) { ref Panel p = ref _p[_sp[_ord[j]]]; if (p.flipped) { Flip(ref p, false); _sFade[_ord[j]] = 0f; } }
            _stFading += fading;
            _stTicks += Stopwatch.GetTimestamp() - t0;
        }

        private static bool Before(int a, int b)
        {
            bool fa = _p[_sp[a]].flipped, fb = _p[_sp[b]].flipped;
            if (fa != fb) return fa;                                 // 1.4: switched panels first (never trimmed before the others)
            if (_sSel[a] != _sSel[b]) return _sSel[a];
            return _sScore[a] > _sScore[b];
        }

        private static int SlotOf(int i)
        {
            int s = _slotOf[i] - 1;
            if (s >= 0 && s < _sn && _sp[s] == i) return s;
            if (_sn >= MaxSlots) return -1;
            s = _sn++;
            _sp[s] = i; _sFade[s] = 0f; _sScore[s] = 0f; _sSel[s] = false;
            _slotOf[i] = s + 1;
            return s;
        }

        // ============================================================================================ table build (once per raid, sliced)
        private static void StartBuild()
        {
            _gen = RtLamps.Generation;
            int n = RtLamps.AreaCount;
            _p = new Panel[n]; _slotOf = new int[n];
            _pn = 0; _bk = 0; _built = false; _sn = 0; _buildMs = 0; _buildFrames = 0;
            _cTotal = _cSpot = _cShadowed = _cRenderer = _cEmptyCube = _cGone = _cScaled = _cCube = _cInv = _cAnim = 0;
            _cAmb = RtLamps.AreaSkippedAmbient; _cNeg = RtLamps.AreaSkippedNegative;
            _replaceBuilt = ReplaceOn;
        }

        private static void BuildStep()
        {
            long t0 = Stopwatch.GetTimestamp();
            double maxTicks = BuildSliceMs * Stopwatch.Frequency / 1000.0;
            int n = RtLamps.AreaCount;
            while (_bk < n && Stopwatch.GetTimestamp() - t0 < maxTicks) TakePanel(_bk++);
            _buildMs += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            _buildFrames++;
            if (_bk < n) return;
            _built = true;
            if (_censusLogged) return;
            _censusLogged = true;
            RtModule.Log("[area] " + _cTotal + " area lights in the lamp table: " + _pn + " eligible for ray-traced shadows (" + _cCube + " with a ShadowCube, "
                         + _cInv + " with an InvertedShadowCube, " + _cAnim + " animated cubes); left out: " + _cSpot + " spot, " + _cShadowed + " with the game's own shadow map, "
                         + _cRenderer + " with a shadow renderer, " + _cEmptyCube + " with an empty ShadowCube" + (_cGone > 0 ? ", " + _cGone + " destroyed" : "")
                         + "; " + _cAmb + " ambient and " + _cNeg + " negative left out at the gather; " + _cScaled + " eligible with a world scale off 1 by more than 1 %"
                         + "; read in " + _buildMs.ToString("0.0") + " ms over " + _buildFrames + " frame(s)");
            RtModule.Log("[area] panels with game shadow maps: " + _cShadowed + (_cShadowed == 0 ? "" : _replaceBuilt
                         ? " (\"Area lights: replace the panel shadow maps\" on: ray-traced instead while picked" + (CacheRef() ? ")" : "; the game's cache field was not found: left to the game)")
                         : " (left to the game; \"Area lights: replace the panel shadow maps\" off)"));
        }

        // ================================================================================================ 1.4: replace the game's panel shadow maps
        internal static bool ReplaceOn => RtFrame.B(RtLampsConfig.AreaReplace, false);
        internal static int Flipped => _flippedN;
        private static AccessTools.FieldRef<AreaLight, bool> _cache;
        private static bool _cacheTried;

        /// <summary>AreaLight.bool_4 (CalculateDefaultValues done: pass and frustum cached) by FieldRef; false when not found.</summary>
        private static bool CacheRef()
        {
            if (_cacheTried) return _cache != null;
            _cacheTried = true;
            try { _cache = AccessTools.FieldRefAccess<AreaLight, bool>("bool_4"); }
            catch (Exception e) { _cache = null; RtModule.Log("[area] AreaLight.bool_4 not found (" + e.Message + "): the game's panel shadow maps stay"); }
            return _cache != null;
        }

        /// <summary>off = true: the panel's m_Shadows off (ours now); false: back on. The game's cached pass / frustum is cleared both ways.
        /// No-op when nothing changes or the field is missing (then the panel is never switched).</summary>
        private static void Flip(ref Panel p, bool off)
        {
            if (p.flipped == off || !p.gameShadow) return;
            if (off && !CacheRef()) return;
            AreaLight al = p.al;
            p.flipped = off;
            _flippedN += off ? 1 : -1;
            if (off) _flips++;
            if (al == null) return;                                   // destroyed: nothing to set back
            al.m_Shadows = !off;
            if (_cache != null) _cache(al) = false;
        }

        /// <summary>Every switched panel back to the game's shadow map (cheap when none is switched).</summary>
        internal static void RestoreAll()
        {
            if (_flippedN <= 0) { _flippedN = 0; return; }
            for (int i = 0; i < _pn; i++) if (_p[i].flipped) Flip(ref _p[i], false);
            _flippedN = 0;
        }

        private static void TakePanel(int k)
        {
            int li;
            AreaLight al = RtLamps.AreaLamp(k, out li);
            if (al == null) { _cGone++; return; }
            _cTotal++;
            if (al.m_Ambient) { _cAmb++; return; }
            if (al.m_Negative) { _cNeg++; return; }
            if (al.m_Spot) { _cSpot++; return; }
            bool gs = false;
            if (al.m_Shadows) { _cShadowed++; if (!_replaceBuilt || !CacheRef()) return; gs = true; }   // 1.4: eligible in replace mode
            if (al.ShadowRendererToDraw != null) { _cRenderer++; return; }
            Transform t = al.transform;
            var p = new Panel { al = al, id = RtDirect.LampId(li), alive = true, gameShadow = gs };
            Vector3 ax = t.TransformVector(Vector3.right), ay = t.TransformVector(Vector3.up), az = t.TransformVector(Vector3.forward);
            Geometry(ax, ay, az, al.length, al.size, al.depth, al.m_ClipBoxSize, out p.tangent, out p.sizeA, out p.sizeB, out p.boxX, out p.boxY, out p.range);
            p.pos = t.position; p.fwd = t.forward;
            float lz = az.magnitude, ly = ay.magnitude;
            p.fN = lz > 0f ? az / lz : p.fwd;
            p.upN = ly > 0f ? ay / ly : t.up;
            p.clipC = p.pos + p.fN * (0.5f * p.range);
            p.clipH = new Vector3(p.boxX, p.boxY, 0.5f * p.range);
            p.radius = p.clipH.magnitude;
            p.area = 4f * p.sizeA * p.sizeB;
            p.hardness = al.m_Hardness;
            p.specular = al.m_Specular; p.specScale = al.m_SpecularScale;
            p.cFeather = al.ShadowFeather; p.iFeather = al.InvertedShadowFeather;
            p.animated = al.IsShadowCubeAnimated;
            // the game's bool_1 / bool_2 (AreaLight.CalculateDefaultValues): the cube exists and is active
            p.cubeR = al.ShadowCube != null && al.ShadowCube.gameObject.activeInHierarchy ? al.ShadowCube : null;
            p.invR = al.InvertedShadowCube != null && al.InvertedShadowCube.gameObject.activeInHierarchy ? al.InvertedShadowCube : null;
            p.cube = p.cubeR != null; p.inv = p.invR != null;
            ReadCubes(ref p);
            if (p.cube && !p.animated && !(p.cH.x > 0f && p.cH.y > 0f && p.cH.z > 0f)) { _cEmptyCube++; return; }   // the game's mask is 0 everywhere
            Vector3 ls = t.lossyScale;
            if (Mathf.Abs(ls.x - 1f) > 0.01f || Mathf.Abs(ls.y - 1f) > 0.01f || Mathf.Abs(ls.z - 1f) > 0.01f) _cScaled++;
            if (p.cube) _cCube++;
            if (p.inv) _cInv++;
            if (p.animated) _cAnim++;
            _p[_pn++] = p;
        }

        private static void ReadCubes(ref Panel p)
        {
            if (p.cube)
            {
                if (p.cubeR == null) { p.cube = false; }
                else
                {
                    Transform ct = p.cubeR.transform;
                    p.cF = ct.forward; p.cU = ct.up;
                    CubeBox(ct.position, p.cF, p.cU, ct.lossyScale, out p.cC, out p.cX, out p.cH);
                }
            }
            if (p.inv)
            {
                if (p.invR == null) { p.inv = false; }
                else
                {
                    Transform it = p.invR.transform;
                    p.iF = it.forward; p.iU = it.up;
                    Vector3 ix;
                    CubeBox(it.position, p.iF, p.iU, it.lossyScale, out p.iC, out ix, out p.iH);
                }
            }
        }

        // ============================================================================================ apply buffer order
        // First buffer at BeforeForwardAlpha: re-checked when the camera's buffer count changes and every 300 frames.
        // Matched by NAME: Camera.GetCommandBuffers returns new managed wrappers, never the CommandBuffer object we added, so a
        // reference test never finds ours (1.3 logs: "apply buffer NOT first at BeforeForwardAlpha", the move never ran).
        private static void EnsureFirst(Camera cam)
        {
            int count = cam.commandBufferCount;
            if (count == _orderCount && Time.frameCount - _orderFrame < 300) return;
            _orderCount = count; _orderFrame = Time.frameCount;
            CommandBuffer[] all = cam.GetCommandBuffers(Ev);   // allocates: only on these checks
            int ours = IndexOfName(all, _cb.name);
            if (ours == 0) { _first = true; return; }
            if (ours < 0) { _first = false; return; }
            cam.RemoveCommandBuffers(Ev);   // re-add in the same order with ours first (the wrappers address the same buffers)
            cam.AddCommandBuffer(Ev, _cb);
            for (int i = 0; i < all.Length; i++) if (i != ours) cam.AddCommandBuffer(Ev, all[i]);
            _orderCount = cam.commandBufferCount;
            _first = IndexOfName(cam.GetCommandBuffers(Ev), _cb.name) == 0; _moves++;
            if (!_moveLogged)
            {
                _moveLogged = true;
                var names = new System.Text.StringBuilder();
                for (int i = 0; i < all.Length; i++) if (i != ours) names.Append(names.Length > 0 ? ", \"" : "\"").Append(all[i].name).Append('"');
                RtModule.Log("[area] BeforeForwardAlpha: apply buffer moved to the front (it was " + (ours + 1) + " of " + all.Length + "; now before " + names + ")");
            }
        }

        /// <summary>Index of the first buffer named <paramref name="name"/> in <paramref name="all"/>, -1 if none (null entries tolerated).</summary>
        internal static int IndexOfName(CommandBuffer[] all, string name)
        {
            if (all == null || name == null) return -1;
            for (int i = 0; i < all.Length; i++) if (all[i] != null && all[i].name == name) return i;
            return -1;
        }

        // ============================================================================================ stats
        private static void StatsTick()
        {
            float now = Time.unscaledTime;
            if (now - _lastLog < 10f) return;
            _lastLog = now;
            if (_stFrames > 0)
            {
                float f = _stFrames;
                double ms = _stTicks * 1000.0 / Stopwatch.Frequency / f;
                RtModule.Log("[area] " + _stFrames + " frames: " + (_stSent / f).ToString("0.00") + " panel records per frame sent of " + (_stView / f).ToString("0.0")
                             + " eligible panels in view; trimmed by the 256-row budget " + _stTrim + "; fading " + (_stFading / f).ToString("0.00") + " per frame"
                             + (_stSlotsFull > 0 ? "; panels not tracked (slots full) " + _stSlotsFull : "")
                             + "; apply buffer " + (!_attached ? "not attached" : _first ? "first at BeforeForwardAlpha" : "NOT first at BeforeForwardAlpha")
                             + (_moves > 0 ? " (moved to the front " + _moves + " time(s))" : "")
                             + "; main thread " + ms.ToString("0.000") + " ms per frame; up to " + RtFrame.I(PerFrame, PresetPanels[1]) + " panels, "
                             + RtFrame.I(Exact, PresetExact[1]) + " exact per pixel, checkerboard " + (RtFrame.B(Checkerboard, false) ? "on" : "off")
                             + ", history " + RtFrame.I(History, HistDefault) + ", strength " + RtFrame.F(Strength, 1f).ToString("0.##"));
            }
            _stFrames = _stSent = _stView = _stTrim = _stFading = _stSlotsFull = 0;
            _stTicks = 0;
        }
    }
}
