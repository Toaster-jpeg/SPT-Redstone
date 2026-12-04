// RtLamps.cs - the map's lamps as bounce-light sources for the GI kernel, plus the game's indoor factor applied to our sky terms.
// Called from: RtConfig.FrameFlags/ShaderFlags (OR-ed in), RtCamera.Fill (FillConstants after g.sun; IndoorPtr ->
// params.texIndoor), RtCamera.PreRender (Submit after RtSubmitFrame),
// RtCamera.RecordOut (RecordIndoorCopy at the start of the AfterLighting buffer), RtScene.Tick (Tick, once the scene is READY)
// and RtScene.EndRaid (EndRaid).
//
// Gather (once per raid, starting on RtScene.Tick's READY frame, sliced to at most about 2 ms per frame):
//   every Unity point/spot Light, every BaseLight (AreaLight -> RECT, TubeLight -> TUBE) and every AdvancedLight (Point) of the
//   map scenes, as the scene read's census found them (ReceiveCensus: one walk of the loaded scenes, inactive objects included; the
//   whole-scene searches remain only as the fallback). Lamps the game culls by zone, distance or occlusion keep their real switch
//   state (RealSwitchState, on by default): kept at the gather, and on while their controller has them on. Dropped: directional / area-type / baked Lights, m_Negative / m_Ambient area lights, fake-GI fills (DynamicFakeGI,
//   SpotLightFakeGI on the GameObject), anything under a Player, a LootItem (corpses, dropped weapons), the impact LightPool or a
//   Camera (tactical lights re-parented by HeadLightsValidator), FullScreen / directional AdvancedLights, base intensity <= 0, and
//   lights under an inactive ancestor that no LampController's On/Off/Destroyed object list can switch on.
//   Base intensity: for a CullingLightObject `_useLightIntensityFromEditor ? _maxLightIntensity : intensity` (what its Awake stores
//   as getMaxIntensityFinal(); read from the public fields because inactive lamps have not run Awake yet); for a BaseLight
//   CullingAdvancedLightObject._maxLightIntensity (equal to its private _maxIntensityFinal, which is set only in Awake); otherwise
//   the light's own intensity field.
// Per frame (FillConstants, main thread, no allocations):
//   candidate cells of a 16 m xz grid within "Lamp range" of the camera; a range cut (the lamp's sphere must reach the camera
//   region); the game's own per-lamp fade by camera distance (CullingLightObject / CullingAdvancedLightObject _fadeStart.._fadeEnd,
//   EaseInOut); score = lum(colour) x I x range² / max(d², 1) x fade (x 1.5 for last frame's members); top K via a min-heap; then
//   the live state of the K (Unity-null check, isActiveAndEnabled, base x IntensityMultiplier for culled lamps, which carries
//   switches and ControlledLampGroup / LampController flicker). The unculled value is used so a frustum-culled lamp behind the
//   camera still bounces. Entering lamps fade in and leaving lamps fade out over 0.3 s (kept in the buffer while fading). The state
//   of the whole table is refreshed round-robin so lamps that switch on re-enter the scoring.
//   The colour sent is the gamma-space C x I x fade x presence x type scale (never .linear: the kernel linearises C·I·shape).
// Indoor factor: AmbientLight._cameras[FPS camera].Texture (via FieldRef, looked up again every frame, never the global texture)
//   is blitted into an owned ARGBHalf RT of render size at the start of AfterLighting -> params.texIndoor + RT_FF_INDOOR (the
//   native side copies it into RT_SHARED_INDOOR after waiting for command list B). Missing texture: RT_CF_INDOOR off (factor 1)
//   and one log line.
// Spot cookies and emissive fixtures:
//   - Spot cookies: the game's deferred spot light has no cone term; its cone comes entirely from the cookie alpha
//     (Internal-DeferredShading, SPOT). Sampling cookies in the GI kernel would need a cookie atlas on the native side (ABI and
//     binding changes), which is not cheap. Instead each user cookie is read back once during the gather (64x64 Blit + ReadPixels)
//     and every spot using it gets the flux-matching factor k = sum(cookie alpha x dOmega) / sum(smoothstep stand-in x dOmega)
//     over the cone's disc (RtLightDesc colour x k). Point-light cookies (cubemaps) are counted but not modelled.
//   - Emissive-only fixtures (LampController / ControlledLampGroup emission whose fixture has no gathered Light) become one-sided
//     linear rect rows on the glowing submesh's oriented box (its two largest axes, at the glowing face; when the glowing side is
//     unknown a front and a back rect, the back at 0.25 weight: RtGlow.Shape): colour = linear(colour x visibility x power x
//     mean(_EmissionMap) x k) / RT_AREA_AMP, flag RT_LIGHTF_LINEAR (E = form factor x linear radiance). The colour is the one the
//     shader reads: _EmissiveColor for the game's "p0/" emissive shaders (with _EmissionPower and k = RtGlow.KCal), _EmissionColor
//     for Standard (k = 1). The live state is the renderer's MaterialPropertyBlock _EmissionVisibility / colour (what
//     MaterialEmission / ControlledLampGroup write). Emission on a fixture that has a gathered Light is skipped (the Light is the
//     same emitter): its controller owns one, or a gathered Light / AreaLight / TubeLight lies inside its bounds grown by
//     max(0.5 m, 0.5 x the largest size); the emitter / Light ratio at 1 m is logged. Maps that light less than a quarter of
//     their texels (atlases) and fixtures larger than 6 m add no rows.
//   - Glowing surfaces without any controller (RtGlow, feature "emissive-surfaces"): screens, signs, chemlights get the same
//     rect rows (bounce; only while "Glowing surfaces light the room" is on); every emitter row is also a glow-row candidate
//     (GlowCandidates / GlowRect).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtLamps
    {
        private const int KindUnity = 0, KindArea = 1, KindTube = 2, KindAdv = 3, KindEmit = 4;
        private const uint LightfLinear = 0x800u;   // Lights.hlsli RT_LIGHTF_LINEAR
        private const float AreaAmp = 3.128f;       // Lights.hlsli RT_AREA_AMP
        private const float Cell = 16f, FadeSeconds = 0.3f, MaxPointRange = 40f;
        private const int Cap = RtNative.MaxLights - RtDynamicLights.MaxHints;   // rows left free for the history-reset hints
        private const int RefreshPerFrame = 12;   // kept small: the refresh runs on the main thread every frame

        private struct Lamp
        {
            public int kind; public uint type;
            public Light light; public BaseLight bl; public AdvancedLight adv; public Transform tr;
            public CullingLightObject clo; public CullingAdvancedLightObject calo;
            public Vector3 pos; public float range, reach;
            public Color color;            // gamma, live colour cached (refreshed round-robin / when selected)
            public float baseI;            // unculled base intensity (1 for AdvancedLight: its Color carries it)
            public float fadeS2, fadeLen2; // the game's camera-distance fade (squared metres); fadeLen2 <= 0: none
            public RtLightDesc desc;       // static part (geometry); colour filled per frame
            public bool on;                // last state read
            public float liveI;            // last live intensity (base x multiplier, or the live field)
            public float presence;         // 0..1 fade in/out
            public int lastSel;            // frame index when last in the top K
            public bool alive;
            public EFT.Visual.LightFlicker flick;   // fires / candles: the game's intensity comes from the flicker
            public float flickI;           // last unculled flicker value (intensity / CullingCoef), kept while the CullingLightObject culls it
            public bool moving;            // AlarmRotateLight in the parents: position / axis read every frame
            public float cookieK;          // spot cookie flux factor (0 = no cookie -> 1)
            public Renderer rend; public int matIdx; public bool emitVis; public float visMax; public float emitRef;   // emissive fixture live state
            public int emColorId;          // emissive: the colour property its shader reads (-1 = none)
            public bool glowOk, glowStatic, glowP0; public int glowFl; public Color glowLin; public float glowGamma, glowR;   // glowing surfaces (RtGlow)
            // light shadows (RtDirect), Unity lights only, read once at the gather
            public bool hasCookie;         // a user cookie (spot or point): left out of the light shadows until a cookie atlas exists
            public int cullMask;           // Light.cullingMask
            public float uRange;           // Unity range (not clamped like `range`)
            public uint rightOct;          // spot: transform.right packed (RtPackOct)
            // the real switch state behind the game's culling: a lamp the game culls by zone, distance or occlusion
            // still shines when its controller has it on
            public EFT.Interactive.LampController ctl;   // the LampController that switches this light (null = none)
            public bool zoneComp;          // the light component is in a culling list's component list
            public bool zoneChain;         // an object from the light up to its root is in a culling list's object list
        }

        private static LampPages _lamps = new LampPages();   // 1.4: pages (was Lamp[]: the grid step copied the whole table in one frame)

        /// 1.4: the lamp table in pages of PageSize lamps. The gather fills a LampPages and G.Grid hands that very object
        /// over (no copy). Before: List<Lamp>.ToArray of 35,662 rows (~330 B each, ~12 MB with references) was the 47.2 / 18.6 ms Grid
        /// frame of the first Customs table; growing a List doubles and copies the whole table too. Pages are ~170 KB each.
        private sealed class LampPages
        {
            internal const int Shift = 9, PageSize = 1 << Shift, Mask = PageSize - 1;
            private readonly List<Lamp[]> _pages = new List<Lamp[]>();
            internal int Count;
            internal int Pages => _pages.Count;
            internal ref Lamp this[int i] => ref _pages[i >> Shift][i & Mask];
            internal void Add(Lamp m)
            {
                int pg = Count >> Shift;
                if (pg == _pages.Count) _pages.Add(new Lamp[PageSize]);
                _pages[pg][Count & Mask] = m;
                Count++;
            }
            internal void Clear() { Count = 0; }   // the pages are kept for the next gather (their old rows are overwritten)
        }
        private static int _n;
        private static readonly Dictionary<long, int> _cellStart = new Dictionary<long, int>();
        private static int[] _cellIdx = new int[0];       // lamp indices grouped by cell
        private static int[] _cellLen = new int[0];       // per cellStart entry (parallel to the dictionary values: start -> len)
        private static readonly Dictionary<long, int> _cellCount = new Dictionary<long, int>();

        // per frame
        private static readonly RtLightDesc[] _desc = new RtLightDesc[RtNative.MaxLights];
        private static int _count, _frame, _refresh;
        private static readonly int[] _heapI = new int[128];
        private static readonly float[] _heapS = new float[128];
        private static readonly int[] _sub = new int[RtNative.MaxLights];   // lamps submitted last frame (for fade-out)
        private static int _subN;
        private static readonly int[] _subNext = new int[RtNative.MaxLights];
        private static float _lastTime;

        // gather state machine
        private enum G { Idle, Find, Lights, BaseLights, Adv, Emit, Tex, TexWait, Finish, Glow, GlowTable, Grid, GridCount, GridFill, Refresh, Index, IndexIds, Indoor, IndoorPtr, Log, Spots, Done }   // 1.4: + GlowTable, GridCount, GridFill, IndexIds (sliced)
        private static G _g = G.Idle;
        private static Light[] _gl; private static BaseLight[] _gb; private static AdvancedLight[] _ga;
        private static int _gi;
        private static readonly HashSet<int> _switchable = new HashSet<int>();
        private static LampPages _build = new LampPages();   // pages, handed over at G.Grid
        private static int _cPoint, _cSpot, _cRect, _cTube, _cAdv, _cFake, _cDir, _cDead, _cExcl, _cZero, _cNeg, _cPool, _cFlick, _cMoving;
        private static double _gatherMs;
        private static readonly Stopwatch _sw = new Stopwatch();

        // stats (10 s line)
        private static float _nextStats;
        private static int _stFrames, _stSel, _stInRange, _stEnabled; private static double _stMeanI, _stTicks;

        // indoor
        private static AccessTools.FieldRef<AmbientLight, Dictionary<Camera, AmbientLight.CamSettings>> _cameras;
        private static bool _camerasTried, _indoorMissLogged, _indoorOkLogged;
        private static AmbientLight _amb; private static Camera _ambCam;
        private static RenderTexture _indoorRT, _indoorSrc;
        private static IntPtr _indoorPtr;
        private static int _indoorFrame = -1;
        private static float _nextAmbFind, _nextAmbCensus, _gatherDoneAt;
        private static AmbientLight[] _censusAmb;   // the scene read's census: AmbientLights of the map scenes (dropped at raid end)
        private static readonly SearchGate AmbGate = new SearchGate(3, 5f);
        private static bool _indoorOk;

        // ============================================================================================ hook points
        /// <summary>params.texIndoor: an owned ARGBHalf RT's native pointer (native copies it), or Zero.</summary>
        internal static IntPtr IndoorPtr { get { ResolveIndoor(); return _indoorOk ? _indoorPtr : IntPtr.Zero; } }
        /// <summary>The AmbientLight whose indoor texture we copy (its AmbientBlur feeds the game-match reference), or null.</summary>
        internal static AmbientLight Ambient => _indoorOk ? _amb : null;

        private static bool Bounce => RtFrame.B(RtLampsConfig.LampBounce, true) && _g == G.Done && (_n > 0 || RtFrame.B(RtDynamicLights.Enabled, true));   // dynamic lights need no static lamp

        internal static uint FrameFlags()
        {
            uint f = 0u;
            if (Bounce) f |= RtNative.FfLights;
            ResolveIndoor();
            if (_indoorOk) f |= RtNative.FfIndoor;
            return f;
        }

        internal static uint ShaderFlags()
        {
            uint f = 0u;
            if (Bounce) f |= RtNative.CfLamps;
            int view = RtFrame.I(RtConfig.DebugView, 0);
            if (RtFrame.B(RtLampsConfig.LampsOnly, false) || view == 14) f |= RtNative.CfLampsOnly;
            ResolveIndoor();
            if (_indoorOk && (RtFrame.F(RtLampsConfig.IndoorFactor, 0.2f) > 0f || RtGameMatch.On || RtReflections.NeedIndoor)) f |= RtNative.CfIndoor;   // also needed for game match and for reflections / specular occlusion (the game's reflection term is x (1 - indoor)); gLamp.w = 0 keeps the GI sky unscaled
            return f;
        }

        /// <summary>gLights / gLamp; selects this frame's lamps (Submit hands the same rows to the native).</summary>
        internal static void FillConstants(ref RtFrameConstants g, int slot)
        {
            _count = 0; RtDynamicLights.HintCount = 0;
            if (Bounce)
            {
                long t0 = Stopwatch.GetTimestamp();
                Select(new Vector3(g.cameraPos.x, g.cameraPos.y, g.cameraPos.z));
                _stTicks += Stopwatch.GetTimestamp() - t0;
            }
            int view = RtFrame.I(RtConfig.DebugView, 0);
            bool direct = RtFrame.B(RtLampsConfig.LampsOnly, false) && view == 13;
            g.lights = new RtUInt4
            {
                x = (uint)_count,
                y = (uint)Mathf.Clamp(RtFrame.I(RtLampsConfig.SamplesPerHit, 1), 1, 2),
                z = (uint)((slot & 3) * RtNative.MaxLights),
                w = direct ? 1u : 0u,
            };
            g.lamp = new Vector4(RtFrame.F(RtLampsConfig.LampStrength, 1f), 0.05f, RtFrame.F(RtLampsConfig.MaxRadiance, 8f),
                                 Mathf.Clamp01(RtFrame.F(RtLampsConfig.IndoorFactor, 0.2f)));
            StatsTick();
        }

        internal static void Submit(int slot, Camera cam)
        {
            // The scope view reads this slot's lamp rows (lights.z = slot x 256, lights.x = this count; native clamps to 8 and to what
            // was staged). Called by RtCamera right after a successful RtSubmitFrame, so this is the main view's last submitted frame.
            RtFrame.LastSubmittedSlot = slot & 3;
            RtFrame.LastLampCount = Bounce ? _count : 0;
            // Light-shadow rows (RtDirect: exact, reserved0.w, then stochastic, lights.w bits 8..15) follow the lights and the hint rows, also with bounce off
            // (FillConstants zeroes _count / HintCount then).
            // the area-shadow records (2 rows each, RtAreaShadows) follow the stochastic rows; the light-shaft rows, then the sun-shaft row come last.
            if (!Bounce && RtDirect.RowCount + RtDirect.ManyCount + RtAreaShadows.RecordCount + RtShafts.RowCount == 0 && !RtSunShafts.RowSent) return;
            int nRows = _count + RtDynamicLights.HintCount;
            nRows += RtDirect.CopyRows(_desc, nRows);
            nRows += RtAreaShadows.CopyRows(_desc, nRows);
            nRows += RtShafts.CopyRows(_desc, nRows);   // light-shaft rows
            nRows += RtSunShafts.CopyRow(_desc, nRows);  // the sun-shaft row: always the last row (RtShaftFirst() + lamp-shaft rows)
            int rc = RtNative.RtSubmitLights(slot, _desc, nRows);   // hint rows follow the lights; exact, stochastic light-shadow rows, area records, then shaft rows follow the hints
            if (rc < 0 && !_submitErrLogged) { _submitErrLogged = true; RtModule.Log("[lamps] RtSubmitLights returned " + rc); }
        }
        private static bool _submitErrLogged;

        internal static void RecordIndoorCopy(CommandBuffer b)
        {
            ResolveIndoor();
            if (!_indoorOk || _indoorSrc == null || _indoorRT == null) return;
            b.Blit(_indoorSrc, _indoorRT);   // Blit, not CopyTexture: sizes/formats may differ; point-filtered source
        }

        internal static void Tick()
        {
            if (_g == G.Done) return;
            try { GatherStep(); }
            catch (Exception e)
            {
                RtModule.Log("[lamps] gather failed, lamp bounce off this raid: " + e);
                _n = 0; _g = G.Done;
            }
        }

        internal static void EndRaid()
        {
            _g = G.Idle; _n = 0; _count = 0; _subN = 0; _frame = 0;
            RtDynamicLights.Clear();
            _areaIdx = new int[0]; RtAreaShadows.EndRaid();   // area-light shadows
            _lamps = new LampPages(); _build = new LampPages();   // pages (their references dropped)
            _switchable.Clear(); _cellStart.Clear(); _cellCount.Clear(); _byId.Clear(); _hotN = 0;
            _gridCellOf = null; _gridPos = null;   // a raid that ends inside the sliced grid build
            _emitById.Clear(); _texQ.Clear(); _w3Work.Clear(); _texData.Clear(); _gathered.Clear(); _glc = null; _gcg = null;
            _censusControllers = null; _censusGroups = null; _censusLights = null; _censusBaseLights = null; _censusAdv = null; _ctlOf.Clear(); _lampSpots = null;
            _cullListObjects = new HashSet<int>(); _partOffByList = new HashSet<int>(); _occlusionSwitched = new HashSet<int>();
            _texLit.Clear(); _glowN = 0; _refreshFrame = -1; RtGlow.EndRaid();   // glowing surfaces
            _gl = null; _gb = null; _ga = null;
            _amb = null; _ambCam = null; _indoorSrc = null; _indoorOk = false; _indoorFrame = -1;
            _censusAmb = null; _nextAmbCensus = 0f; _texGen++; _texPending = 0; _texIssued = false;   // 1.4: census AmbientLights, async cookie reads
            _gatherFrames = 0; _gatherMaxMs = 0;
            _indoorMissLogged = false; _indoorOkLogged = false;
            _scIndoorLogged = false; _scIndoorSrc = null; _scIndoorOk = false; _scIndoorFrame = -1;   // the scope's RT stays (prepared with view 1)
            // 1.4: the indoor target stays over the raid end (re-made only on a size change), so the next raid does not
            // 1.4: ask for its native pointer (a render-thread sync, 23 ms in a Woods raid frame) again; the menu prewarm made it.
        }

        // ============================================================================================ indoor
        private static void ResolveIndoor()
        {
            if (_g != G.Done) { _indoorOk = false; return; }   // raid scene READY + gathered (also keeps offline tests off Unity calls)
            int fc = Time.frameCount;
            if (fc == _indoorFrame) return;
            _indoorFrame = fc;
            _indoorOk = false;
            _indoorSrc = null;
            try
            {
                if (RtFrame.F(RtLampsConfig.IndoorFactor, 0.2f) <= 0f && !RtGameMatch.On) return;   // game match needs it too
                Camera cam = RtFrame.FpsCam; if (cam == null) cam = RtFrame.Cam;
                if (cam == null || RtFrame.W <= 0 || RtFrame.H <= 0) return;
                if (!_camerasTried)
                {
                    _camerasTried = true;
                    try { _cameras = AccessTools.FieldRefAccess<AmbientLight, Dictionary<Camera, AmbientLight.CamSettings>>("_cameras"); }
                    catch (Exception e) { RtModule.Log("[lamps] AmbientLight._cameras not found, indoor factor off: " + e.Message); }
                }
                if (_cameras == null) return;
                if (!ReferenceEquals(cam, _ambCam)) { _ambCam = cam; _amb = null; }
                if (_amb == null) _amb = cam.GetComponent<AmbientLight>();
                Dictionary<Camera, AmbientLight.CamSettings> d = _amb != null ? _cameras(_amb) : null;   // re-read every frame
                AmbientLight.CamSettings cs = null;
                if (d == null || !d.TryGetValue(cam, out cs) || cs == null)
                {
                    // the FPS camera has no AmbientLight of its own: find the one whose _cameras holds it, first among the
                    // AmbientLights the scene read's census found (no search), then by a whole-scene search (fallback)
                    cs = null;
                    if (_censusAmb != null && Time.unscaledTime >= _nextAmbCensus)
                    {
                        _nextAmbCensus = Time.unscaledTime + 0.5f;
                        foreach (AmbientLight o in _censusAmb)
                        {
                            Dictionary<Camera, AmbientLight.CamSettings> od = o != null ? _cameras(o) : null;
                            AmbientLight.CamSettings ocs;
                            if (od != null && od.TryGetValue(cam, out ocs) && ocs != null)
                            {
                                _amb = o; cs = ocs;
                                RtModule.Log("[lamps] indoor factor: AmbientLight found on '" + o.gameObject.name + "' (not on the camera '" + cam.name + "'; from the scene read's census)");
                                break;
                            }
                        }
                    }
                    if (cs == null && Time.unscaledTime >= _nextAmbFind && (_censusAmb == null || Time.unscaledTime - _gatherDoneAt > 3f)
                        && AmbGate.Allow(cam, Time.unscaledTime))   // whole-scene search: 3 times per camera at most, census first
                    {
                        _nextAmbFind = Time.unscaledTime + 5f;
                        long hs = RtHitch.Begin();
                        AmbientLight[] ambs = UnityEngine.Object.FindObjectsOfType<AmbientLight>();
                        RtHitch.End(hs, "search.ambient(lamps)");
                        foreach (AmbientLight o in ambs)
                        {
                            Dictionary<Camera, AmbientLight.CamSettings> od = o != null ? _cameras(o) : null;
                            AmbientLight.CamSettings ocs;
                            if (od != null && od.TryGetValue(cam, out ocs) && ocs != null)
                            {
                                _amb = o; cs = ocs;
                                RtModule.Log("[lamps] indoor factor: AmbientLight found on '" + o.gameObject.name + "' (not on the camera '" + cam.name + "')");
                                break;
                            }
                        }
                    }
                    if (cs == null) { MissIndoor(_amb == null ? "no AmbientLight holds the FPS camera yet" : "no AmbientLight entry for the FPS camera yet"); return; }
                }
                RenderTexture src = cs.Texture;                                   // by object reference (re-created on size changes)
                if (src == null) { MissIndoor("the AmbientLight indoor texture is null"); return; }
                PrepareIndoorRT(true);   // normally made by the gather's last steps already
                _indoorSrc = src;
                _indoorOk = _indoorPtr != IntPtr.Zero;
                if (_indoorOk && !_indoorOkLogged)
                {
                    _indoorOkLogged = true;
                    RtModule.Log("[lamps] indoor factor: AmbientLight texture " + src.width + "x" + src.height + " " + src.format
                                 + " -> owned ARGBHalf " + RtFrame.W + "x" + RtFrame.H + " (copied after lighting), strength "
                                 + RtFrame.F(RtLampsConfig.IndoorFactor, 0.2f).ToString("0.00"));
                }
            }
            catch (Exception e) { _indoorOk = false; MissIndoor("lookup failed: " + e.Message); }
        }

        /// The owned indoor-factor target at the render size (made or re-made on a size change); withPtr: also its native pointer
        /// (GetNativeTexturePtr syncs with the render thread, so the gather asks for it a frame after the creation).
        private static void PrepareIndoorRT(bool withPtr) => PrepareIndoorRT(withPtr, RtFrame.W, RtFrame.H);   // 1.4 (size argument)

        /// <summary>1.4: RtFrame.MenuPrewarm, before the PREWARM event (the render thread is idle then): the indoor target
        /// at the remembered render size with its native pointer, so no raid frame waits for the render thread for it.</summary>
        internal static void PrewarmIndoorRT(int w, int h)
        {
            long t0 = Stopwatch.GetTimestamp();
            PrepareIndoorRT(true, w, h);
            if (_indoorRT != null && _indoorPtr != IntPtr.Zero)
                RtModule.Log("[lamps] indoor target prepared in the menu: " + w + "x" + h + " ARGBHalf with its native pointer, "
                             + ((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency).ToString("0.0") + " ms (kept over raids)");
        }

        private static void PrepareIndoorRT(bool withPtr, int w, int h)   // 1.4 (was: the size from RtFrame.W / H)
        {
            try
            {
                if (w <= 0 || h <= 0) return;
                if (RtFrame.F(RtLampsConfig.IndoorFactor, 0.2f) <= 0f && !RtGameMatch.On) return;
                if (_indoorRT == null || _indoorRT.width != w || _indoorRT.height != h)
                {
                    if (_indoorRT != null) { _indoorRT.Release(); UnityEngine.Object.Destroy(_indoorRT); }
                    _indoorRT = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                    { name = "SPT-Redstone RT indoor", filterMode = FilterMode.Point, useMipMap = false, autoGenerateMips = false };
                    _indoorRT.Create();
                    _indoorPtr = IntPtr.Zero;
                }
                if (withPtr && _indoorPtr == IntPtr.Zero) _indoorPtr = _indoorRT.GetNativeTexturePtr();
            }
            catch (Exception e) { RtModule.Log("[lamps] indoor target not made: " + e.Message); }
        }

        /// The map's AmbientLight from the scene read's census (the one holding the FPS camera when known, else the first): for
        /// readers that would otherwise search the whole scene for it in the first ray-traced frame (reflections, sky ambient).
        internal static AmbientLight MapAmbient
        {
            get
            {
                if (_amb != null) return _amb;
                if (_censusAmb == null) return null;
                for (int i = 0; i < _censusAmb.Length; i++) if (_censusAmb[i] != null) return _censusAmb[i];
                return null;
            }
        }

        // ---- indoor factor of the scope's optic camera (RtScopeCamera): the same AmbientLight holds an entry per camera it lights
        // (AmbientLight._cameras[optic].Texture), copied into an own ARGBHalf RT of the optic size at the start of the scope's
        // AfterLighting buffer. Resolved once per frame after the main lookup; no allocation on a steady frame.
        private static RenderTexture _scIndoorRT, _scIndoorSrc;
        private static IntPtr _scIndoorPtr;
        private static int _scIndoorFrame = -1;
        private static bool _scIndoorOk, _scIndoorLogged;

        /// <summary>params.texIndoor of the scope view (owned RT's native pointer) or Zero when the scope has no indoor mask this frame.</summary>
        internal static IntPtr ScopeIndoorPtr(Camera optic, int w, int h) { ResolveScopeIndoor(optic, w, h); return _scIndoorOk ? _scIndoorPtr : IntPtr.Zero; }

        /// <summary>Blit of the optic camera's indoor texture into the owned RT (start of the scope's AfterLighting buffer).</summary>
        internal static void RecordScopeIndoorCopy(CommandBuffer b, Camera optic, int w, int h)
        {
            ResolveScopeIndoor(optic, w, h);
            if (!_scIndoorOk || _scIndoorSrc == null || _scIndoorRT == null) return;
            b.Blit(_scIndoorSrc, _scIndoorRT);
        }

        /// <summary>The scope's owned indoor RT is created at prewarm time, not on the first aim (RtScope.Wrap).</summary>
        internal static void EnsureScopeIndoorRT(int w, int h)
        {
            if (_scIndoorRT != null && _scIndoorRT.width == w && _scIndoorRT.height == h && _scIndoorPtr != IntPtr.Zero) return;
            FreeScopeIndoor();
            if (w <= 0 || h <= 0) return;
            _scIndoorRT = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            { name = "SPT-Redstone RT scope indoor", filterMode = FilterMode.Point, useMipMap = false, autoGenerateMips = false };
            if (!_scIndoorRT.Create()) { FreeScopeIndoor(); return; }
            _scIndoorPtr = _scIndoorRT.GetNativeTexturePtr();
        }

        internal static void FreeScopeIndoor()
        {
            if (_scIndoorRT != null) { _scIndoorRT.Release(); UnityEngine.Object.Destroy(_scIndoorRT); }
            _scIndoorRT = null; _scIndoorPtr = IntPtr.Zero; _scIndoorOk = false; _scIndoorSrc = null; _scIndoorFrame = -1;
        }

        private static void ResolveScopeIndoor(Camera optic, int w, int h)
        {
            int fc = Time.frameCount;
            if (fc == _scIndoorFrame) return;
            _scIndoorFrame = fc;
            _scIndoorOk = false;
            _scIndoorSrc = null;
            try
            {
                ResolveIndoor();   // the main lookup finds the AmbientLight (_amb) and the FieldRef
                if (!_indoorOk || _amb == null || _cameras == null || optic == null) return;
                if (_scIndoorRT == null || _scIndoorRT.width != w || _scIndoorRT.height != h || _scIndoorPtr == IntPtr.Zero) return;   // made at prewarm
                Dictionary<Camera, AmbientLight.CamSettings> d = _cameras(_amb);
                AmbientLight.CamSettings cs;
                if (d == null || !d.TryGetValue(optic, out cs) || cs == null || cs.Texture == null) return;   // the entry appears after the optic camera's first render
                _scIndoorSrc = cs.Texture;
                _scIndoorOk = true;
                if (!_scIndoorLogged)
                {
                    _scIndoorLogged = true;
                    RtModule.Log("[scope] indoor factor: the optic camera's AmbientLight texture " + _scIndoorSrc.width + "x" + _scIndoorSrc.height + " "
                                 + _scIndoorSrc.format + " -> owned ARGBHalf " + w + "x" + h + " (copied after lighting)");
                }
            }
            catch (Exception) { _scIndoorOk = false; }
        }

        private static void MissIndoor(string why)
        {
            if (_indoorMissLogged || Time.frameCount < 60) return;   // the entry appears after the camera's first render
            _indoorMissLogged = true;
            RtModule.Log("[lamps] indoor factor off for now (factor 1): " + why);
        }

        // ============================================================================================ gather
        private static void GatherStep()
        {
            _sw.Reset(); _sw.Start();
            G at = _g; int gc0 = GC.CollectionCount(0);   // the step and the garbage collections of the largest frame
            switch (_g)
            {
                case G.Idle:
                    _gatherFrames = 0; _gatherMaxMs = 0; _gatherMaxStep = G.Idle; _gatherMaxGc = 0;
                    _texAsync = SystemInfo.supportsAsyncGPUReadback; _texIssued = false; _texPending = 0; _texGen++;
                    _build.Clear(); _switchable.Clear();
                    _cPoint = _cSpot = _cRect = _cTube = _cAdv = _cFake = _cDir = _cDead = _cExcl = _cZero = _cNeg = _cPool = _cFlick = _cMoving = 0;
                    _cZoneKept = _cZoneNow = 0;
                    AreaSkippedAmbient = AreaSkippedNegative = 0;   // area-light shadows
                    W3Reset();
                    _glowN = 0;
                    _gatherMs = 0;
                    _g = G.Find;
                    break;
                case G.Find:
                    // the lamp set comes from the scene read's census (one walk of the loaded scenes, inactive objects included:
                    // ReceiveCensus); the whole-scene searches are only the fallback when no census was handed over
                    _fromCensus = _censusLights != null;
                    if (_fromCensus)
                    {
                        _glc = _censusControllers; _gcg = _censusGroups; _gl = _censusLights; _gb = _censusBaseLights; _ga = _censusAdv;
                    }
                    else
                    {
                        _glc = Resources.FindObjectsOfTypeAll<EFT.Interactive.LampController>();   // for emissive fixtures too
                        _gcg = Resources.FindObjectsOfTypeAll<ControlledLampGroup>();
                        _gl = Resources.FindObjectsOfTypeAll<Light>();
                        _gb = Resources.FindObjectsOfTypeAll<BaseLight>();
                        _ga = Resources.FindObjectsOfTypeAll<AdvancedLight>();
                    }
                    _censusControllers = null; _censusGroups = null; _censusLights = null; _censusBaseLights = null; _censusAdv = null;
                    _ctlOf.Clear();
                    foreach (EFT.Interactive.LampController lc in _glc)
                    {
                        if (lc == null || !lc.gameObject.scene.IsValid()) continue;
                        AddSwitchable(lc.OnObjects); AddSwitchable(lc.OffObjects); AddSwitchable(lc.DestroyedObjects);
                        OwnLights(lc, lc.Lights); OwnLights(lc, lc.AreaAndTubeLights); OwnLights(lc, lc.CustomLights);
                    }
                    _gi = 0;
                    _g = G.Lights;
                    break;
                case G.Lights:
                    while (_gi < _gl.Length && _sw.Elapsed.TotalMilliseconds < 2.0) TakeLight(_gl[_gi++]);
                    if (_gi >= _gl.Length) { _gi = 0; _g = G.BaseLights; }
                    break;
                case G.BaseLights:
                    while (_gi < _gb.Length && _sw.Elapsed.TotalMilliseconds < 2.0) TakeBase(_gb[_gi++]);
                    if (_gi >= _gb.Length) { _gi = 0; _g = G.Adv; }
                    break;
                case G.Adv:
                    while (_gi < _ga.Length && _sw.Elapsed.TotalMilliseconds < 2.0) TakeAdv(_ga[_gi++]);
                    if (_gi >= _ga.Length) { _gi = 0; BuildLightCells(); _g = G.Emit; }
                    break;
                case G.Emit:   // sliced like the other steps (Ground Zero has about 2,100 LampControllers)
                    {
                        int nlc = _glc != null ? _glc.Length : 0, ntot = nlc + (_gcg != null ? _gcg.Length : 0);
                        while (_gi < ntot && _sw.Elapsed.TotalMilliseconds < 2.0) { if (_gi < nlc) W3EmitLc(_glc[_gi]); else W3EmitCg(_gcg[_gi - nlc]); _gi++; }
                        if (_gi >= ntot) { _gi = 0; _g = G.Tex; }
                    }
                    break;
                case G.Tex:    // 1.4: Blit + asynchronous readback per texture (no GPU sync), issued within the 2 ms slice
                    if (!_texAsync)
                    {
                        // no async readback on this system: the synchronous read (a GPU sync each), at least one per frame
                        do { if (_gi < _texQ.Count) W3ReadTex(_texQ[_gi++]); } while (_gi < _texQ.Count && _sw.Elapsed.TotalMilliseconds < 2.0);
                        if (_gi >= _texQ.Count) { _gi = 0; _g = G.Finish; }
                        break;
                    }
                    if (!_texIssued) { _texIssued = true; _texWaitFrames = 0; _texIssueAt = Time.realtimeSinceStartup; }
                    while (_gi < _texQ.Count && _sw.Elapsed.TotalMilliseconds < 2.0) W3RequestTex(_texQ[_gi++]);
                    if (_gi >= _texQ.Count) { _gi = 0; _g = G.TexWait; }
                    break;
                case G.TexWait:   // the readbacks complete on their own (callbacks on the main thread); bounded wait
                    _texWaitFrames++;
                    if (_texPending > 0 && Time.realtimeSinceStartup - _texIssueAt < TexWaitSeconds) break;
                    if (_texPending > 0) { _cCookieFail += _texPending; RtModule.Log("[lamps] " + _texPending + " texture readbacks still pending after " + TexWaitSeconds.ToString("F0") + " s: their lamps keep factor 1"); }
                    _texGen++; _texPending = 0; _texIssued = false;   // late callbacks are ignored
                    _g = G.Finish;
                    break;
                case G.Finish:
                    while (_gi < _w3Work.Count && _sw.Elapsed.TotalMilliseconds < 2.0) W3Finish(_w3Work[_gi++]);
                    if (_gi >= _w3Work.Count) { W3Done(); _gi = 0; _g = G.Glow; }
                    break;
                case G.Glow:   // glowing surfaces without a controller (RtGlow): classes, rect rows of the emitters, the emission table
                    while (_gi < RtGlow.SiteCount && _sw.Elapsed.TotalMilliseconds < 2.0)
                    {
                        if (RtGlow.GatherOne(_gi, PosCoveredFn, out RtGlow.Spec sp))
                            AddEmitRects(sp.R, sp.Sub, sp.HasVis && sp.Flicker < 0, sp.VisMax, sp.EmitRef, sp.ColorId, sp.Gamma, sp.Linear, sp.C, sp.T, sp.N,
                                         sp.Ha, sp.Hb, sp.Hd, sp.Side, sp.Range, true, true, sp.P0, sp.Flicker);
                        _gi++;
                    }
                    if (_gi >= RtGlow.SiteCount) { _gi = 0; _g = G.GlowTable; }
                    break;
                case G.GlowTable:   // the emission table in a frame of its own (not behind the last glow sites)
                    RtGlow.FinishGather();
                    _g = G.Grid;
                    break;
                // the table's last steps, each sliced or in a frame of its own (the single grid step was an 18 ms frame after the
                // raid showed on Customs before 1.4: 7,069 lamps refreshed, indexed and logged at once)
                case G.Grid:                         // the lamp array here, the cells sliced (GridCount, GridFill)
                    GridBegin();
                    _gi = 0; _g = G.GridCount;
                    break;
                case G.GridCount:
                    while (_gi < _n && _sw.Elapsed.TotalMilliseconds < 2.0) { GridCountOne(_gi); _gi++; }
                    if (_gi >= _n) { GridSlots(); _gi = 0; _g = G.GridFill; }
                    break;
                case G.GridFill:
                    while (_gi < _n && _sw.Elapsed.TotalMilliseconds < 2.0) { GridFillOne(_gi); _gi++; }
                    if (_gi >= _n) { _gridCellOf = null; _gridPos = null; _gi = 0; _g = G.Refresh; }
                    break;
                case G.Refresh:                      // the live state of every lamp, 2 ms a frame
                    while (_gi < _n && _sw.Elapsed.TotalMilliseconds < 2.0) { RefreshState(ref _lamps[_gi]); _lamps[_gi].lastSel = -1000; _gi++; }
                    if (_gi >= _n) { _gi = 0; _g = G.Index; }
                    break;
                case G.Index:                        // area rows, then the id maps for the switch postfixes sliced
                    BuildAreaIndex();
                    _gi = 0; _g = G.IndexIds;
                    break;
                case G.IndexIds:
                    while (_gi < _n && _sw.Elapsed.TotalMilliseconds < 2.0) { IndexOne(_gi); _gi++; }
                    if (_gi >= _n) { _gi = 0; _g = G.Indoor; }
                    break;
                case G.Indoor:                       // the indoor-factor target made now (not in the first frame that uses it)
                    PrepareIndoorRT(false);
                    _g = G.IndoorPtr;
                    break;
                case G.IndoorPtr:                    // its native pointer (a render-thread sync) one frame later
                    PrepareIndoorRT(true);
                    _g = G.Log;
                    break;
                case G.Log:
                    LogReady();
                    _g = G.Spots;
                    break;
                case G.Spots:
                    LogSpots();
                    _gatherMs += _sw.Elapsed.TotalMilliseconds;
                    _gatherFrames++; if (_sw.Elapsed.TotalMilliseconds > _gatherMaxMs) { _gatherMaxMs = _sw.Elapsed.TotalMilliseconds; _gatherMaxStep = at; _gatherMaxGc = GC.CollectionCount(0) - gc0; }
                    _gatherDoneAt = Time.unscaledTime;
                    _doneFrame = Time.frameCount;
                    _g = G.Done;
                    RtModule.Log("[lamps] lamp table complete: gathered in " + _gatherMs.ToString("0.0") + " ms of work over " + _gatherFrames
                                 + " frames, at most " + _gatherMaxMs.ToString("0.0") + " ms in one frame (step " + _gatherMaxStep + (_gatherMaxGc > 0 ? ", " + _gatherMaxGc + " garbage collection(s) in it" : "")
                                 + "); area-light and vehicle / fire consumers start " + AreaDelayFrames + " frames later");   // + step
                    _gl = null; _gb = null; _ga = null; _glc = null; _gcg = null; _texQ.Clear(); _w3Work.Clear(); _texData.Clear(); _gathered.Clear();
                    _ctlOf.Clear(); _lampSpots = null;   // the light-position index lives only for the gather
                    break;
            }
            _sw.Stop();
            if (_g != G.Done)
            {
                _gatherMs += _sw.Elapsed.TotalMilliseconds;
                _gatherFrames++; if (_sw.Elapsed.TotalMilliseconds > _gatherMaxMs) { _gatherMaxMs = _sw.Elapsed.TotalMilliseconds; _gatherMaxStep = at; _gatherMaxGc = GC.CollectionCount(0) - gc0; }
            }
        }

        private static int _gatherFrames; private static double _gatherMaxMs;   // the "[lamps] map" line: frames and the largest frame
        private static G _gatherMaxStep = G.Idle; private static int _gatherMaxGc;   // which step the largest frame was

        private static void AddSwitchable(GameObject[] gos)
        {
            if (gos == null) return;
            for (int i = 0; i < gos.Length; i++) if (gos[i] != null) _switchable.Add(gos[i].GetInstanceID());
        }

        private static void OwnLights<T>(EFT.Interactive.LampController lc, T[] lights) where T : UnityEngine.Object
        {
            if (lights == null) return;
            for (int i = 0; i < lights.Length; i++) if (lights[i] != null) _ctlOf[lights[i].GetInstanceID()] = lc;
        }

        // ------------------------------------------------------------------ the scene read's census (RtScene.CollectSources)
        private static EFT.Interactive.LampController[] _censusControllers; private static ControlledLampGroup[] _censusGroups;
        private static Light[] _censusLights; private static BaseLight[] _censusBaseLights; private static AdvancedLight[] _censusAdv;
        private static HashSet<int> _cullListObjects = new HashSet<int>(), _partOffByList = new HashSet<int>(), _occlusionSwitched = new HashSet<int>();
        private static bool _fromCensus;
        private static readonly Dictionary<int, EFT.Interactive.LampController> _ctlOf = new Dictionary<int, EFT.Interactive.LampController>();
        private static int _cZoneKept, _cZoneNow;

        /// Lamps follow the game's culling lists by their real switch state (on by default): a lamp that
        /// the game culls by zone, distance or occlusion counts with the state its controller gives it. Our lamp range and the
        /// per-frame lamp budget still bound the cost. False = the 1.3 rule (culled = off, culled at the gather = never).
        /// Setting "Lamps follow their real switch state" (RT: 6. Lamps, advanced, default on); on when the settings are not bound.
        internal static bool RealSwitchState => RtLampsConfig.RealSwitchState == null || RtLampsConfig.RealSwitchState.Value;

        /// The scene read hands over what its census found (every object of the loaded map scenes, inactive included) and its
        /// culling-list id sets. The gather takes them at its start; EndRaid drops them.
        internal static void ReceiveCensus(EFT.Interactive.LampController[] controllers, ControlledLampGroup[] groups, Light[] lights, BaseLight[] baseLights,
                                        AdvancedLight[] adv, AmbientLight[] ambients, HashSet<int> cullListObjects, HashSet<int> partOffByList, HashSet<int> occlusionSwitched)
        {
            _censusControllers = controllers; _censusGroups = groups; _censusLights = lights; _censusBaseLights = baseLights; _censusAdv = adv;
            _censusAmb = ambients != null && ambients.Length > 0 ? ambients : null;
            _cullListObjects = cullListObjects ?? new HashSet<int>(); _partOffByList = partOffByList ?? new HashSet<int>(); _occlusionSwitched = occlusionSwitched ?? new HashSet<int>();
        }

        /// Can this light / emitter ever shine? Active, or every inactive object from it to its root (itself included) can be switched
        /// on by the game: an object of a LampController's On / Off / Destroyed lists (Switch activates them), a root the hideout
        /// switches, or (RealSwitchState) an object a culling list has switched off for now (zone, distance, occlusion).
        private static bool MaySwitchOn(GameObject go)
        {
            if (go.activeInHierarchy) return true;
            bool byList = false;
            for (Transform t = go.transform; t != null; t = t.parent)
            {
                GameObject g = t.gameObject;
                if (g.activeSelf) continue;
                int id = g.GetInstanceID();
                if (_switchable.Contains(id) || RtHideout.IsSwitchableRoot(id)) continue;
                if (RealSwitchState && _cullListObjects.Contains(id)) { byList = true; continue; }
                return false;
            }
            if (byList) _cZoneKept++;
            return true;
        }

        /// The light's component is not drawn now. Is that the game's culling (zone list, distance sphere, occlusion) while the lamp is
        /// switched on? Disabled: only when a culling list disables it; inactive: only when every inactive object above it is off by a
        /// culling list; and never while its controller is off or destroyed. The intensity then comes from the unculled base x the
        /// controller's multiplier (a group or switch that turns it off writes 0 there).
        private static bool CulledButOn(ref Lamp m, Behaviour comp)
        {
            if (!RealSwitchState || comp == null) return false;
            if (!comp.enabled && !m.zoneComp) return false;
            if (!comp.gameObject.activeInHierarchy)
            {
                if (!m.zoneChain || RtSceneFilter.SwitchedOffOnPath(comp.transform, _cullListObjects, false)) return false;
            }
            if (!ReferenceEquals(m.ctl, null))
            {
                if (m.ctl == null) return false;   // destroyed controller
                var s = m.ctl.LampState;
                if (s == EFT.Interactive.Turnable.EState.Off || s == EFT.Interactive.Turnable.EState.Destroyed) return false;
            }
            return true;
        }

        /// The zone fields of a gathered lamp (once, at the gather).
        private static void ZoneFacts(ref Lamp m, Component comp)
        {
            if (comp == null) return;
            m.zoneComp = _partOffByList.Contains(comp.GetInstanceID());
            Transform up = comp.transform;
            while (up && !m.zoneChain) { m.zoneChain = _cullListObjects.Contains(up.gameObject.GetInstanceID()); up = up.parent; }
            if (_ctlOf.TryGetValue(comp.GetInstanceID(), out EFT.Interactive.LampController c)) m.ctl = c;
            if (!comp.gameObject.activeInHierarchy && m.zoneChain) _cZoneNow++;
        }

        private static bool Excluded(GameObject go)
        {
            if (go.GetComponent<DynamicFakeGI>() != null || go.GetComponent<SpotLightFakeGI>() != null) { _cFake++; return true; }
            // Systems.Effects.LightPool is a plain class, not a component: its "LightOfPool" lights live under the
            // DontDestroyOnLoad object "LightOfPool Parent", so they are recognised by that root name
            Transform root = go.transform.root;
            if (root != null && root.name == "LightOfPool Parent") { _cPool++; return true; }
            if (go.GetComponentInParent<EFT.Player>(true) != null || go.GetComponentInParent<EFT.Interactive.LootItem>(true) != null
                || go.GetComponentInParent<Camera>(true) != null)
            { _cExcl++; return true; }
            return false;
        }

        private static void TakeLight(Light l)
        {
            if (l == null) return;
            GameObject go = l.gameObject;
            if (!go.scene.IsValid()) return;
            if (l.type == LightType.Directional) { _cDir++; return; }
            bool pointOrSpot = l.type == LightType.Point || l.type == LightType.Spot;
            if (!pointOrSpot) return;
            if (l.bakingOutput.isBaked && l.bakingOutput.lightmapBakeType == LightmapBakeType.Baked) return;
            if (Excluded(go)) return;
            if (!MaySwitchOn(go)) { _cDead++; return; }
            CullingLightObject clo = go.GetComponent<CullingLightObject>();
            float baseI = clo != null ? (clo._useLightIntensityFromEditor ? clo._maxLightIntensity : l.intensity) : l.intensity;
            EFT.Visual.LightFlicker fl = go.GetComponent<EFT.Visual.LightFlicker>();   // base intensity = the flicker's mean
            if (fl != null) { baseI = fl.IntensityShift + 0.5f * fl.Intensity; _cFlick++; }
            if (!(baseI > 0f)) { _cZero++; return; }
            Lamp m = new Lamp
            {
                kind = KindUnity, light = l, tr = l.transform, clo = clo, baseI = baseI, alive = true,
                type = l.type == LightType.Spot ? RtNative.LightSpot : RtNative.LightPoint,
                pos = l.transform.position, range = Mathf.Min(l.range, MaxPointRange), color = l.color,
                flick = fl, flickI = baseI, moving = IsMoving(go),
                hasCookie = l.cookie != null, cullMask = l.cullingMask, uRange = l.range,
                rightOct = l.type == LightType.Spot ? RtPackOct(l.transform.right) : 0u,
            };
            m.reach = m.range;
            if (clo != null) SetFade(ref m, clo._fadeStartDistance, clo._fadeEndDistance);
            m.desc.typeFlags = m.type | RtNative.LightfShadow;
            m.desc.range = m.range;
            m.desc.sizeA = 0.05f;
            m.desc.cosOuter = -1f; m.desc.cosInner = -1f;
            if (m.type == RtNative.LightSpot)
            {
                Vector3 f = l.transform.forward;
                m.desc.dx = f.x; m.desc.dy = f.y; m.desc.dz = f.z;
                m.desc.cosOuter = Mathf.Cos(0.5f * l.spotAngle * Mathf.Deg2Rad);
                m.desc.cosInner = Mathf.Cos(0.5f * Mathf.Min(l.innerSpotAngle, l.spotAngle) * Mathf.Deg2Rad);
                _cSpot++;
            }
            else _cPoint++;
            W3Cookie(l, _build.Count);
            _gathered.Add(l.GetInstanceID()); if (clo != null) _gathered.Add(clo.GetInstanceID());   // fixtures with a gathered Light get no emissive rows
            ZoneFacts(ref m, l);
            _build.Add(m);
        }

        private static void TakeBase(BaseLight b)
        {
            if (b == null) return;
            GameObject go = b.gameObject;
            if (!go.scene.IsValid()) return;
            AreaLight al = b as AreaLight; TubeLight tl = b as TubeLight;
            if (al == null && tl == null) return;
            if ((al != null && (al.m_Negative || al.m_Ambient)) || (tl != null && (tl.m_Negative || tl.m_Ambient)))
            {
                _cNeg++;
                if (al != null) { if (al.m_Ambient) AreaSkippedAmbient++; else AreaSkippedNegative++; }   // census
                return;
            }
            if (Excluded(go)) return;
            if (!MaySwitchOn(go)) { _cDead++; return; }
            CullingAdvancedLightObject calo = go.GetComponentInParent<CullingAdvancedLightObject>(true);
            float baseI = calo != null && calo._maxLightIntensity > 0f ? calo._maxLightIntensity : b.m_Intensity;
            if (!(baseI > 0f)) { _cZero++; return; }
            Transform t = b.transform;
            Lamp m = new Lamp { kind = al != null ? KindArea : KindTube, bl = b, tr = t, calo = calo, baseI = baseI, alive = true, moving = IsMoving(go) };
            if (calo != null) SetFade(ref m, calo._fadeStartDistance, calo._fadeEndDistance);
            Vector3 ls = t.lossyScale;
            if (al != null)
            {
                m.type = RtNative.LightRect; m.color = al.m_Color;
                Vector3 f = t.forward, r = t.right;
                m.pos = t.position + f * 0.01f;
                // AreaLight.CalculateSize / GetFrustumBounds, replicated (Init may not have run on an inactive lamp)
                Vector3 v = new Vector3(al.length * al.size, al.size, al.depth);
                Vector3 box;
                if (!al.m_Spot && !al.m_Shadows) box = Vector3.Max(al.m_ClipBoxSize, v);
                else if (al.m_Angle == 0f) box = v;
                else
                {
                    float tn = Mathf.Tan(al.m_Angle * 0.5f * Mathf.Deg2Rad), n2 = v.y * 0.5f / Mathf.Max(tn, 1e-4f);
                    float h = (n2 + v.z) * tn * 2f;
                    box = new Vector3(v.x * h / Mathf.Max(v.y, 1e-4f), h, v.z);
                }
                m.desc.dx = f.x; m.desc.dy = f.y; m.desc.dz = f.z;
                m.desc.tangentOct = RtPackOct(r);
                m.desc.sizeA = 0.5f * al.length * al.size * Mathf.Abs(ls.x);
                m.desc.sizeB = 0.5f * al.size * Mathf.Abs(ls.y);
                m.desc.boxX = 0.5f * box.x * Mathf.Abs(ls.x);
                m.desc.boxY = 0.5f * box.y * Mathf.Abs(ls.y);
                m.desc.range = box.z * Mathf.Abs(ls.z);
                m.desc.hardness = al.m_Hardness;
                m.range = m.desc.range;
                m.reach = Mathf.Sqrt(m.desc.range * m.desc.range + m.desc.boxX * m.desc.boxX + m.desc.boxY * m.desc.boxY);
                _cRect++;
            }
            else
            {
                m.type = RtNative.LightTube; m.color = tl.m_Color;
                m.pos = t.position;
                m.desc.tangentOct = RtPackOct(t.up);
                m.desc.sizeA = 0.5f * tl.m_Length;
                m.desc.sizeB = tl.m_Radius;
                m.desc.range = tl.m_Range + tl.m_Radius + 0.5f * (tl.m_Length - tl.m_Radius);
                m.range = m.desc.range;
                m.reach = m.desc.range + m.desc.sizeA;
                _cTube++;
            }
            m.desc.cosOuter = -1f; m.desc.cosInner = -1f;
            m.desc.typeFlags = m.type | RtNative.LightfShadow;
            _gathered.Add(b.GetInstanceID());
            ZoneFacts(ref m, b);
            _build.Add(m);
        }

        private static void TakeAdv(AdvancedLight a)
        {
            if (a == null) return;
            GameObject go = a.gameObject;
            if (!go.scene.IsValid()) return;
            if (a.LightType != AdvancedLight.LightTypeEnum.Point || a.FullScreen) { _cDir++; return; }
            if (Excluded(go)) return;
            if (!MaySwitchOn(go)) { _cDead++; return; }
            if (!(a.Radius > 0f)) { _cZero++; return; }
            Transform t = a.LightPosition != null ? a.LightPosition : a.transform;
            Lamp m = new Lamp { kind = KindAdv, adv = a, tr = t, baseI = 1f, alive = true, type = RtNative.LightPoint,
                                pos = t.position, range = Mathf.Min(a.Radius, MaxPointRange), color = a.Color, moving = IsMoving(go) };
            m.reach = m.range;
            m.desc.typeFlags = RtNative.LightPoint | RtNative.LightfShadow;
            m.desc.range = m.range; m.desc.sizeA = 0.05f; m.desc.cosOuter = -1f; m.desc.cosInner = -1f;
            _cAdv++;
            _gathered.Add(a.GetInstanceID());
            ZoneFacts(ref m, a);
            _build.Add(m);
        }

        /// <summary>Rotating alarm lights move every frame (checked at gather time only).</summary>
        private static bool IsMoving(GameObject go)
        {
            bool mv = go.GetComponentInParent<AlarmRotateLight>(true) != null;
            if (mv) _cMoving++;
            return mv;
        }

        /// <summary>Unculled live intensity of a flickering lamp: intensity / CullingCoef (CullingCoef = CullingLightObject fade x
        /// visibility x IntensityMultiplier) x IntensityMultiplier; while culled (coef 0), the last value x the multiplier.</summary>
        private static float FlickerI(ref Lamp m)
        {
            float mult = m.clo != null ? m.clo.IntensityMultiplier : 1f;
            if (!m.flick.isActiveAndEnabled) return m.clo != null ? m.baseI * mult : m.light.intensity;
            float cc = m.flick.CullingCoef;
            if (cc > 1e-3f) m.flickI = m.light.intensity / cc;
            return m.flickI * mult;
        }

        private static void SetFade(ref Lamp m, float start, float end)
        {
            if (end <= 0f || end < start) return;
            m.fadeS2 = start * start;
            m.fadeLen2 = end * end - start * start;
        }

        /// <summary>RtPackSnorm16x2(RtOctEncodeSigned(v)): low 16 bits = x (Bindings.hlsli RtUnpackTriNormal).</summary>
        private static uint RtPackOct(Vector3 v)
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

        private static long GridCell(int cx, int cz) => ((long)cx << 32) ^ (uint)cz;

        // 1.4: the grid in slices (GridBegin, GridCountOne x n, GridSlots, GridFillOne x n). The first Customs read of
        // a 1.4 test build (before the season re-read) had 35,662 rows: the single-frame build, index and table were a 55.8 ms frame.
        private static long[] _gridCellOf;
        private static Dictionary<long, int> _gridPos;

        private static void GridBegin()
        {
            Generation++;
            _n = _build.Count;
            _lamps = _build;                 // the built pages are the table (was ToArray: a 12 MB copy in one frame)
            _build = new LampPages();
            _cellStart.Clear(); _cellCount.Clear();
            _gridCellOf = new long[_n];
        }

        private static void GridCountOne(int i)
        {
            long k = GridCell(Mathf.FloorToInt(_lamps[i].pos.x / Cell), Mathf.FloorToInt(_lamps[i].pos.z / Cell));
            _gridCellOf[i] = k;
            int c; _cellCount.TryGetValue(k, out c); _cellCount[k] = c + 1;
        }

        private static void GridSlots()
        {
            int start = 0;
            var keys = new List<long>(_cellCount.Keys);
            _cellLen = new int[keys.Count];
            var fill = new Dictionary<long, int>(keys.Count);
            for (int j = 0; j < keys.Count; j++)
            {
                _cellStart[keys[j]] = j;          // value = slot j; _cellLen[j] = count, start in _slotStart[j]
                _cellLen[j] = _cellCount[keys[j]];
                fill[keys[j]] = start;
                start += _cellLen[j];
            }
            _slotStart = new int[keys.Count];
            for (int j = 0; j < keys.Count; j++) _slotStart[j] = fill[keys[j]];
            _cellIdx = new int[_n];
            _gridPos = fill;
        }

        private static void GridFillOne(int i) { long k = _gridCellOf[i]; int p = _gridPos[k]; _cellIdx[p] = i; _gridPos[k] = p + 1; }

        /// The AreaLight rows of the table (RtAreaShadows reads them; no scene scan of its own); then (IndexOne, sliced) the id maps
        /// of the switch postfixes. After the sliced state refresh.
        private static void BuildAreaIndex()
        {
            int na = 0;
            for (int i = 0; i < _n; i++) if (_lamps[i].kind == KindArea) na++;
            _areaIdx = new int[na]; na = 0;
            for (int i = 0; i < _n; i++) if (_lamps[i].kind == KindArea) _areaIdx[na++] = i;
            _byId.Clear();   // Light / BaseLight / AdvancedLight instance id -> lamp (for the switch postfixes)
            _emitById.Clear();   // renderer instance id -> first emissive row
        }

        private static void IndexOne(int i)
        {
            if (_lamps[i].kind == KindEmit) { Renderer rr = _lamps[i].rend; if (rr != null && !_emitById.ContainsKey(rr.GetInstanceID())) _emitById[rr.GetInstanceID()] = i; return; }   // first row; the rows of a renderer are consecutive
            UnityEngine.Object o = _lamps[i].kind == KindUnity ? (UnityEngine.Object)_lamps[i].light : _lamps[i].kind == KindAdv ? (UnityEngine.Object)_lamps[i].adv : _lamps[i].bl;
            if (o != null) _byId[o.GetInstanceID()] = i;
        }
        private static int[] _slotStart = new int[0];

        // ============================================================================================ switch hooks
        // A lamp that is switched on is not in the top K, and the round-robin refresh alone would take seconds to notice it on
        // large maps. Postfixes on the two choke points put the touched lamps on a "hot" list that is refreshed every frame for a
        // while (LampController.Switch ramps / flickers its multiplier over TurnedOnLength).
        private static readonly Dictionary<int, int> _byId = new Dictionary<int, int>();
        private const int HotMax = 512;
        private static readonly int[] _hot = new int[HotMax];
        private static readonly float[] _hotUntil = new float[HotMax];
        private static int _hotN;
        private static bool _hooks;

        internal static void Install(Harmony h, Action<string> warn)
        {
            try
            {
                MethodBase a = AccessTools.DeclaredMethod(typeof(ControlledLampGroup), nameof(ControlledLampGroup.SetLightState), new[] { typeof(bool) });
                MethodBase b = AccessTools.DeclaredMethod(typeof(EFT.Interactive.LampController), nameof(EFT.Interactive.LampController.Switch), new[] { typeof(EFT.Interactive.Turnable.EState) });
                if (a == null || b == null) throw new MissingMethodException((a == null ? "ControlledLampGroup.SetLightState " : "") + (b == null ? "LampController.Switch" : ""));
                h.Patch(a, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtLamps), nameof(GroupPostfix))));
                h.Patch(b, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtLamps), nameof(SwitchPostfix))));
                _hooks = true;
            }
            catch (Exception e) { warn?.Invoke("[lamps] switch postfixes not installed (" + e.Message + "): switched lamps are seen by the round-robin refresh only"); }
        }
        internal static bool HooksInstalled => _hooks;

        private static void GroupPostfix(ControlledLampGroup __instance)
        {
            try
            {
                if (_g != G.Done || __instance == null) return;
                float until = Time.unscaledTime + 3f;
                HotAll(__instance._lights, until); HotAll(__instance._baseLights, until);
                HotRenderers(__instance._meshRenderers, until);   // emissive rows
                if (__instance._lampControllers != null)
                    for (int i = 0; i < __instance._lampControllers.Length; i++) HotController(__instance._lampControllers[i], until);
            }
            catch (Exception) { }
        }

        private static void SwitchPostfix(EFT.Interactive.LampController __instance)
        {
            try { if (_g == G.Done) HotController(__instance, Time.unscaledTime + 10f); }
            catch (Exception) { }
        }

        private static void HotController(EFT.Interactive.LampController lc, float until)
        {
            if (lc == null) return;
            HotAll(lc.Lights, until); HotAll(lc.AreaAndTubeLights, until); HotAll(lc.CustomLights, until);
            if (lc._materialsWithEmission != null)   // emissive rows
                for (int k = 0; k < lc._materialsWithEmission.Length; k++) { var me = lc._materialsWithEmission[k]; if (me != null && me.Renderer != null) HotRenderer(me.Renderer, until); }
        }

        private static void HotAll<T>(T[] objs, float until) where T : UnityEngine.Object
        {
            if (objs == null) return;
            for (int k = 0; k < objs.Length; k++)
            {
                T o = objs[k];
                int i;
                if (o == null || !_byId.TryGetValue(o.GetInstanceID(), out i)) continue;
                int j = 0;
                while (j < _hotN && _hot[j] != i) j++;
                if (j == _hotN) { if (_hotN >= HotMax) continue; _hotN++; }
                _hot[j] = i; _hotUntil[j] = until;
                RefreshState(ref _lamps[i]);          // at once: ControlledLampGroup sets its multipliers synchronously
            }
        }

        /// <summary>1.4: a switch event outside the lamp table's own hooks (gas lamps, candles, garlands) wakes
        /// the table's lamps of these Lights at once: their state is read now and again every frame for `seconds` (the game's
        /// fade). Lights not in the table are ignored; nothing happens before the gather is complete. Main thread.</summary>
        internal static void Hot(Light[] lights, float seconds)
        {
            try
            {
                if (_g != G.Done || lights == null || lights.Length == 0) return;
                HotAll(lights, Time.unscaledTime + Mathf.Clamp(seconds, 0f, 30f));
            }
            catch (Exception) { }
        }

        private static void HotRefresh(float now)
        {
            for (int j = _hotN - 1; j >= 0; j--)
            {
                if (now > _hotUntil[j] || _hot[j] >= _n) { _hotN--; _hot[j] = _hot[_hotN]; _hotUntil[j] = _hotUntil[_hotN]; continue; }
                RefreshState(ref _lamps[_hot[j]]);
            }
        }

        // ============================================================================================ per frame
        private static float Fade(ref Lamp m, float d2)
        {
            if (m.fadeLen2 <= 0f) return 1f;
            float t = Mathf.Clamp01((d2 - m.fadeS2) / m.fadeLen2);
            return 1f - t * t * (3f - 2f * t);                          // AnimationCurve.EaseInOut(0, 1, 1, 0)
        }

        /// <summary>Full live state: Unity-null check, enabled, unculled intensity x multiplier, colour and position.</summary>
        private static void RefreshState(ref Lamp m)
        {
            m.on = false;
            if (!m.alive) return;
            switch (m.kind)
            {
                case KindUnity:
                    if (m.light == null) { m.alive = false; return; }   // destroyed lamp: Unity-null
                    if (!m.light.isActiveAndEnabled && !CulledButOn(ref m, m.light)) return;
                    m.liveI = !ReferenceEquals(m.flick, null) ? FlickerI(ref m) : m.clo != null ? m.baseI * m.clo.IntensityMultiplier : m.light.intensity;
                    m.color = m.light.color;
                    m.pos = m.tr.position;                                    // swinging / moved lamps (round-robin)
                    if (m.type == RtNative.LightSpot) { Vector3 f = m.tr.forward; m.desc.dx = f.x; m.desc.dy = f.y; m.desc.dz = f.z; }
                    break;
                case KindArea:
                case KindTube:
                    if (m.bl == null) { m.alive = false; return; }
                    if (!m.bl.isActiveAndEnabled && !CulledButOn(ref m, m.bl)) return;
                    m.liveI = m.calo != null ? m.baseI * CaloMult(m.calo) : m.bl.m_Intensity;
                    if (m.calo == null && m.liveI <= 0f) return;             // ControlledLampGroup: off by m_Intensity = 0

                    m.color = m.kind == KindArea ? ((AreaLight)m.bl).m_Color : ((TubeLight)m.bl).m_Color;
                    break;
                case KindEmit:
                    if (!EmitLive(ref m)) return;
                    break;
                default:
                    if (m.adv == null) { m.alive = false; return; }
                    if (!m.adv.isActiveAndEnabled && !CulledButOn(ref m, m.adv)) return;
                    m.color = m.adv.Color;                                    // already x flicker (VisualUpdate)
                    m.liveI = 1f;
                    break;
            }
            m.on = m.liveI > 0f && (m.color.r + m.color.g + m.color.b) > 0f;
        }

        // CullingAdvancedLightObject.IntensityMultiplier has no getter: its field (switch / ControlledLampGroup / LampController x k)
        private static AccessTools.FieldRef<CullingAdvancedLightObject, float> _caloMult;
        private static bool _caloMultTried;
        private static float CaloMult(CullingAdvancedLightObject c)
        {
            if (!_caloMultTried)
            {
                _caloMultTried = true;
                try { _caloMult = AccessTools.FieldRefAccess<CullingAdvancedLightObject, float>("_intensityMultiplier"); }
                catch (Exception e) { RtModule.Log("[lamps] CullingAdvancedLightObject._intensityMultiplier not found (area/tube lights use m_Intensity): " + e.Message); }
            }
            return _caloMult != null ? _caloMult(c) : 1f;
        }

        /// <summary>Per-frame state of a selected lamp, cheap: Unity-null (managed check), enabled, multiplier. Colour, position and
        /// spot axis come from the round-robin RefreshState (they change only with flicker scripts / moving lamps).</summary>
        private static void LiveState(ref Lamp m)
        {
            m.on = false;
            if (!m.alive) return;
            switch (m.kind)
            {
                case KindUnity:
                    if (m.light == null) { m.alive = false; return; }
                    if (!m.light.isActiveAndEnabled && !CulledButOn(ref m, m.light)) return;
                    m.liveI = !ReferenceEquals(m.flick, null) ? FlickerI(ref m) : m.clo != null ? m.baseI * m.clo.IntensityMultiplier : m.light.intensity;
                    if (m.moving) { m.pos = m.tr.position; if (m.type == RtNative.LightSpot) { Vector3 f = m.tr.forward; m.desc.dx = f.x; m.desc.dy = f.y; m.desc.dz = f.z; } }   // rotating alarm light
                    break;
                case KindArea:
                case KindTube:
                    if (m.bl == null) { m.alive = false; return; }
                    if (!m.bl.isActiveAndEnabled && !CulledButOn(ref m, m.bl)) return;
                    m.liveI = m.calo != null ? m.baseI * CaloMult(m.calo) : m.bl.m_Intensity;
                    if (m.moving) m.pos = m.tr.position;   // area / tube on a rotating mount: position here, axis at the round-robin refresh
                    break;
                case KindEmit:
                    if (!EmitLive(ref m)) return;
                    break;
                default:
                    if (m.adv == null) { m.alive = false; return; }
                    if (!m.adv.isActiveAndEnabled && !CulledButOn(ref m, m.adv)) return;
                    m.color = m.adv.Color;                                    // its intensity lives in the colour
                    m.liveI = 1f;
                    break;
            }
            m.on = m.liveI > 0f && (m.color.r + m.color.g + m.color.b) > 0f;
        }

        private static float Lum(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;

        private static void Select(Vector3 cam)
        {
            _frame++;
            float now = Time.unscaledTime, dt = Mathf.Clamp(now - _lastTime, 0f, 0.25f);
            _lastTime = now;
            float step = dt / FadeSeconds;
            int K = Mathf.Clamp(RtFrame.I(RtLampsConfig.LampsPerFrame, 32), 1, 128);
            float R = Mathf.Max(RtFrame.F(RtLampsConfig.LampRange, 60f), 1f);

            // round-robin state refresh (lamps switched on re-enter the scoring within n / RefreshPerFrame frames)
            _refreshFrame = Time.frameCount;
            for (int k = 0; k < RefreshPerFrame && _n > 0; k++) { if (_refresh >= _n) _refresh = 0; RefreshState(ref _lamps[_refresh++]); }
            HotRefresh(now);   // lamps a switch / lever touched: every frame until their ramp is over

            // candidates within R: score into a min-heap of size K
            int hn = 0, inRange = 0;
            bool glowRoom = RtGlow.RoomOn;   // bounce of glowing surfaces without a controller follows "Glowing surfaces light the room"
            int c0x = Mathf.FloorToInt((cam.x - R) / Cell), c1x = Mathf.FloorToInt((cam.x + R) / Cell);
            int c0z = Mathf.FloorToInt((cam.z - R) / Cell), c1z = Mathf.FloorToInt((cam.z + R) / Cell);
            for (int cx = c0x; cx <= c1x; cx++)
                for (int cz = c0z; cz <= c1z; cz++)
                {
                    int slot;
                    if (!_cellStart.TryGetValue(GridCell(cx, cz), out slot)) continue;
                    int s = _slotStart[slot], e = s + _cellLen[slot];
                    for (int j = s; j < e; j++)
                    {
                        int i = _cellIdx[j];
                        ref Lamp m = ref _lamps[i];
                        if (!m.alive || !m.on || (m.glowStatic && !glowRoom)) continue;
                        Vector3 dv = m.pos - cam;
                        float d2 = dv.sqrMagnitude, cut = R + m.reach;
                        if (d2 > cut * cut) continue;                          // its sphere does not reach the camera region
                        float f = Fade(ref m, d2);
                        if (f <= 0f) continue;                                 // the game's own distance fade has it dark here
                        inRange++;
                        float sc = Lum(m.color) * m.liveI * m.range * m.range / Mathf.Max(d2, 1f) * f;
                        if (m.lastSel == _frame - 1) sc *= 1.5f;               // hysteresis
                        if (!(sc > 0f)) continue;
                        if (hn < K) { _heapI[hn] = i; _heapS[hn] = sc; SiftUp(hn++); }
                        else if (sc > _heapS[0]) { _heapI[0] = i; _heapS[0] = sc; SiftDown(0, hn); }
                    }
                }

            // the K: live state now, fade in; then the lamps that left, fading out
            _count = 0;
            int enabled = 0; double sumI = 0;
            for (int h = 0; h < hn; h++)
            {
                int i = _heapI[h];
                ref Lamp m = ref _lamps[i];
                LiveState(ref m);
                m.lastSel = _frame;
                if (!m.on) { m.presence = 0f; continue; }                       // switched off / destroyed: gone at once
                m.presence = Mathf.Min(1f, m.presence + step);
                enabled++; sumI += m.liveI;
                Emit(ref m, cam, i);
            }
            int nextN = 0;
            for (int k = 0; k < _subN; k++)
            {
                int i = _sub[k];
                if (i >= _n) continue;
                ref Lamp m = ref _lamps[i];
                if (m.lastSel == _frame) { _subNext[nextN++] = i; continue; }
                m.presence -= step;
                if (m.presence <= 0f || _count >= Cap) { m.presence = 0f; continue; }
                LiveState(ref m);
                if (!m.on) { m.presence = 0f; continue; }
                Emit(ref m, cam, i);
                _subNext[nextN++] = i;
            }
            for (int h = 0; h < hn; h++) { int i = _heapI[h]; if (_lamps[i].presence > 0f && nextN < _subNext.Length && !Contains(_subNext, nextN, i)) _subNext[nextN++] = i; }
            Array.Copy(_subNext, _sub, nextN); _subN = nextN;
            _count = RtDynamicLights.Frame(cam, R, step, _desc, _count);   // registered dynamic lights after the static K (+ hint rows)

            _stFrames++; _stSel += hn; _stInRange += inRange; _stEnabled += enabled; _stMeanI += enabled > 0 ? sumI / enabled : 0;
        }

        private static bool Contains(int[] a, int n, int v) { for (int k = 0; k < n; k++) if (a[k] == v) return true; return false; }

        // ============================================================================================ light shadows (RtDirect)
        /// <summary>Changes whenever the lamp table is rebuilt (lamp indices of an older table are void).</summary>
        internal static int Generation;
        internal const int DirSkipCookie = 0, DirSkipMask = 1, DirSkipIr = 2;

        /// <summary>Light shadows: the Unity point / spot lamps that are switched on, within `reach` of the camera and whose range
        /// sphere touches the view (`planes`, pointing inwards), best `idx.Length` by the cached score lum(C) x I x fade x range² / d²
        /// (unordered min-heap in idx / score). Lamps in view that are left out are counted in skips[DirSkip*]: a user cookie (no
        /// cookie atlas yet), a culling mask without every world layer (`worldMask`), infrared. Managed only: cached state, no Unity
        /// call. With lamp bounce off the round-robin state refresh runs here instead of in Select.</summary>
        internal static int DirectCandidates(Vector3 cam, Plane[] planes, float reach, int worldMask, int[] idx, float[] score, int[] skips)
        {
            if (_g != G.Done || _n == 0 || idx == null || idx.Length == 0) return 0;
            if (!Bounce && _refreshFrame != Time.frameCount)
            {
                _refreshFrame = Time.frameCount;
                for (int k = 0; k < RefreshPerFrame; k++) { if (_refresh >= _n) _refresh = 0; RefreshState(ref _lamps[_refresh++]); }
                HotRefresh(Time.unscaledTime);
            }
            int hn = 0, cap = idx.Length;
            int c0x = Mathf.FloorToInt((cam.x - reach) / Cell), c1x = Mathf.FloorToInt((cam.x + reach) / Cell);
            int c0z = Mathf.FloorToInt((cam.z - reach) / Cell), c1z = Mathf.FloorToInt((cam.z + reach) / Cell);
            for (int cx = c0x; cx <= c1x; cx++)
                for (int cz = c0z; cz <= c1z; cz++)
                {
                    int slot;
                    if (!_cellStart.TryGetValue(GridCell(cx, cz), out slot)) continue;
                    int s = _slotStart[slot], e = s + _cellLen[slot];
                    for (int j = s; j < e; j++)
                    {
                        int i = _cellIdx[j];
                        ref Lamp m = ref _lamps[i];
                        if (m.kind != KindUnity || !m.alive || !m.on) continue;
                        Vector3 dv = m.pos - cam;
                        float d2 = dv.sqrMagnitude, r = m.uRange;
                        if (!(r > 0f) || d2 > reach * reach) continue;
                        float f = Fade(ref m, d2);
                        if (f <= 0f) continue;                                  // the game's own distance fade has it dark here
                        if (!RtDirect.SphereInFrustum(planes, m.pos, r)) continue;
                        if (m.hasCookie) { skips[DirSkipCookie]++; continue; }
                        if (!RtDirect.WorldMaskOk(m.cullMask, worldMask)) { skips[DirSkipMask]++; continue; }
                        if (RtDirect.IsIr(m.color)) { skips[DirSkipIr]++; continue; }
                        float sc = Lum(m.color) * m.liveI * f * r * r / Mathf.Max(d2, 1f);
                        if (!(sc > 0f)) continue;
                        RtDirect.HeapAdd(idx, score, ref hn, cap, i, sc);
                    }
                }
            return hn;
        }

        /// <summary>Lamp index of a Unity light in the lamp table (its stable id is RtDirect.LampId of it), or -1.</summary>
        internal static int LampIndexOfLight(Light l)
        {
            int i;
            if (l == null || !_byId.TryGetValue(l.GetInstanceID(), out i) || i < 0 || i >= _n || _lamps[i].kind != KindUnity) return -1;
            return i;
        }

        /// <summary>The Light of lamp i for the light shadows (null = not a live Unity lamp) with its cached geometry.</summary>
        internal static Light DirectLamp(int i, out Vector3 pos, out Vector3 forward, out float range, out float cosOuter, out uint rightOct, out bool spot, out bool moving)
        {
            pos = forward = Vector3.zero; range = 0f; cosOuter = -1f; rightOct = 0u; spot = false; moving = false;
            if (i < 0 || i >= _n) return null;
            ref Lamp m = ref _lamps[i];
            if (m.kind != KindUnity || !m.alive) return null;
            pos = m.pos; forward = new Vector3(m.desc.dx, m.desc.dy, m.desc.dz); range = m.uRange; cosOuter = m.desc.cosOuter;
            rightOct = m.rightOct; spot = m.type == RtNative.LightSpot; moving = m.moving;
            return m.light;
        }

        // ============================================================================================ glowing surfaces (RtGlow)
        private static int _refreshFrame = -1, _glowN;

        /// <summary>The lamp table is complete and holds glow-row candidates (emitter rects).</summary>
        internal static bool GlowReady => _g == G.Done && _glowN > 0;

        /// <summary>Glow rows: the emitter rects that are on, within `reach` and whose cut-off sphere touches the view, best `idx.Length`
        /// by flux / d^2 (unordered min-heap). Managed only: cached state; the round-robin refresh runs here when nothing else ran it
        /// this frame.</summary>
        internal static int GlowCandidates(Vector3 cam, float reach, Plane[] planes, int[] idx, float[] score, int cap)
        {
            if (!GlowReady || idx == null || cap <= 0) return 0;
            if (!Bounce && _refreshFrame != Time.frameCount)
            {
                _refreshFrame = Time.frameCount;
                for (int k = 0; k < RefreshPerFrame; k++) { if (_refresh >= _n) _refresh = 0; RefreshState(ref _lamps[_refresh++]); }
                HotRefresh(Time.unscaledTime);
            }
            int hn = 0; cap = Mathf.Min(cap, idx.Length);
            int c0x = Mathf.FloorToInt((cam.x - reach) / Cell), c1x = Mathf.FloorToInt((cam.x + reach) / Cell);
            int c0z = Mathf.FloorToInt((cam.z - reach) / Cell), c1z = Mathf.FloorToInt((cam.z + reach) / Cell);
            for (int cx = c0x; cx <= c1x; cx++)
                for (int cz = c0z; cz <= c1z; cz++)
                {
                    int slot;
                    if (!_cellStart.TryGetValue(GridCell(cx, cz), out slot)) continue;
                    int s = _slotStart[slot], e = s + _cellLen[slot];
                    for (int j = s; j < e; j++)
                    {
                        int i = _cellIdx[j];
                        ref Lamp m = ref _lamps[i];
                        if (m.kind != KindEmit || !m.glowOk || !m.alive || !m.on) continue;
                        float d2 = (m.pos - cam).sqrMagnitude;
                        if (d2 > reach * reach || !RtDirect.SphereInFrustum(planes, m.pos, m.glowR)) continue;
                        float live = m.liveI * (m.glowFl >= 0 ? RtGlow.FlickerK(m.glowFl) : 1f);
                        float sc = RtGlow.Score(m.glowLin, 4f * m.desc.sizeA * m.desc.sizeB, live, d2);
                        if (!(sc > 0f)) continue;
                        RtDirect.HeapAdd(idx, score, ref hn, cap, i, sc);
                    }
                }
            return hn;
        }

        /// <summary>Emitter rect i as a glow row: the glowing face's centre and normal, tangent, half extents, linear radiance x its
        /// live state (switch; flicker is applied by RtGlow), cut-off R; gammaLum = its predicted displayed luminance (0 for a rect
        /// whose glowing side is not known), p0 shader, live flicker entry (-1 none). False = not a live emitter.</summary>
        internal static bool GlowRect(int i, out Vector3 pos, out Vector3 dir, out uint tanOct, out float ha, out float hb, out Color lin, out float range,
                                      out float gammaLum, out bool p0, out int flicker)
        {
            pos = dir = Vector3.zero; tanOct = 0u; ha = hb = range = gammaLum = 0f; lin = Color.black; p0 = false; flicker = -1;
            if (i < 0 || i >= _n) return false;
            ref Lamp m = ref _lamps[i];
            if (m.kind != KindEmit || !m.glowOk || !m.alive || !m.on) return false;
            dir = new Vector3(m.desc.dx, m.desc.dy, m.desc.dz);
            pos = m.pos - dir * 0.01f;   // the bounce row sits 1 cm in front of the face
            tanOct = m.desc.tangentOct; ha = m.desc.sizeA; hb = m.desc.sizeB;
            lin = m.glowLin * Mathf.Max(m.liveI, 0f);
            range = m.glowR; gammaLum = m.glowGamma; p0 = m.glowP0; flicker = m.glowFl;
            return true;
        }

        /// <summary>The live scale of emitter rect i (switch x flicker), 0 when off.</summary>
        internal static float GlowLive(int i)
        {
            if (i < 0 || i >= _n || _lamps[i].kind != KindEmit || !_lamps[i].on) return 0f;
            return _lamps[i].liveI * (_lamps[i].glowFl >= 0 ? RtGlow.FlickerK(_lamps[i].glowFl) : 1f);
        }

        // The positions of the gathered Unity / area / tube lights: built once after the light stages, dropped at
        // G.Grid / EndRaid. PosCoveredFn is the interface RtGlow.GatherOne calls.
        private static readonly Func<Vector3, Vector3, bool> PosCoveredFn = PosCovered;
        private static RtPointIndex _lampSpots;

        private static void BuildLightCells()
        {
            var spots = new List<Vector3>(_build.Count);
            for (int i = 0; i < _build.Count; i++)
                if (_build[i].kind == KindUnity || _build[i].kind == KindArea || _build[i].kind == KindTube) spots.Add(_build[i].pos);
            _lampSpots = RtPointIndex.Build(spots);
        }

        /// <summary>Does a gathered Light / AreaLight / TubeLight lie inside the (already grown) world box [min, max]?</summary>
        private static bool PosCovered(Vector3 min, Vector3 max) => _lampSpots != null && _lampSpots.AnyInBox(min, max);

        /// <summary>World box (min, max) of an oriented box (centre, half-axis vectors).</summary>
        private static void BoxMinMax(Vector3 c, Vector3 a0, Vector3 a1, Vector3 a2, out Vector3 min, out Vector3 max)
        {
            Vector3 w = new Vector3(Mathf.Abs(a0.x) + Mathf.Abs(a1.x) + Mathf.Abs(a2.x), Mathf.Abs(a0.y) + Mathf.Abs(a1.y) + Mathf.Abs(a2.y), Mathf.Abs(a0.z) + Mathf.Abs(a1.z) + Mathf.Abs(a2.z));
            min = c - w; max = c + w;
        }

        /// <summary>Rect rows of one emitter: the glowing face (side known) or a front and a back rect at RtGlow.BackWeight.</summary>
        private static void AddEmitRects(Renderer r, int sub, bool vis, float visMax, float emitRef, int cid, Color gamma, Color lin, Vector3 c, Vector3 t, Vector3 n,
                                         float ha, float hb, float hd, int side, float R, bool glowOk, bool glowStatic, bool p0, int flicker)
        {
            int sides = side == 0 ? 2 : 1;
            for (int k = 0; k < sides; k++)
            {
                Vector3 dir = k == 0 ? n : -n;
                float wgt = k == 0 ? 1f : RtGlow.BackWeight;
                Lamp m = new Lamp { kind = KindEmit, type = RtNative.LightRect, rend = r, tr = r.transform, matIdx = sub, emitVis = vis, visMax = Mathf.Max(visMax, 1e-4f),
                                    emitRef = Mathf.Max(emitRef, 1e-6f), emColorId = cid, baseI = 1f, alive = true,
                                    glowOk = glowOk && RtGlow.Native, glowStatic = glowStatic, glowP0 = p0, glowFl = flicker, glowLin = lin * wgt,
                                    glowGamma = side != 0 ? RtGlow.Lum(gamma) : 0f, glowR = R };
                m.color = lin * (wgt / AreaAmp);
                m.pos = c + dir * (hd + 0.01f);
                m.desc.dx = dir.x; m.desc.dy = dir.y; m.desc.dz = dir.z;
                m.desc.tangentOct = RtPackOct(t);
                m.desc.sizeA = ha; m.desc.sizeB = hb;
                m.desc.boxX = ha + R; m.desc.boxY = hb + R; m.desc.range = 2f * R; m.desc.hardness = 1f;
                m.desc.cosOuter = -1f; m.desc.cosInner = -1f;
                m.desc.typeFlags = RtNative.LightRect | RtNative.LightfShadow | LightfLinear;
                m.range = m.desc.range;
                m.reach = Mathf.Sqrt(m.desc.range * m.desc.range + m.desc.boxX * m.desc.boxX + m.desc.boxY * m.desc.boxY);
                _build.Add(m);
                _cEmitRows++;
                if (m.glowOk) _glowN++;
            }
        }

        // ============================================================================================ area-light shadows
        private static int[] _areaIdx = new int[0];
        /// <summary>AreaLights left out at the gather (not in the table): m_Ambient (incl. ambient + negative), m_Negative.</summary>
        internal static int AreaSkippedAmbient, AreaSkippedNegative;
        /// <summary>The lamp table is complete for this raid (RtAreaShadows builds its own panel table from it once).</summary>
        /// The table is complete, and AreaDelayFrames frames have passed since: the consumers that start at once (area-light
        /// shadows, vehicle and fire lights) do not share the frame the indoor factor and game match start in.
        internal static bool AreaReady => _g == G.Done && Time.frameCount >= _doneFrame + AreaDelayFrames;
        internal const int AreaDelayFrames = 2;
        private static int _doneFrame;
        /// <summary>Number of AreaLight rows in the lamp table.</summary>
        internal static int AreaCount => _g == G.Done ? _areaIdx.Length : 0;
        /// <summary>The k-th AreaLight of the lamp table (null if destroyed) and its lamp index (stable id = index + 1).</summary>
        internal static AreaLight AreaLamp(int k, out int lampIndex)
        {
            lampIndex = -1;
            if (k < 0 || k >= _areaIdx.Length) return null;
            int i = _areaIdx[k];
            if (i >= _n) return null;
            lampIndex = i;
            return _lamps[i].bl as AreaLight;
        }

        /// <summary>Row of lamp <paramref name="index"/>; cookie = index + 1, the light's stable id across frames (native light grid).</summary>
        private static void Emit(ref Lamp m, Vector3 cam, int index)
        {
            if (_count >= Cap) return;
            float d2 = (m.pos - cam).sqrMagnitude;
            float scale = m.kind == KindArea ? RtFrame.F(RtLampsConfig.AreaScale, 1f)
                        : m.kind == KindTube ? RtFrame.F(RtLampsConfig.TubeScale, 1f)
                        : m.kind == KindAdv ? RtFrame.F(RtLampsConfig.CustomScale, 1f)
                        : m.kind == KindEmit ? RtFrame.F(RtLampsConfig.EmissiveScale, 1f) : 1f;
            if (m.cookieK > 0f) scale *= m.cookieK;                            // spot cookie flux factor
            float k = m.liveI * Fade(ref m, d2) * m.presence * scale;          // gamma-space C x I x fade x type scale (no .linear: the kernel linearises)
            RtLightDesc d = m.desc;
            d.px = m.pos.x; d.py = m.pos.y; d.pz = m.pos.z;
            d.r = m.color.r * k; d.g = m.color.g * k; d.b = m.color.b * k;
            d.cookie = (uint)(index + 1) & 0x7FFFFFFFu;
            _desc[_count++] = d;
        }

        private static void SiftUp(int i)
        {
            while (i > 0)
            {
                int p = (i - 1) >> 1;
                if (_heapS[p] <= _heapS[i]) break;
                Swap(i, p); i = p;
            }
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

        // ============================================================================================ cookies + emissive fixtures
        private static EFT.Interactive.LampController[] _glc; private static ControlledLampGroup[] _gcg;
        private static readonly HashSet<int> _gathered = new HashSet<int>();          // instance ids of gathered Lights / BaseLights / AdvancedLights / CullingLightObjects
        private static readonly List<Texture> _texQ = new List<Texture>();             // unique textures to read back (cookies, emission maps)
        private static readonly Dictionary<int, float[]> _texData = new Dictionary<int, float[]>();   // id -> 64x64 alpha (cookie) / null = failed
        private static readonly Dictionary<int, Color> _texMean = new Dictionary<int, Color>();
        private static readonly Dictionary<int, float> _texLit = new Dictionary<int, float>();   // lit fraction of an emission map (atlas rule)
        private struct W3Item { public int buildIdx; public Texture tex; public Renderer rend; public int mat; public bool vis; public float visMax; public Color ec; public bool lightOff;
                                public int cid; public float pk; public bool p0; }
        private static readonly List<W3Item> _w3Work = new List<W3Item>();
        private static readonly Dictionary<int, int> _emitById = new Dictionary<int, int>();
        private static readonly HashSet<long> _emitSeen = new HashSet<long>();
        private static readonly List<float> _dupRatio = new List<float>();
        private static int _cCookie, _cCookieTex, _cCookiePoint, _cCookieFail, _cEmitFix, _cEmitRows, _cEmitLightOff, _cEmitCovered, _cEmitDim, _cEmitLc, _cEmitCg, _cEmitBig;
        private static int _cEmitCoveredPos, _cEmitAtlas;
        private static double _cookieSum; private static double _texMs;
        private static Texture2D _readTex;
        private static MaterialPropertyBlock _mpb;
        private const int TexN = 64;
        private static int IdEmColor, IdEmVis, IdEmMap;   // set in W3Reset, not in the type initializer: they are Unity calls and the offline tests load this type

        private static void W3Reset()
        {
            _gathered.Clear(); _texQ.Clear(); _texData.Clear(); _texMean.Clear(); _w3Work.Clear(); _emitSeen.Clear(); _dupRatio.Clear();
            _cCookie = _cCookieTex = _cCookiePoint = _cCookieFail = _cEmitFix = _cEmitRows = _cEmitLightOff = _cEmitCovered = _cEmitDim = _cEmitLc = _cEmitCg = _cEmitBig = 0;
            _cEmitCoveredPos = _cEmitAtlas = 0; _texLit.Clear();
            _cookieSum = 0; _texMs = 0;
            IdEmColor = Shader.PropertyToID("_EmissionColor"); IdEmVis = Shader.PropertyToID("_EmissionVisibility"); IdEmMap = Shader.PropertyToID("_EmissionMap");
        }

        private static void QueueTex(Texture t)
        {
            int id = t.GetInstanceID();
            if (_texData.ContainsKey(id)) return;
            _texData[id] = null; _texQ.Add(t);
        }

        /// <summary>A gathered spot with a user cookie: queue the texture, remember the lamp. Point cookies (cubemaps): counted only.</summary>
        private static void W3Cookie(Light l, int buildIdx)
        {
            Texture ck = l.cookie;
            if (ck == null) return;
            if (l.type != LightType.Spot || !(ck is Texture2D)) { _cCookiePoint++; return; }
            _cCookie++;
            QueueTex(ck);
            _w3Work.Add(new W3Item { buildIdx = buildIdx, tex = ck });
        }

        /// <summary>64x64 Blit + ReadPixels of a texture (once per texture per raid): alpha grid (cookies) and the mean colour.
        /// A GPU sync per call (22-41 ms a frame at raid start in 1.3): only where AsyncGPUReadback is not supported.</summary>
        private static void W3ReadTex(Texture t)
        {
            if (t == null) return;
            long t0 = Stopwatch.GetTimestamp();
            RenderTexture rt = null, prev = RenderTexture.active;
            try
            {
                rt = RenderTexture.GetTemporary(TexN, TexN, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                Graphics.Blit(t, rt);
                if (_readTex == null) _readTex = new Texture2D(TexN, TexN, TextureFormat.RGBA32, false, true);
                RenderTexture.active = rt;
                _readTex.ReadPixels(new Rect(0, 0, TexN, TexN), 0, 0, false);
                Color32[] px = _readTex.GetPixels32();
                TexStats(px, out float[] a, out float lit, out Color mean);
                StoreTex(t.GetInstanceID(), a, lit, mean);
            }
            catch (Exception e) { _cCookieFail++; if (_cCookieFail == 1) RtModule.Log("[lamps] cookie texture readback failed (" + t.name + "): " + e.Message); }
            finally { RenderTexture.active = prev; if (rt != null) RenderTexture.ReleaseTemporary(rt); }
            _texMs += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        }

        // ---- 1.4: the same read without a GPU sync. Blit into a temporary 64x64 target and AsyncGPUReadback it; the callback
        // (main thread, a few frames later) does the same arithmetic as the synchronous read. A readback that finds the raid over or
        // the gather restarted (generation changed) only frees its target.
        private const float TexWaitSeconds = 5f;
        private static bool _texAsync, _texIssued;
        private static int _texPending, _texGen, _texWaitFrames;
        private static float _texIssueAt;

        private static void W3RequestTex(Texture t)
        {
            if (t == null) return;
            long t0 = Stopwatch.GetTimestamp();
            RenderTexture rt = null;
            try
            {
                rt = RenderTexture.GetTemporary(TexN, TexN, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                Graphics.Blit(t, rt);
                int id = t.GetInstanceID(), gen = _texGen;
                string name = t.name;
                RenderTexture target = rt;
                _texPending++;
                rt = null;   // from here the callback releases it
                AsyncGPUReadback.Request(target, 0, TextureFormat.RGBA32, req =>
                {
                    try
                    {
                        if (gen != _texGen) return;   // the gather is over or restarted: ignored
                        _texPending--;
                        if (req.hasError) { _cCookieFail++; if (_cCookieFail == 1) RtModule.Log("[lamps] cookie texture readback failed (" + name + "): GPU readback error"); return; }
                        var px = req.GetData<Color32>();
                        if (px.Length < TexN * TexN) { _cCookieFail++; return; }
                        var c = new Color32[TexN * TexN];
                        for (int i = 0; i < c.Length; i++) c[i] = px[i];
                        TexStats(c, out float[] a, out float lit, out Color mean);
                        StoreTex(id, a, lit, mean);
                    }
                    catch (Exception e) { _cCookieFail++; if (_cCookieFail == 1) RtModule.Log("[lamps] cookie texture readback failed (" + name + "): " + e.Message); }
                    finally { RenderTexture.ReleaseTemporary(target); }
                });
            }
            catch (Exception e)
            {
                _cCookieFail++; if (_cCookieFail == 1) RtModule.Log("[lamps] cookie texture readback failed (" + t.name + "): " + e.Message);
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
            }
            _texMs += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        }

        /// <summary>Alpha grid, lit fraction and mean colour of a 64x64 RGBA32 read (the synchronous and the async read share it).
        /// Pure.</summary>
        internal static void TexStats(Color32[] px, out float[] a, out float lit, out Color mean)
        {
            a = new float[TexN * TexN];
            var rgb = new float[3 * TexN * TexN];
            double r = 0, g = 0, b = 0, al = 0;
            for (int i = 0; i < a.Length; i++)
            {
                a[i] = px[i].a / 255f; r += px[i].r; g += px[i].g; b += px[i].b; al += px[i].a;
                rgb[3 * i] = px[i].r / 255f; rgb[3 * i + 1] = px[i].g / 255f; rgb[3 * i + 2] = px[i].b / 255f;
            }
            float n = 255f * a.Length;
            RtGlow.CellStats(rgb, a.Length, out _, out lit);
            mean = new Color((float)(r / n), (float)(g / n), (float)(b / n), (float)(al / n));
        }

        private static void StoreTex(int id, float[] a, float lit, Color mean)
        {
            _texLit[id] = lit;
            _texData[id] = a;
            _texMean[id] = mean;
            _cCookieTex++;
        }


        /// <summary>Flux-matching factor of a cookie for one spot: sum(alpha x dOmega) / sum(smoothstep(cosOuter, cosInner) x dOmega)
        /// over the cone's disc (uv radius 0.5 = the cone edge; dOmega ~ cos^3 per uv area).</summary>
        internal static float CookieFactor(float[] a, int n, float spotAngle, float cosO, float cosI)
        {
            if (a == null) return 1f;
            float tanH = Mathf.Tan(0.5f * Mathf.Clamp(spotAngle, 1f, 179f) * Mathf.Deg2Rad);
            double sa = 0, ss = 0;
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float u = (x + 0.5f) / n - 0.5f, v = (y + 0.5f) / n - 0.5f, r = 2f * Mathf.Sqrt(u * u + v * v);
                    if (r > 1f) continue;
                    float t = r * tanH, c = 1f / Mathf.Sqrt(1f + t * t), w = c * c * c;
                    float e = Mathf.Clamp01((c - cosO) / Mathf.Max(Mathf.Max(cosI, cosO + 1e-4f) - cosO, 1e-6f));
                    sa += a[y * n + x] * w; ss += e * e * (3f - 2f * e) * w;
                }
            return ss > 1e-9 ? Mathf.Clamp((float)(sa / ss), 0f, 4f) : 1f;
        }

        /// <summary>Emissive fixtures: LampController emission and ControlledLampGroup mesh renderers. A fixture whose controller /
        /// group owns a gathered light is "covered" (skipped, ratio logged); otherwise its renderers become emitter rows.</summary>
        private static void W3EmitLc(EFT.Interactive.LampController lc)
        {
                {
                    if (lc == null || !lc.gameObject.scene.IsValid() || lc._materialsWithEmission == null || lc._materialsWithEmission.Length == 0) return;
                    int owned = 0; bool covered = Covered(lc, ref owned);
                    foreach (var me in lc._materialsWithEmission)
                    {
                        if (me == null || me.Renderer == null) continue;
                        Material mat = SafeMat(me.Renderer, me.MaterialId);
                        int cid = RtGlow.EmissionColorId(mat);   // _EmissiveColor for the game's p0 shaders, _EmissionColor for Standard
                        if (mat == null || cid < 0) continue;
                        float vm = me._maxEmissionVisibility >= 0f ? me._maxEmissionVisibility : (mat.HasProperty(IdEmVis) ? mat.GetFloat(IdEmVis) : 1f);
                        AddEmitter(me.Renderer, me.MaterialId, mat, cid, true, vm, covered, owned > 0 && !covered, lc, null, ref _cEmitLc);
                    }
                }
        }
        private static void W3EmitCg(ControlledLampGroup cg)
        {
                {
                    if (cg == null || !cg.gameObject.scene.IsValid() || cg._meshRenderers == null) return;
                    bool grp = AnyGathered(cg._lights) || AnyGathered(cg._baseLights);
                    foreach (MeshRenderer mr in cg._meshRenderers)
                    {
                        if (mr == null) continue;
                        EFT.Interactive.LampController plc = mr.GetComponentInParent<EFT.Interactive.LampController>(true);
                        int owned = 0; bool covered = grp || (plc != null && Covered(plc, ref owned));
                        Material[] ms = mr.sharedMaterials;
                        for (int i = 0; i < ms.Length; i++)
                        {
                            Material mat = ms[i];
                            int cid = RtGlow.EmissionColorId(mat);
                            if (mat == null || cid < 0) continue;
                            bool vis = mat.HasProperty(IdEmVis);
                            AddEmitter(mr, i, mat, cid, vis, vis ? mat.GetFloat(IdEmVis) : 1f, covered, false, plc, cg, ref _cEmitCg);
                        }
                    }
                }
        }

        private static Material SafeMat(Renderer r, int i) { Material[] ms = r.sharedMaterials; return i >= 0 && i < ms.Length ? ms[i] : null; }
        private static bool AnyGathered<T>(T[] a) where T : UnityEngine.Object
        {
            if (a == null) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != null && _gathered.Contains(a[i].GetInstanceID())) return true;
            return false;
        }
        private static bool Covered(EFT.Interactive.LampController lc, ref int owned)
        {
            owned = (lc.Lights != null ? lc.Lights.Length : 0) + (lc.AreaAndTubeLights != null ? lc.AreaAndTubeLights.Length : 0) + (lc.CustomLights != null ? lc.CustomLights.Length : 0);
            return AnyGathered(lc.Lights) || AnyGathered(lc.AreaAndTubeLights) || AnyGathered(lc.CustomLights);
        }

        private static void AddEmitter(Renderer r, int mat, Material m, int cid, bool vis, float visMax, bool covered, bool lightOff, EFT.Interactive.LampController lc, ControlledLampGroup cg, ref int counter)
        {
            if (!_emitSeen.Add(((long)r.GetInstanceID() << 8) ^ (uint)mat)) return;
            if (!r.gameObject.scene.IsValid() || Excluded(r.gameObject)) return;
            Color ec = m.GetColor(cid);
            float pk = RtGlow.PowerK(m, out bool p0);   // _EmissionPower x the calibration for the p0 shaders, 1 for Standard
            if (m.HasProperty(IdEmMap)) { Texture t = m.GetTexture(IdEmMap); if (t is Texture2D) QueueTex(t); }
            if (!covered)
            {   // the position rule: a gathered light inside the fixture's bounds grown by max(0.5 m, half its largest size)
                RtGlow.BoxOf(r, mat, out Vector3 bc, out Vector3 a0, out Vector3 a1, out Vector3 a2, out _);
                BoxMinMax(bc, a0, a1, a2, out Vector3 mn, out Vector3 mx);
                float g = RtGlow.Grow(Mathf.Max(mx.x - mn.x, Mathf.Max(mx.y - mn.y, mx.z - mn.z)));
                if (PosCovered(mn - new Vector3(g, g, g), mx + new Vector3(g, g, g))) { covered = true; _cEmitCoveredPos++; lc = null; }
            }
            if (covered)
            {
                _cEmitCovered++;
                RtGlow.NoteDrivenCovered(r);
                // for the double-count log: E of this emitter at 1 m on axis vs the controller's strongest gathered light at 1 m (both linear)
                if (lc != null) { float el = LightE1m(lc); if (el > 0f) _w3Work.Add(new W3Item { buildIdx = -2, rend = r, mat = mat, vis = vis, visMax = el, ec = ec * (vis ? visMax : 1f), tex = m.HasProperty(IdEmMap) ? m.GetTexture(IdEmMap) : null, cid = cid, pk = pk, p0 = p0 }); }
                return;
            }
            if (!MaySwitchOn(r.gameObject)) { _cDead++; return; }
            counter++;
            if (lightOff) _cEmitLightOff++;
            _w3Work.Add(new W3Item { buildIdx = -1, rend = r, mat = mat, vis = vis, visMax = Mathf.Max(visMax, 1e-4f), ec = ec, lightOff = lightOff, tex = m.HasProperty(IdEmMap) ? m.GetTexture(IdEmMap) : null,
                                     cid = cid, pk = pk, p0 = p0 });
        }

        private static float G2L(float g) => Mathf.GammaToLinearSpace(Mathf.Max(g, 0f));
        private static float LightE1m(EFT.Interactive.LampController lc)
        {
            float best = 0f;
            if (lc.Lights != null)
                foreach (Light l in lc.Lights)
                {
                    if (l == null || !_gathered.Contains(l.GetInstanceID())) continue;
                    float x = 1f / Mathf.Max(l.range * l.range, 1e-4f), a = x >= 1f ? 0f : Mathf.Clamp01((1f - x) / 0.36f) / (1f + 25f * x);
                    CullingLightObject clo = l.GetComponent<CullingLightObject>();
                    float I = clo != null && clo._useLightIntensityFromEditor ? clo._maxLightIntensity : l.intensity;
                    best = Mathf.Max(best, G2L(Lum(l.color) * I * a));
                }
            if (lc.AreaAndTubeLights != null)
                foreach (BaseLight b in lc.AreaAndTubeLights)
                {
                    if (b == null || !_gathered.Contains(b.GetInstanceID())) continue;
                    AreaLight al = b as AreaLight; Color c = al != null ? al.m_Color : ((TubeLight)b).m_Color;
                    float A = al != null ? al.length * al.size * al.size : 0.1f, ff = A / (Mathf.PI + A);
                    best = Mathf.Max(best, G2L(Lum(c) * b.m_Intensity * AreaAmp * ff));
                }
            return best;
        }

        private static void W3Finish(W3Item it)
        {
            if (it.buildIdx >= 0)
            {   // cookie
                float[] a; _texData.TryGetValue(it.tex.GetInstanceID(), out a);
                Lamp m = _build[it.buildIdx];
                float k = a != null ? CookieFactor(a, TexN, m.light != null ? m.light.spotAngle : 90f, m.desc.cosOuter, m.desc.cosInner) : 1f;
                m.cookieK = Mathf.Max(k, 1e-3f); _build[it.buildIdx] = m;
                _cookieSum += k;
                return;
            }
            Renderer r = it.rend;
            if (r == null) return;
            Color mean = Color.white; float lit = 1f;
            if (it.tex != null && _texMean.TryGetValue(it.tex.GetInstanceID(), out Color mm)) mean = mm;
            if (it.tex != null && _texLit.TryGetValue(it.tex.GetInstanceID(), out float lf)) lit = lf;
            Color ce = new Color(it.ec.r * mean.r, it.ec.g * mean.g, it.ec.b * mean.b) * (it.pk * (it.buildIdx == -1 && it.vis ? it.visMax : 1f));
            Color lin = new Color(G2L(ce.r), G2L(ce.g), G2L(ce.b));
            RtGlow.BoxOf(r, it.mat, out Vector3 bc, out Vector3 a0, out Vector3 a1, out Vector3 a2, out Vector3 hint);
            RtGlow.Shape(bc, a0, a1, a2, hint, it.buildIdx == -1, out Vector3 tan, out Vector3 nrm, out float ea, out float eb, out float en, out int side);
            float A = 4f * ea * eb;
            if (it.buildIdx == -2)
            {   // covered: ratio emitter / light at 1 m on axis
                float ffc = A / (Mathf.PI + A);
                _dupRatio.Add(ffc * Lum(lin) / Mathf.Max(it.visMax, 1e-6f));
                return;
            }
            if (Lum(ce) < 0.02f || Lum(lin) <= 0f) { _cEmitDim++; return; }
            if (lit < RtGlow.AtlasLit) { _cEmitAtlas++; return; }   // an atlas map (palette, posters): a whole prop would glow
            if (ea > 0.5f * RtGlow.FacadeSize) { _cEmitBig++; return; }   // facades / whole buildings with emissive windows: not a fixture, a rect would flood the street
            float R = RtGlow.CutOff(A, Lum(lin));
            _cEmitFix++;
            AddEmitRects(r, it.mat, it.vis, it.visMax, Lum(it.ec), it.cid, ce, lin, bc, tan, nrm, ea, eb, en, side, R, true, false, it.p0, -1);
        }

        private static void W3Done() { }

        /// <summary>Live emitter state: the renderer must be on; then k = the MaterialPropertyBlock's _EmissionVisibility / max (per material
        /// index first, then the whole renderer: MaterialEmission writes the whole renderer, ControlledLampGroup per index), or
        /// lum(_EmissionColor) / lum(base).</summary>
        private static bool EmitLive(ref Lamp m)
        {
            Renderer r = m.rend;
            if (r == null) { m.alive = false; return false; }
            if ((!r.enabled || !r.gameObject.activeInHierarchy) && !RendererCulledButOn(r)) return false;
            if (_mpb == null) _mpb = new MaterialPropertyBlock();
            float k = 1f;
            int id = m.emitVis ? IdEmVis : m.emColorId;
            bool got = id == -1;   // no colour property: the material's own value
            for (int pass = 0; pass < 2 && !got; pass++)
            {
                if (pass == 0) r.GetPropertyBlock(_mpb, m.matIdx); else r.GetPropertyBlock(_mpb);
                if (m.emitVis) { if (_mpb.HasFloat(id)) { k = _mpb.GetFloat(id) / m.visMax; got = true; } }
                else if (_mpb.HasColor(id)) { k = Lum(_mpb.GetColor(id)) / m.emitRef; got = true; }
            }
            m.liveI = Mathf.Max(k, 0f);
            return true;
        }

        /// An emitter's renderer is not drawn now: is that only the game's culling (baked occlusion or a culling list disabling it, a
        /// culling list switching an object above it off)? Then its emission state still decides (RealSwitchState).
        private static bool RendererCulledButOn(Renderer r)
        {
            if (!RealSwitchState) return false;
            int id = r.GetInstanceID();
            if (!r.enabled && !_occlusionSwitched.Contains(id) && !_partOffByList.Contains(id)) return false;
            return !RtSceneFilter.SwitchedOffOnPath(r.transform, _cullListObjects, false);
        }

        private static void HotRenderers(MeshRenderer[] rs, float until)
        {
            if (rs == null) return;
            for (int k = 0; k < rs.Length; k++) if (rs[k] != null) HotRenderer(rs[k], until);
        }
        private static void HotRenderer(Renderer r, float until)
        {
            RtGlow.Hot(r, until);   // the renderer's emission-table rows (glow in reflections) follow the switch too
            int i;
            if (!_emitById.TryGetValue(r.GetInstanceID(), out i)) return;
            for (int j = i; j < _n && _lamps[j].kind == KindEmit && ReferenceEquals(_lamps[j].rend, r); j++)
            {
                int h = 0;
                while (h < _hotN && _hot[h] != j) h++;
                if (h == _hotN) { if (_hotN >= HotMax) return; _hotN++; }
                _hot[h] = j; _hotUntil[h] = until;
                RefreshState(ref _lamps[j]);
            }
        }

        private static void W3Log()
        {
            RtModule.Log("[lamps] cookies: " + _cCookie + " spots with a user cookie (" + _cCookieTex + " textures read, " + _cCookieFail + " failed, "
                         + _texMs.ToString("0.0") + " ms main thread" + (_texAsync ? ", asynchronous readback, " + _texWaitFrames + " frames waited" : ", synchronous readback (a GPU sync each)") + "), mean flux factor " + (_cCookie > 0 ? (_cookieSum / _cCookie).ToString("0.00") : "-") + "; "
                         + _cCookiePoint + " point/cube cookies not modelled");
            RtModule.Log("[lamps] emissive: " + _cEmitFix + " emissive-only fixtures -> " + _cEmitRows + " rows (" + _cEmitLc + " LampController, " + _cEmitCg
                         + " ControlledLampGroup renderers; " + _cEmitLightOff + " with an own Light that is never on), " + _cEmitDim + " too dim, " + _cEmitBig + " larger than 6 m, "
                         + _cEmitCovered + " skipped: fixture has a gathered Light (" + _cEmitCoveredPos + " found by position), " + _cEmitAtlas + " atlas maps (scale "
                         + RtFrame.F(RtLampsConfig.EmissiveScale, 1f).ToString("0.00") + "; colour " + "_EmissiveColor x power x " + RtGlow.KCal.ToString("0.00") + " for p0 shaders)");
            if (_dupRatio.Count > 0)
            {
                _dupRatio.Sort();
                int n = _dupRatio.Count, over = 0; for (int i = 0; i < n; i++) if (_dupRatio[i] > 0.1f) over++;
                RtModule.Log("[lamps] double count if kept: emitter / own Light at 1 m (linear E) p50 " + _dupRatio[n / 2].ToString("0.000") + " p90 "
                             + _dupRatio[Mathf.Min(n - 1, n * 9 / 10)].ToString("0.000") + " max " + _dupRatio[n - 1].ToString("0.000") + " over " + n
                             + " covered emitters, " + over + " above 0.10");
            }
        }

        // ============================================================================================ logs
        private static void StatsTick()
        {
            float now = Time.unscaledTime;
            if (_nextStats == 0f) _nextStats = now + 10f;
            if (now < _nextStats || _stFrames == 0) return;
            _nextStats = now + 10f;
            double ms = _stTicks * 1000.0 / Stopwatch.Frequency / _stFrames;
            RtModule.Log("[lamps] " + (_stSel / (float)_stFrames).ToString("0.0") + " selected (K " + RtFrame.I(RtLampsConfig.LampsPerFrame, 32)
                         + ") of " + (_stInRange / (float)_stFrames).ToString("0.0") + " in range, " + (_stEnabled / (float)_stFrames).ToString("0.0")
                         + " enabled, submitted " + _count + ", mean intensity " + (_stMeanI / _stFrames).ToString("0.00")
                         + ", select " + ms.ToString("0.0000") + " ms/frame (" + _stFrames + " frames)" + RtDynamicLights.StatsText());
            _stFrames = 0; _stSel = 0; _stInRange = 0; _stEnabled = 0; _stMeanI = 0; _stTicks = 0;
        }

        // three reference lamps on Customs, logged with the game's light-pass value B at fixed distances (a pipeline sanity check)
        private static readonly Vector3[] RefPos = { new Vector3(177.87f, 0.86f, 172.87f), new Vector3(277.49f, 1.63f, -37.66f), new Vector3(532.39f, 15.31f, 136.60f) };
        private static readonly string[] RefName = { "A point", "B spot", "C point" };

        private static void LogReady()
        {
            string map = RtScene.Map ?? "?";
            int on = 0;
            for (int i = 0; i < _n; i++) if (_lamps[i].on) on++;
            RtModule.Log("[lamps] map " + map + ": " + _n + " lights (" + _cPoint + " point, " + _cSpot + " spot, " + _cRect + " rect, " + _cTube
                         + " tube, " + _cAdv + " custom; " + on + " on now), skipped: " + _cFake + " fake-GI, " + _cDir + " directional, "
                         + _cDead + " never switched on, " + _cExcl + " player/loot/pool/camera, " + _cZero + " zero intensity, " + _cNeg
                         + " negative/ambient area, " + _cPool + " pooled dynamic lights; " + _cFlick + " flicker, " + _cMoving + " rotating; grid " + _cellStart.Count + " cells, gathered in " + _gatherMs.ToString("0.0") + " ms"
                         + " over " + _gatherFrames + " frames (at most " + _gatherMaxMs.ToString("0.0") + " ms in one frame)");
            W3Log();   // cookies, emitters, double-count numbers
            RtModule.Log("[lamps] culling: lamp set from " + (_fromCensus ? "the scene read's census (no whole-scene search)" : "whole-scene searches (no census)")
                         + "; real switch state " + (RealSwitchState ? "on" : "off") + ": " + _cZoneKept + " lights kept that a culling list had switched off at the gather ("
                         + _cZoneNow + " of the gathered lights off by a zone list right now)");
            // reference lamps: what was gathered, compared with the game's own light formula
            for (int r = 0; r < RefPos.Length; r++)
            {
                int best = -1; float bd = 0.5f * 0.5f;
                for (int i = 0; i < _n; i++) { float d2 = (_lamps[i].pos - RefPos[r]).sqrMagnitude; if (d2 < bd) { bd = d2; best = i; } }
                if (best < 0) { RtModule.Log("[lamps] ref " + RefName[r] + ": not gathered near " + RefPos[r].ToString("F2")); continue; }
                Lamp m = _lamps[best];
                float rg = m.range;
                RtModule.Log("[lamps] ref " + RefName[r] + ": type " + m.type + " pos " + m.pos.ToString("F2") + " range " + rg.ToString("0.00")
                             + " base I " + m.baseI.ToString("0.00") + " live I " + m.liveI.ToString("0.00") + " on " + m.on
                             + " colour " + m.color.r.ToString("0.000") + "," + m.color.g.ToString("0.000") + "," + m.color.b.ToString("0.000")
                             + " | B(1 m) " + RefB(m, 1f) + " B(3 m) " + RefB(m, 3f) + " B(0.9 r) " + RefB(m, 0.9f * rg));
            }
        }

        /// Spot finder for testing (a frame of its own): the 5 densest indoor 8 m cells of lamps that are on now (a raycast up from
        /// the floor hits within 6 m).
        private static void LogSpots()
        {
            try
            {
                var cells = new Dictionary<long, Vector4>();
                for (int i = 0; i < _n; i++)
                {
                    if (!_lamps[i].on) continue;
                    Vector3 p = _lamps[i].pos;
                    long k = (((long)Mathf.FloorToInt(p.x / 8f)) << 40) ^ (((long)Mathf.FloorToInt(p.y / 8f) & 0xFFFFF) << 20) ^ ((long)Mathf.FloorToInt(p.z / 8f) & 0xFFFFF);
                    Vector4 v; cells.TryGetValue(k, out v); cells[k] = v + new Vector4(p.x, p.y, p.z, 1f);
                }
                var list = new List<Vector4>(cells.Values);
                list.Sort((a, b) => b.w.CompareTo(a.w));
                int shown = 0;
                for (int j = 0; j < list.Count && shown < 5; j++)
                {
                    Vector3 c = new Vector3(list[j].x, list[j].y, list[j].z) / list[j].w;
                    RaycastHit hit;
                    Vector3 floor = c;
                    if (Physics.Raycast(c, Vector3.down, out hit, 12f)) floor = hit.point; else continue;
                    if (!Physics.Raycast(floor + Vector3.up * 0.3f, Vector3.up, 6f)) continue;   // not under a roof: outdoor
                    shown++;
                    RtModule.Log("[lamps] spot " + shown + ": " + (int)list[j].w + " lamps on; goto " + floor.x.ToString("0.00") + " "
                                 + (floor.y + 0.05f).ToString("0.00") + " " + floor.z.ToString("0.00") + " / look 0 -10 (positive pitch looks down)");
                }
            }
            catch (Exception e) { RtModule.Log("[lamps] spot finder failed: " + e.Message); }
        }

        /// <summary>The game's light-pass value B = C·I·A(x)·N·L for a white surface facing the lamp on axis (gamma), as text.</summary>
        private static string RefB(Lamp m, float d)
        {
            float x = d * d / Mathf.Max(m.range * m.range, 1e-6f);
            float a = x >= 1f ? 0f : Mathf.Clamp01((1f - x) / 0.36f) / (1f + 25f * x);
            float k = m.liveI > 0f ? m.liveI : m.baseI;
            return (m.color.r * k * a).ToString("0.000") + "," + (m.color.g * k * a).ToString("0.000") + "," + (m.color.b * k * a).ToString("0.000");
        }
    }

    /// <summary>Positions with an exact "is any of them inside this box" query. One structure for both users: the scene
    /// filter's lamp-housing rule (every light of the map) and the lamp gather's emitter coverage (the gathered lamps).
    /// Points are bucketed in a 3D grid of CellSize cubes, sorted by bucket: a box over a few buckets looks up only those (O(1 +
    /// points tested)); a larger box walks an x-sorted copy between two binary searches. Every candidate is tested exactly, so the
    /// answer is exact for any box (boundaries included). No allocation per query; positions only, no Unity object.</summary>
    internal sealed class RtPointIndex
    {
        internal const float CellSize = 4f;
        private const int MaxBuckets = 64;
        private readonly float[] _x, _y, _z;               // grouped by bucket
        private readonly Dictionary<long, int> _first;     // bucket -> first point
        private readonly int[] _end;                        // per point: end of its bucket's run (valid at a run's first point)
        private readonly float[] _sx; private readonly int[] _sxi;   // x-sorted copy
        internal int Count => _x.Length;

        private RtPointIndex(float[] x, float[] y, float[] z, Dictionary<long, int> first, int[] end, float[] sx, int[] sxi)
        { _x = x; _y = y; _z = z; _first = first; _end = end; _sx = sx; _sxi = sxi; }

        private static long Bucket(long bx, long by, long bz) => ((bx & 0x1FFFFF) << 42) | ((by & 0x1FFFFF) << 21) | (bz & 0x1FFFFF);
        private static long Cell(float v) => (long)Math.Floor(v / CellSize);

        internal static RtPointIndex Build(List<Vector3> pts)
        {
            var xyz = new float[pts.Count * 3];
            for (int i = 0; i < pts.Count; i++) { xyz[3 * i] = pts[i].x; xyz[3 * i + 1] = pts[i].y; xyz[3 * i + 2] = pts[i].z; }
            return Build(xyz, pts.Count);
        }

        /// From n points packed x, y, z. Non-finite points are left out. O(n log n).
        internal static RtPointIndex Build(float[] xyz, int n)
        {
            var keep = new List<int>(n);
            for (int i = 0; i < n; i++)
            {
                float a = xyz[3 * i], b = xyz[3 * i + 1], c = xyz[3 * i + 2];
                if (!float.IsNaN(a) && !float.IsNaN(b) && !float.IsNaN(c) && !float.IsInfinity(a) && !float.IsInfinity(b) && !float.IsInfinity(c)) keep.Add(i);
            }
            int m = keep.Count;
            var keys = new long[m]; var order = new int[m];
            for (int k = 0; k < m; k++)
            {
                int i = keep[k];
                keys[k] = Bucket(Cell(xyz[3 * i]), Cell(xyz[3 * i + 1]), Cell(xyz[3 * i + 2]));
                order[k] = i;
            }
            Array.Sort(keys, order);
            var x = new float[m]; var y = new float[m]; var z = new float[m]; var end = new int[m];
            var first = new Dictionary<long, int>();
            for (int k = 0; k < m; k++) { int i = order[k]; x[k] = xyz[3 * i]; y[k] = xyz[3 * i + 1]; z[k] = xyz[3 * i + 2]; }
            for (int k = 0; k < m;)
            {
                int e = k + 1;
                while (e < m && keys[e] == keys[k]) e++;
                first[keys[k]] = k; end[k] = e;
                k = e;
            }
            var sx = (float[])x.Clone(); var sxi = new int[m];
            for (int k = 0; k < m; k++) sxi[k] = k;
            Array.Sort(sx, sxi);
            return new RtPointIndex(x, y, z, first, end, sx, sxi);
        }

        internal bool AnyInBox(Vector3 min, Vector3 max) => AnyInBox(min.x, min.y, min.z, max.x, max.y, max.z);

        /// Is any point p with min <= p <= max on all three axes?
        internal bool AnyInBox(float x0, float y0, float z0, float x1, float y1, float z1)
        {
            if (_x.Length == 0 || !(x0 <= x1) || !(y0 <= y1) || !(z0 <= z1)) return false;   // empty or NaN box
            double bx = Math.Floor(x1 / CellSize) - Math.Floor(x0 / CellSize) + 1, by = Math.Floor(y1 / CellSize) - Math.Floor(y0 / CellSize) + 1,
                   bz = Math.Floor(z1 / CellSize) - Math.Floor(z0 / CellSize) + 1;
            if (bx * by * bz <= MaxBuckets)
            {
                long cx0 = Cell(x0), cx1 = Cell(x1), cy0 = Cell(y0), cy1 = Cell(y1), cz0 = Cell(z0), cz1 = Cell(z1);
                for (long cx = cx0; cx <= cx1; cx++)
                    for (long cy = cy0; cy <= cy1; cy++)
                        for (long cz = cz0; cz <= cz1; cz++)
                        {
                            if (!_first.TryGetValue(Bucket(cx, cy, cz), out int k)) continue;
                            for (int e = _end[k]; k < e; k++)
                                if (_x[k] >= x0 && _x[k] <= x1 && _y[k] >= y0 && _y[k] <= y1 && _z[k] >= z0 && _z[k] <= z1) return true;
                        }
                return false;
            }
            // large box: the points between x0 and x1
            int lo = 0, hi = _sx.Length;
            while (lo < hi) { int mid = (lo + hi) >> 1; if (_sx[mid] < x0) lo = mid + 1; else hi = mid; }
            for (int j = lo; j < _sx.Length && _sx[j] <= x1; j++)
            {
                int k = _sxi[j];
                if (_y[k] >= y0 && _y[k] <= y1 && _z[k] >= z0 && _z[k] <= z1) return true;
            }
            return false;
        }
    }
}
