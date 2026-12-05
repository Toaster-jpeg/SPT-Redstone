// RtScene.cs - reads the raid's map into a ray tracing scene: decides when to read it, enumerates renderers over several
// frames, hands meshes, materials and instances to ToastRT.dll, issues RT_EVENT_BUILD_SCENE, and releases the scene at raid
// end. Filters: RtSceneFilter. Terrain: RtTerrain. Colours: RtAlbedo.
//
// Timeline (all on the main thread, driven by Tick from RtModule.Update; no coroutine host needed):
//   Waiting  : non-hideout GameWorld + the native host up. Early start (1.4): once the map-loaded hook (postfix
//              AmbientLight.RuntimeOptimizePrepare: every map scene active, the baked occlusion initialised) and the game's season
//              report (Seasons.OnInitialized: SeasonsController.Run has swapped the season's terrain and materials) have both come
//              for this world, the read starts in that frame, behind the loading screen: no LocationId, MainPlayer or Camera.main
//              is needed (a Fika client gets them only after the host has loaded, 36-102 s after the map load in the 1.3 raids).
//              The map id then comes from the raid settings the player chose (TarkovApplication.CurrentRaidSettings) and is checked
//              against GameWorld.LocationId once the game sets it. Otherwise the 1.3 gate: non-empty LocationId (re-read every
//              frame) + MainPlayer + Camera.main, then SettleSeconds (none after the map-loaded hook).
//   Running  : the source listing (CollectSources: one census walk of the loaded scenes, the LOD groups at their chosen level with
//              the foliage LOD decided there, every other MeshRenderer, each through Consider) -> under 100 candidates: retry in
//              10 s, up to 5 times -> terrain tiles listed -> albedo CommandBuffer + readback issued -> RtSceneBegin -> terrain
//              CPU meshes -> per unique mesh variant the native pointers, each frame's slice handed over at once (RtSceneAddMeshes
//              AddRefs the buffers in the same frame Unity gave them: no raw pointer is held across frames) -> readback ->
//              materials, instances -> RtSceneCommit -> RtHost.Issue(BUILD_SCENE) -> RtFrame.Prewarm. The foliage step (opacity
//              readbacks: mostly GPU waiting) runs beside the terrain and pointer steps, one step a frame, and must be done before
//              the material rows. Every step is stopwatch-sliced: 12 ms of work a frame behind the loading screen, 4 ms once the
//              raid shows (SliceBudget); a frame over its budget is logged with its last item ("[scene] slow frame").
//              Logs map, counts, skip causes, per-step work / wall / frames, and whether the build was issued behind the
//              loading screen (AbstractGame.Status != Started) or in the raid.
//   Built    : RtGetSceneState polled until READY / FAILED (logged with the seconds since the hand-over).
//   Raid end : GameWorld gone or replaced -> RtFrame.Detach, RT_EVENT_RELEASE_SCENE, every list dropped (the map's
//              meshes and materials must not stay reachable from a static field).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using Comfort.Common;
using EFT;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using HarmonyLib;
using System.Reflection;

namespace ToastRT
{
    internal static partial class RtScene
    {
        // Extension hooks: defining declarations; bodies in RtScene.Foliage.cs, RtScene.Dynamic.cs and RtScene.Budget.cs.
        // A partial method without a body removes its call. FoliageStep is an iterator, not a partial method (RtScene.Foliage.cs).
        static partial void FoliageClassify(MeshRenderer r, ref uint mask);
        static partial void DynamicFilter(MeshRenderer r, ref bool skip);
        static partial void DynamicClassify(MeshRenderer r, ref uint mask);
        static partial void OnInstanceAdded(MeshRenderer r, int inst);
        static partial void DynamicAddMeshes();
        static partial void OnInstanceRow(int inst, int row);
        static partial void DynamicAppend(ref RtInstanceDesc[] inst, ref int ni, List<RtMaterialDesc> mats);
        static partial void OnInstancesAdded(int firstInstance);
        static partial void DynamicEndRaid();
        static partial void SceneBudgetBegin(ref string refuse);                                   // scene budget: RtScene.Budget.cs
        static partial void BudgetLodLevel(LODGroup g, LOD[] lods, ref int level);
        static partial void SceneBudgetReport(int instances, long triangles, ref bool refuse);
        static partial void GlowBeginRead();                                                       // glowing surfaces: RtScene.Glow.cs
        static partial void GlowConsider(MeshRenderer r, ref int glow);
        static partial void GlowRun(MeshRenderer r, int run, bool unique);
        static partial void GlowRow(int localRow, int slot, int run, uint subFlags);
        static partial void GlowRowsAdded(int firstRow);
        // 1.4 hooks: material spec rows, implemented in RtScene.Spec.cs (mirrors the glow
        // rows: localRow = the row's index in this read's material list, slot = its albedo slot; firstRow = the global row of
        // local row 0, the value RtSceneAddMaterials returned)
        static partial void SpecRow(int localRow, int slot);
        static partial void SpecRowsAdded(int firstRow);

        internal static int State;                     // RtNative.Scene* mirror (SceneFailed also when we gave up ourselves)
        internal static string Map = "", Summary = "";

        private const float SettleSeconds = 6f, RetrySeconds = 10f, AlbedoTimeout = 5f;
        private const int FewCandidates = 100, RetryLimit = 5;

        private enum Phase { Idle, Waiting, Running, Built, GaveUp, Teardown }   // Teardown: a re-read's sliced teardown
        private static Phase _phase;
        private static int _worldId;
        private static float _readyAt = -1f, _retryAt, _handedAt;
        private static int _retries;
        private static IEnumerator _job;
        private static bool _nativeTouched;            // RtSceneBegin called this raid: RELEASE_SCENE at the end
        private static bool _isHideout;                // the traced world is a HideoutGameWorld (RtHideout)
        private static bool _rebuildQueued;            // a hideout re-read was asked for while a read was running
        private static bool _issuedInLoading;
        private static bool _mapFromSettings;          // Map came from the raid settings: checked against GameWorld.LocationId later

        // ------------------------------------------------------------------ enumeration state (dropped after the hand-over)
        private sealed class Variant
        {
            internal Mesh Mesh;
            internal int[] Subs;                      // kept submesh indices (enumeration)
            internal uint[] Flags;                    // RT_SUB_* per Subs entry
            internal bool[] Final;                    // per Subs entry: survived the pointer pass (triangles)
            internal int Native = -1;                 // RtSceneAddMeshes index, -1 = skipped
        }
        private struct Inst { internal int Variant, Run; internal Matrix4x4 L2W; internal uint Mask; }
        private struct TerrainInst { internal int Mesh, Slot; internal Matrix4x4 L2W; }

        private static readonly List<Variant> _variants = new List<Variant>();
        private static readonly Dictionary<int[], int> _variantOf = new Dictionary<int[], int>(IntArrayComparer.Instance);
        private static readonly List<int[]> _runs = new List<int[]>();             // albedo slots per enumeration-kept submesh
        private static readonly List<bool> _runShadowOnly = new List<bool>();      // per run: rows of a shadow proxy
        private static readonly Dictionary<int[], int> _runOf = new Dictionary<int[], int>(IntArrayComparer.Instance);
        private static readonly Dictionary<int[], int> _runOfShadowOnly = new Dictionary<int[], int>(IntArrayComparer.Instance);
        private static readonly List<Inst> _insts = new List<Inst>();
        private static readonly List<TerrainInst> _terrainInsts = new List<TerrainInst>();
        private static readonly List<Material> _matList = new List<Material>();
        private static int[] _subFlags = new int[64];
        private static float _minSize = 0.25f;
        private static long _estTriangles;
        private static int _lodGroups, _lodRenderers, _renderersSeen, _subNotTriangles, _instDropped, _cpuMeshFailed, _pointerFrames;
        private static int _shadowOnlyInst;            // instances whose rows are shadow-only
        private static bool _shadowOnlyRows;           // this read writes RT_MAT_SHADOW_ONLY rows (setting on + native feature)
        private static Mesh _curMesh;                  // the mesh RtSceneFilter.Test just passed (Consider -> FoliageClassify)

        // ------------------------------------------------------------------ Tick

        internal static void Tick()
        {
            try { TickInner(); }
            catch (Exception e)
            {
                if (_isHideout)   // an error while reading / updating the hideout turns off only ray tracing in the hideout
                {
                    try { RtHideout.Fail("the hideout scene", e); EndRaid("error in the hideout"); } catch (Exception) { }
                    return;
                }
                try { Abort("exception"); } catch (Exception) { }
                RtModule.Fault("scene", e);
            }
        }

        private static void TickInner()
        {
            WarmTick();   // the module's code compiled ahead in the menu (RtScene.Warm.cs)
            GameWorld w = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            // ---- a HideoutGameWorld is read only while "Ray tracing in the hideout" is allowed (RtHideout.Allowed); it is
            // kept while the same world lives on (menu visits) and released with it (a raid's map load unloads the hideout first)
            bool hideout = w is HideoutGameWorld;
            if (w == null || (hideout && !RtHideout.Allowed))
            {
                if (_worldId != 0) EndRaid(_isHideout ? (w == null ? "the hideout's GameWorld is gone" : "ray tracing in the hideout switched off") : "the raid's GameWorld is gone");
                return;
            }
            // ---- end hideout
            int wid = w.GetInstanceID();
            if (wid != _worldId)
            {
                if (_worldId != 0) EndRaid("a new GameWorld replaced the old one");
                _worldId = wid;
                _isHideout = hideout; RtHideout.EnterWorld(hideout);   // hideout
                _phase = Phase.Waiting;
                _readyAt = -1f;
                _retries = 0;
                _retryAt = 0f;
                _mapLoadsAtWorld = _mapLoads;   // the map-loaded hook fires after the GameWorld exists (scenes load after it)
                _seasonInitsAtWorld = _seasonInits;   // and the season report after the map load
                _seasonFixesAtWorld = _seasonFixes; _seasonCheck = null; _presenceRecheckAt = 0f; _matPrint.Clear();
                _mapFromSettings = false;
                Map = "";
                State = RtNative.SceneNone;
                Summary = "waiting for the raid";
                RtOverlayInfo.Scene = Summary;
            }
            if (_mapFromSettings && _phase != Phase.Waiting) CheckMapId(w);
            if (!RtModule.Up) { if (_phase == Phase.Running) Abort("module off"); return; }

            switch (_phase)
            {
                case Phase.Waiting:
                    {
                        string loc = w.LocationId;   // re-read every frame (never cached at GameWorld creation)
                        // the hideout needs no MainPlayer (not confirmed in game yet: the probe logs it) and is "hideout" when
                        // its LocationId is empty
                        if (_isHideout && string.IsNullOrEmpty(loc)) loc = "hideout";
                        bool loaded = !_isHideout && _mapLoads != _mapLoadsAtWorld;   // every map scene active, occlusion initialised
                        // the early start also waits for the season (SeasonsController.Run swaps terrain and season materials after the
                        // map load: the read must see the raid's materials); without the season report it waits for the LocationId
                        // the season: the game's report (Seasons.OnInitialized) or its material fix (SeasonsMaterialsFixer.FixMaterials,
                        // both paths); a Fika client applies the season only once the host starts the raid (measured: 50-70 s
                        // after the map load), so the read waits at most SeasonWaitSeconds for it and checks the materials afterwards
                        bool seasoned = (_seasonHooked && _seasonInits != _seasonInitsAtWorld) || _seasonFixes != _seasonFixesAtWorld;
                        bool early = loaded && (seasoned || Time.realtimeSinceStartup - _mapLoadedAt >= SeasonWaitSeconds);   // no LocationId, MainPlayer or Camera.main needed
                        bool fromSettings = false;
                        if (early && string.IsNullOrEmpty(loc)) { loc = PlannedLocation(); fromSettings = loc.Length > 0; }
                        // RtHost first: it never loads without a D3D11 device (headless / batch mode), so Camera.main is
                        // only asked on a real client; without the early start the 1.3 gate (LocationId + MainPlayer + camera)
                        bool host = RtHost.Loaded && RtHost.Healthy;
                        bool ready = host && !string.IsNullOrEmpty(loc) && (early || ((w.MainPlayer != null || _isHideout) && Camera.main != null));
                        if (!ready) { _readyAt = -1f; return; }
                        float now = Time.realtimeSinceStartup;
                        float settle = loaded ? 0f : SettleSeconds;
                        if (_readyAt < 0f || loc != Map)
                        {
                            _readyAt = now;
                            Map = loc;
                            _mapFromSettings = fromSettings;
                            if (_retries == 0)
                                RtModule.Log("[scene] map " + loc + ": raid world ready (" + (RaidStarted() ? "raid already started" : "loading screen")
                                             + "), reading the map " + (loaded ? "now (the game reported the map loaded "
                                                                                 + (now - _mapLoadedAt).ToString("F1") + " s ago"
                                                                                 + (seasoned ? ", the season " + (now - Math.Max(_seasonAt, _seasonFixAt)).ToString("F1") + " s ago"
                                                                                             : ", season not applied yet: the scene's materials are checked when it is")
                                                                                 + (fromSettings ? "; map id from the raid settings, the game's LocationId is not set yet" : "") + ")"
                                                                               : "in " + SettleSeconds.ToString("F0") + " s" + (_isHideout ? "" : _readHooked ? " (no map-loaded report for this world)" : " (map-loaded hook not installed)")));
                        }
                        if (now - _readyAt < settle || now < _retryAt) return;
                        _job = Run();
                        _phase = Phase.Running;
                        Summary = Map + ": reading the map";
                        RtOverlayInfo.Scene = Summary;
                        break;
                    }
                case Phase.Running:
                    if (_job != null && !_job.MoveNext()) _job = null;
                    break;
                case Phase.Teardown:
                    TeardownTick();
                    break;
                case Phase.Built:
                    if (State == RtNative.ScenePending || State == RtNative.SceneBuilding)
                    {
                        int s = RtNative.RtGetSceneState();
                        if (s != State)
                        {
                            State = s;
                            float secs = Time.realtimeSinceStartup - _handedAt;
                            if (s == RtNative.SceneReady || s == RtNative.SceneFailed)
                            {
                                string when = _issuedInLoading ? (RaidStarted() ? "issued in loading, finished after the raid started" : "behind the loading screen")
                                                               : "in the raid";
                                RtModule.Log("[scene] map " + Map + ": scene " + (s == RtNative.SceneReady ? "READY" : "FAILED") + " " + secs.ToString("F1")
                                             + " s after the hand-over (" + when + ")");
                                Summary = Map + ": " + (s == RtNative.SceneReady ? "ready" : "failed (no ray tracing this raid)") + ", " + Summary0;
                                RtOverlayInfo.Scene = Summary;
                            }
                        }
                    }
                    if (State == RtNative.SceneReady)
                    {
                        RtLamps.Tick(); RtGlass.Tick();                // lamps; broken windows
                        if (_isHideout) RtHideout.Tick();              // mask flips, debounced rebuild
                        else SeasonTick();                             // a season applied after the read: are the scene's materials still so?
                    }
                    break;
            }
        }

        // ------------------------------------------------------------------ a season applied after the read
        // The game's season fix sets textures and colours on shared materials in place (SeasonsMaterialsFixer.FixMaterials:
        // _MainTex / _MainTex0-2 / _Color / _Color0-2 / _BaseTintColor of the season's material sets) - exactly what the albedo
        // rows were made from. The read keeps one fingerprint of those properties per scene material (instance ids and ints only);
        // after a fix that came after the read began, they are compared (sliced) and the map is read again only when one differs.
        private static readonly Dictionary<int, int> _matPrint = new Dictionary<int, int>();
        private static IEnumerator _seasonCheck;
        private static int[] _printIds;
        private static int IdMainTex = -1, IdMainTex0, IdMainTex1, IdMainTex2, IdTintMask, IdColor, IdColor0, IdColor1, IdColor2, IdBaseTint;

        /// The albedo-relevant state of a material: its colour textures (instance ids) and colour tints, hashed.
        private static int MaterialPrint(Material m)
        {
            if (IdMainTex == -1)
            {
                IdMainTex = Shader.PropertyToID("_MainTex"); IdMainTex0 = Shader.PropertyToID("_MainTex0"); IdMainTex1 = Shader.PropertyToID("_MainTex1");
                IdMainTex2 = Shader.PropertyToID("_MainTex2"); IdTintMask = Shader.PropertyToID("_TintMask"); IdColor = Shader.PropertyToID("_Color");
                IdColor0 = Shader.PropertyToID("_Color0"); IdColor1 = Shader.PropertyToID("_Color1"); IdColor2 = Shader.PropertyToID("_Color2");
                IdBaseTint = Shader.PropertyToID("_BaseTintColor");
            }
            int h = PrintStart;
            h = PrintTex(h, m, IdMainTex); h = PrintTex(h, m, IdMainTex0); h = PrintTex(h, m, IdMainTex1); h = PrintTex(h, m, IdMainTex2); h = PrintTex(h, m, IdTintMask);
            h = PrintColor(h, m, IdColor); h = PrintColor(h, m, IdColor0); h = PrintColor(h, m, IdColor1); h = PrintColor(h, m, IdColor2); h = PrintColor(h, m, IdBaseTint);
            return h;
        }

        internal const int PrintStart = unchecked((int)2166136261);
        /// FNV-1a step over one int. Pure.
        internal static int PrintMix(int h, int v) { unchecked { return (h ^ v) * 16777619; } }
        private static int PrintTex(int h, Material m, int id)
        {
            if (!m.HasProperty(id)) return PrintMix(h, -1);
            Texture t = m.GetTexture(id);
            return PrintMix(h, t != null ? t.GetInstanceID() : 0);
        }
        private static int PrintColor(int h, Material m, int id)
        {
            if (!m.HasProperty(id)) return PrintMix(h, -2);
            Color c = m.GetColor(id);
            return PrintMix(PrintMix(PrintMix(PrintMix(h, BitConverter.ToInt32(BitConverter.GetBytes(c.r), 0)), BitConverter.ToInt32(BitConverter.GetBytes(c.g), 0)),
                                     BitConverter.ToInt32(BitConverter.GetBytes(c.b), 0)), BitConverter.ToInt32(BitConverter.GetBytes(c.a), 0));
        }

        private static void NotePrint(Material m)
        {
            if (m == null) return;
            int id = m.GetInstanceID();
            if (!_matPrint.ContainsKey(id)) _matPrint[id] = MaterialPrint(m);
        }

        private static void SeasonTick()
        {
            if (_seasonCheck == null)
            {
                bool recheck = _presenceRecheckAt > 0f && Time.realtimeSinceStartup >= _presenceRecheckAt;   // the presence check once more
                if ((_seasonFixes == _seasonFixesRead && !recheck) || _matPrint.Count == 0) return;
                _seasonFixesRead = _seasonFixes;
                _presenceRecheckAt = 0f;
                if (recheck && RaidStarted()) return;   // the raid shows: a re-read would switch ray tracing off for seconds
                _seasonCheck = SeasonCheck(recheck);
            }
            if (!_seasonCheck.MoveNext()) _seasonCheck = null;
        }

        // What the read kept must still be in the scene. On Customs the early read (before the season) found
        // ~20,000 renderers present that the re-read found NotPresent (NotPresent 34,237 -> 54,308; glow candidates 24,134 -> 5,971;
        // emitters 21,933 -> 3,953; lamp rows 35,662 -> 7,067) - objects the game switched off while the raid finished loading. A
        // season fix that changes no material would have kept those objects (and the oversized lamp table) for the whole raid, so
        // the check also counts the kept renderers that are no longer present, and runs once more PresenceRecheckSeconds later.
        internal const float PresenceRecheckSeconds = 2f;
        internal const int PresenceChangedMin = 32;          // fewer: single objects (a broken prop), not a changed scene
        private static float _presenceRecheckAt;
        private static readonly List<MeshRenderer> _instR = new List<MeshRenderer>();   // per instance: its renderer (the presence check)

        private static IEnumerator SeasonCheck(bool presenceOnly = false)
        {
            var clk = new StepClock("season check");
            clk.Start();
            if (_printIds == null || _printIds.Length < _matPrint.Count) _printIds = new int[_matPrint.Count];
            _matPrint.Keys.CopyTo(_printIds, 0);
            int n = _matPrint.Count, changed = 0, gone = 0;
            string example = "";
            for (int i = 0; i < n && !presenceOnly; i++)
            {
                int id = _printIds[i];
                Material m = Resources.InstanceIDToObject(id) as Material;
                if (m == null) gone++;
                else
                {
                    int now = MaterialPrint(m);
                    if (now != _matPrint[id]) { changed++; if (example.Length == 0) example = m.name; _matPrint[id] = now; }
                }
                if ((i & 31) == 31 && clk.Due) { clk.Pause(null); yield return null; clk.Resume(); }
            }
            // kept renderers that left the scene since the read (switched off by the game, not by its culling lists)
            int absent = 0, kept = _instR.Count; string absentEx = "";
            for (int i = 0; i < kept; i++)
            {
                MeshRenderer r = _instR[i];
                if (!ReferenceEquals(r, null) && r != null && !r.gameObject.activeInHierarchy && !RtSceneFilter.CountsAsLoaded(r.gameObject))
                {
                    absent++;
                    if (absentEx.Length == 0) absentEx = PathOf(r.transform, 3);
                }
                if ((i & 255) == 255 && clk.Due) { clk.Pause(null); yield return null; clk.Resume(); }
            }
            clk.Stop();
            bool raid = RaidStarted();
            bool moved = absent >= PresenceChangedMin;
            bool again = changed > 0 || moved;
            RtModule.Log("[scene] " + (presenceOnly ? "presence re-check " + PresenceRecheckSeconds.ToString("F0") + " s after the season (" : "season applied after the read (") + SeasonName() + "): "
                         + (presenceOnly ? "" : changed + " of " + n + " scene materials changed their colour textures or tints" + (changed > 0 ? " (e.g. '" + example + "')" : "")
                                                + (gone > 0 ? ", " + gone + " no longer loaded" : "") + "; ")
                         + absent + " of " + kept + " kept renderers no longer in the scene" + (absent > 0 ? " (e.g. '" + absentEx + "')" : "") + "; check " + clk.Text() + "; "
                         + (!again ? "the scene stays" : raid ? "the raid has started: the scene stays (a re-read would switch ray tracing off for seconds)" : "reading the map again behind the loading screen"));
            if (again && !raid) RebuildScene(changed > 0 ? "the season changed " + changed + " scene materials after the read" : absent + " kept renderers left the scene after the read");
            else if (!presenceOnly && !raid) _presenceRecheckAt = Time.realtimeSinceStartup + PresenceRecheckSeconds;
        }

        private static string PathOf(Transform t, int depth)
        {
            try
            {
                var parts = new List<string>();
                for (Transform p = t; p != null; p = p.parent) parts.Add(p.name);   // leaf .. root
                parts.Reverse();
                if (parts.Count > depth) parts.RemoveRange(depth, parts.Count - depth);   // the root and its first levels: where it lives
                return string.Join("/", parts.ToArray());
            }
            catch (Exception) { return "?"; }
        }

        // The season name for the log, resolved once. Before, AccessTools.TypeByName did not find the type by its plain
        // name (its assembly, JBooth.MicroSplat.Core, is not ours) and then listed every type of every loaded assembly: the 94-96 ms
        // "section scene" frame of the season line (both raids; first blamed on the teardown). Now one Type.GetType with the
        // assembly name, else each loaded assembly's own GetType (a lookup, no type listing).
        internal const string MicroSplatType = "JBooth.MicroSplat.MicroSplatObject", MicroSplatAssembly = "JBooth.MicroSplat.Core";
        private static FieldInfo _seasonField;
        private static bool _seasonFieldTried;
        internal static FieldInfo SeasonField()
        {
            if (_seasonFieldTried) return _seasonField;
            _seasonFieldTried = true;
            try
            {
                Type t = Type.GetType(MicroSplatType + ", " + MicroSplatAssembly, false);
                if (t == null)
                    foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        try { t = a.GetType(MicroSplatType, false); } catch (Exception) { }
                        if (t != null) break;
                    }
                _seasonField = t != null ? t.GetField("currentSeason", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) : null;
            }
            catch (Exception) { _seasonField = null; }
            return _seasonField;
        }

        private static string SeasonName()
        {
            try   // log only: MicroSplat's static season (set by the season's terrain step); the assembly is not referenced
            {
                FieldInfo f = SeasonField();
                object v = f != null ? f.GetValue(null) : null;
                return v != null ? v.ToString() : "?";
            }
            catch (Exception) { return "?"; }
        }

        /// Read the map again (the hideout after a customization, a raid map after a late season): the old scene stays in native
        /// until the new hand-over's RtSceneBegin marks it stale; the game's own lighting shows meanwhile.
        private static void RebuildScene(string why)
        {
            if (_worldId == 0) return;
            if (_phase == Phase.Running) { if (_isHideout) _rebuildQueued = true; return; }
            if (_phase == Phase.Teardown) return;   // a re-read is already starting
            RtModule.Log("[scene] map " + Map + ": reading the map again (" + why + "); the game's own lighting shows until the new scene is ready");
            if (_isHideout) RtHideout.SceneDropped();
            _job = null; _seasonCheck = null; _presenceRecheckAt = 0f;
            State = RtNative.SceneNone;   // every per-frame consumer stops now; the old scene stays in native until the new hand-over
            // The teardown in steps, one frame each (all of it in one frame was a 97 ms "section
            // scene" on Customs and Woods right after the season line), then the read starts as before
            _phase = Phase.Teardown;
            _teardown = Teardown();
            Summary = Map + ": reading again"; RtOverlayInfo.Scene = Summary;
        }

        private static IEnumerator _teardown;

        /// The steps of a re-read's teardown, one per frame, each timed (main thread ms and garbage collections), one log line.
        private static IEnumerator Teardown()
        {
            var parts = new System.Text.StringBuilder();
            double total = 0, max = 0; int frames = 0, gcs = 0;
            for (int step = 0; step < TeardownSteps.Length; step++)
            {
                int gc0 = GC.CollectionCount(0);
                long t0 = Stopwatch.GetTimestamp();
                switch (step)
                {
                    case 0: DynamicEndRaid(); break;
                    case 1: RtLamps.EndRaid(); break;
                    case 2: RtGlass.EndRaid(); break;
                    case 3: ClearLists(); break;
                    case 4: RtAlbedo.Reset(); break;
                    case 5: RtTerrain.Reset(); RtSceneFilter.Reset(); break;
                }
                double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                int g = GC.CollectionCount(0) - gc0;
                total += ms; if (ms > max) max = ms; frames++; gcs += g;
                parts.Append(parts.Length > 0 ? ", " : "").Append(TeardownSteps[step]).Append(' ').Append(ms.ToString("F1")).Append(g > 0 ? " (GC " + g + ")" : "");
                yield return null;
            }
            RtModule.Log("[scene] re-read teardown: " + total.ToString("F1") + " ms over " + frames + " frames, at most " + max.ToString("F1") + " ms in one ("
                         + parts + (gcs > 0 ? "; " + gcs + " garbage collection(s)" : "") + ")");
        }
        internal static readonly string[] TeardownSteps = { "dynamic", "lamps", "glass", "lists", "albedo", "terrain + filter" };

        private static void TeardownTick()
        {
            if (_teardown != null && _teardown.MoveNext()) return;
            _teardown = null;
            _phase = Phase.Waiting;
            _readyAt = Time.realtimeSinceStartup - SettleSeconds;   // no settle wait: the map is loaded
            _retries = 0; _retryAt = 0f;
        }

        private static string Summary0 = "";

        internal static bool RaidStarted()
        {
            try { return Singleton<AbstractGame>.Instantiated && Singleton<AbstractGame>.Instance.Status == GameStatus.Started; }
            catch (Exception) { return false; }
        }

        /// The map the player chose for this raid (TarkovApplication.CurrentRaidSettings: SelectedLocation.Id, else LocationId), or
        /// "" when the game does not say: the read then waits for GameWorld.LocationId as before.
        private static string PlannedLocation()
        {
            try
            {
                if (!TarkovApplication.Exist(out TarkovApplication app) || app == null) return "";
                RaidSettings rs = app.CurrentRaidSettings;
                if (rs == null) return "";
                string id = rs.SelectedLocation != null ? rs.SelectedLocation.Id : null;
                if (string.IsNullOrEmpty(id)) id = rs.LocationId;
                return id ?? "";
            }
            catch (Exception) { return ""; }
        }

        /// The read started with the raid settings' map id: once the game sets GameWorld.LocationId, that id is the map (one line).
        private static void CheckMapId(GameWorld w)
        {
            string id = w.LocationId;
            if (string.IsNullOrEmpty(id)) return;
            _mapFromSettings = false;
            if (id == Map) return;
            RtModule.Log("[scene] map id: the raid settings said " + Map + ", the game reports " + id + ": " + id + " from now on");
            Map = id;
        }

        // ------------------------------------------------------------------ raid end / abort

        private static void EndRaid(string why)
        {
            DynamicEndRaid(); RtLamps.EndRaid(); RtGlass.EndRaid(); RtHideout.EndWorld();   // RtHideout
            RtShafts.EndRaid();   // light shafts: every game draw back, the raid's lights forgotten
            bool touched = _nativeTouched;
            Abort(null);
            if (touched)
            {
                RtFrame.Detach();
                RtHost.Issue(RtNative.EventReleaseScene, IntPtr.Zero);
                RtModule.Log("[scene] map " + (Map.Length > 0 ? Map : "?") + ": raid over (" + why + "): scene released");
            }
            _worldId = 0;
            _phase = Phase.Idle;
            _isHideout = false; _rebuildQueued = false;   // hideout
            _mapFromSettings = false;
            _censusVLights = null;
            _matPrint.Clear(); _seasonCheck = null; _presenceRecheckAt = 0f; _teardown = null;   // + a re-read's teardown
            State = RtNative.SceneNone;
            Map = "";
            Summary = "";
            RtOverlayInfo.Scene = "";
        }

        // ------------------------------------------------------------------ hideout re-read
        /// 0 = not read yet (waiting), 1 = reading, 2 = handed over / built (RtHideout's customization hook).
        internal static int HideoutPhase() => _phase == Phase.Running ? 1 : _phase == Phase.Built ? 2 : 0;

        /// A change before the read: wait the settle time again so the read sees it.
        internal static void SettleAgain() { if (_phase == Phase.Waiting && _readyAt >= 0f) _readyAt = Time.realtimeSinceStartup; }

        /// Read the hideout again (customization changed, F12 button). The old scene stays in native until the new hand-over's
        /// RtSceneBegin marks it stale (it is then no longer traced) and the new build drops it; the game's own lighting shows
        /// meanwhile. _nativeTouched stays set, so leaving the hideout still releases whatever native holds.
        internal static void RebuildHideout(string why)
        {
            if (!_isHideout || _worldId == 0) return;
            RebuildScene(why);
        }
        // ---- end hideout

        /// Stop a running read and drop every list. A hand-over in progress is cancelled with RtSceneBegin (which Releases
        /// the buffers native AddRef'd); the caller issues RELEASE_SCENE when the raid is over.
        private static void Abort(string why)
        {
            if (_phase == Phase.Running && _nativeTouched && State == RtNative.SceneNone)
            {
                try { RtNative.RtSceneBegin(); } catch (Exception) { }
            }
            if (why != null && _phase == Phase.Running) RtModule.Log("[scene] map " + Map + ": map read stopped (" + why + ")");
            _job = null;
            if (why != null) _phase = Phase.GaveUp;
            ClearLists();
            RtAlbedo.Reset();
            RtTerrain.Reset();
            RtSceneFilter.Reset();
            if (why == null) _nativeTouched = false;
        }

        private static void ClearLists()
        {
            _variants.Clear(); _variantOf.Clear(); _runs.Clear(); _runShadowOnly.Clear(); _runOf.Clear(); _runOfShadowOnly.Clear();
            _insts.Clear(); _instR.Clear(); _terrainInsts.Clear(); _matList.Clear();   // + _instR
            _lodGroups = _lodRenderers = _renderersSeen = _subNotTriangles = _instDropped = _cpuMeshFailed = _pointerFrames = 0;
            _shadowOnlyInst = 0; _curMesh = null;
            _foliage = null; _foliageWall = null; _foliageWallMs = _foliageWorkMs = 0;   // the foliage enumerator holds the read's lists
            _estTriangles = 0;
        }

        // ------------------------------------------------------------------ frame slices (pure parts: test/ReadTimingTest.cs)

        /// Work per frame: 12 ms behind the loading screen (no game frame is shown), 4 ms once the raid shows.
        internal const double SliceLoadingMs = 12.0, SliceRaidMs = 4.0;
        internal const double TerrainSliceMs = 4.0;   // RtTerrain.Next's contract
        /// A frame more than this over its budget is logged ("[scene] slow frame", at most SlowFrameLines per read).
        internal const double OverMs = 2.0;
        private const int SlowFrameLines = 12;
        internal static double SliceBudget(bool raidStarted) => raidStarted ? SliceRaidMs : SliceLoadingMs;

        /// One read step's work and wall time over frames. Work is timed by a per-frame stopwatch: Pause before each
        /// `yield return null` books the frame, Resume after it starts the next one with that frame's budget.
        internal sealed class StepClock
        {
            internal readonly string Name;
            internal int Frames, Over;
            internal double WorkMs, MaxMs;
            private readonly Stopwatch _frame = new Stopwatch(), _wall = new Stopwatch();
            private double _budget;
            private int _gc;
            internal StepClock(string name) { Name = name; }
            internal double WallMs => _wall.Elapsed.TotalMilliseconds;
            internal double FrameMs => _frame.Elapsed.TotalMilliseconds;
            internal double Budget => _budget;
            internal double Left => _budget - _frame.Elapsed.TotalMilliseconds;
            internal void Start(double usedMs = 0) { _wall.Reset(); _wall.Start(); Frames = 1; Over = 0; WorkMs = MaxMs = 0; Resume(usedMs); }
            /// A new frame: its budget, less what other work of the read took in it already (at least 1 ms).
            internal void Resume(double usedMs = 0)
            {
                _budget = Math.Max(1.0, SliceBudget(RaidStarted()) - usedMs);
                _gc = GC.CollectionCount(0);
                _lastCheck = 0; _maxGap = 0;
                _lastSite = "frame start"; _gapFrom = ""; _gapTo = "";
                _frame.Reset(); _frame.Start();
            }
            // The longest stretch of this frame's work between two budget checks (the slow-frame line): a long
            // stretch over a few cheap items is a stall outside our code (a garbage collection slice, a job or render-thread sync)
            private long _lastCheck, _maxGap;
            internal bool Due => DueAt("-");
            // Each check names its place (constant strings); the slow-frame line says between which two places the
            // longest stretch ran (the frame's last item alone was often not where the time went)
            private string _lastSite = "frame start", _gapFrom = "", _gapTo = "";
            internal bool DueAt(string site)
            {
                long now = _frame.ElapsedTicks;
                if (now - _lastCheck > _maxGap) { _maxGap = now - _lastCheck; _gapFrom = _lastSite; _gapTo = site; }
                _lastCheck = now; _lastSite = site;
                return now * 1000.0 / Stopwatch.Frequency >= _budget;
            }
            internal double MaxGapMs => _maxGap * 1000.0 / Stopwatch.Frequency;
            internal string GapText => _gapFrom.Length > 0 ? " (from " + _gapFrom + " to " + _gapTo + ")" : "";
            /// Before a yield: books this frame's work; a frame over budget + OverMs is logged with the last item it handled.
            internal void Pause(UnityEngine.Object last)
            {
                double ms = _frame.Elapsed.TotalMilliseconds;
                _frame.Stop();
                Book(ms, last);
                Frames++;
            }
            /// The step is over (no yield follows): books the last frame.
            internal void Stop(UnityEngine.Object last = null)
            {
                double ms = _frame.Elapsed.TotalMilliseconds;
                _frame.Stop(); _wall.Stop();
                Book(ms, last);
            }
            private void Book(double ms, UnityEngine.Object last)
            {
                WorkMs += ms;
                if (ms > MaxMs) MaxMs = ms;
                if (ms <= _budget + OverMs) return;
                Over++;
                long now = _frame.ElapsedTicks;   // the stretch after the last check counts too
                if (now - _lastCheck > _maxGap) { _maxGap = now - _lastCheck; _gapFrom = _lastSite; _gapTo = "the frame's end"; }
                SlowFrame(Name, ms, _budget, last, GC.CollectionCount(0) - _gc, MaxGapMs, GapText);
            }
            internal string Text() =>
                Name + " " + WallMs.ToString("F0") + " ms wall (" + WorkMs.ToString("F0") + " ms work over " + Frames + " frames, at most "
                + MaxMs.ToString("F1") + " ms in a frame, " + Over + " over budget)";
        }

        internal const int InstanceBatch = 8192;   // instances per RtSceneAddInstances call (512 KB)
        private static int _slowLines;
        private static void SlowFrame(string step, double ms, double budget, UnityEngine.Object last, int gcs, double gapMs, string gapAt)
        {
            if (_slowLines >= SlowFrameLines) return;
            _slowLines++;
            string what = "-";
            try { if (last != null) what = last.GetType().Name + " '" + last.name + "'"; } catch (Exception) { }
            RtModule.Log("[scene] slow frame in the " + step + " step: " + ms.ToString("F1") + " ms of work (budget " + budget.ToString("F0")
                         + " ms), last item " + what + "; longest stretch between two budget checks " + gapMs.ToString("F1") + " ms" + gapAt   // + where
                         + (gcs > 0 ? ", " + gcs + " garbage collection(s) in it" : ""));
        }

        // ------------------------------------------------------------------ the read (one step per frame)

        private static IEnumerator Run()
        {
            float t0 = Time.realtimeSinceStartup;
            _slowLines = 0;
            _matPrint.Clear(); _seasonCheck = null; _presenceRecheckAt = 0f;
            _seasonFixesRead = _seasonFixes;   // a season fix from here on is checked against this read's materials
            ClearLists();
            RtAlbedo.Reset();
            RtTerrain.Reset();
            RtSceneFilter.Reset();
            RtGlass.BeginRead();
            GlowBeginRead();
            _minSize = RtConfig.MinObjectSize != null ? RtConfig.MinObjectSize.Value : 0.25f;
            float terrainStep = RtConfig.TerrainStep != null ? RtConfig.TerrainStep.Value : 2f;
            _shadowOnlyRows = RtSceneConfig.ShadowOnlyRows && RtHost.HasNativeFeature(RtNative.FeatureShadowOnlyRows);
            string budgetNo = null; SceneBudgetBegin(ref budgetNo); if (budgetNo != null) { BudgetGiveUp(budgetNo); yield break; }

            // the source listing (census, presence data, LOD choice with the foliage LOD, every candidate through Consider)
            var list = new StepClock("list");
            list.Start();
            foreach (object y in CollectSources(list)) yield return y;
            list.Stop();

            int candidates = _insts.Count;
            if (candidates < FewCandidates)
            {
                if (_retries < RetryLimit)
                {
                    _retries++;
                    RtModule.Log("[scene] map " + Map + ": only " + candidates + " candidates (still loading?): reading again in "
                                 + RetrySeconds.ToString("F0") + " s (" + _retries + " of " + RetryLimit + ")");
                    ClearLists();
                    RtSceneFilter.Reset();
                    RtAlbedo.Reset();
                    _retryAt = Time.realtimeSinceStartup + RetrySeconds;
                    _phase = Phase.Waiting;
                    Summary = Map + ": re-reading (" + _retries + "/" + RetryLimit + ")";
                    RtOverlayInfo.Scene = Summary;
                    yield break;
                }
                RtModule.Log("[scene] map " + Map + ": only " + candidates + " candidates after " + RetryLimit + " re-reads: no RT scene this raid");
                State = RtNative.SceneFailed;
                Summary = Map + ": no scene (" + candidates + " candidates)";
                RtOverlayInfo.Scene = Summary;
                ClearLists();
                _phase = Phase.GaveUp;
                yield break;
            }

            yield return null;   // every step starts in a fresh frame

            // the foliage step (opacity readbacks: mostly waiting for the GPU) runs beside the next steps, one step a frame at the
            // start of the frame; its results are needed only by the material rows
            _foliage = FoliageStep().GetEnumerator();
            var other = new StepClock("terrain");   // terrain prepare, albedo issue, RtSceneBegin, terrain meshes
            other.Start();
            RtTerrain.Prepare(terrainStep);
            other.Pause(null); yield return null; other.Resume(FoliageTick());   // the foliage step's first frame (its census + start)
            // The albedo issue (one unsliced ~4 ms item) in a frame without the foliage step: both in one frame measured
            // 19.5 ms ("section scene", terrain-step slow line "4.2 ms of work (budget 1 ms)")
            other.DueAt("foliage step"); other.Pause(null); yield return null; other.Resume();
            RtAlbedo.Issue();
            other.DueAt("albedo issue");
            float albedoAt = Time.realtimeSinceStartup;
            other.Pause(null); yield return null; other.Resume(FoliageTick());

            // hand-over begins: from here on native holds AddRef'd buffers until the build (or RtSceneBegin / RELEASE)
            // -3 = a build (an earlier raid's) is still in progress: retry next frame (bounded: 30 s)
            int rc = RtNative.RtSceneBegin();
            float beginAt = Time.realtimeSinceStartup;
            while (rc == -3 && Time.realtimeSinceStartup - beginAt < 30f) { other.Pause(null); yield return null; other.Resume(FoliageTick()); rc = RtNative.RtSceneBegin(); }
            _nativeTouched = true;
            if (rc < 0) { Fail("RtSceneBegin returned " + rc + (rc == -3 ? " (a build still running after 30 s)" : "")); yield break; }

            // terrain CPU meshes, 4 ms slices (RtTerrain.Next's contract)
            var slice = Stopwatch.StartNew();
            while (RtTerrain.Next(out float[] pos, out uint[] idx, out Matrix4x4 l2w, out int slot))
            {
                if (pos != null)
                {
                    int mi = RtNative.RtSceneAddCpuMesh(pos, pos.Length / 3, idx, idx.Length);
                    if (mi < 0) _cpuMeshFailed++;
                    else _terrainInsts.Add(new TerrainInst { Mesh = mi, Slot = slot, L2W = l2w });
                }
                if (slice.Elapsed.TotalMilliseconds >= Math.Min(TerrainSliceMs, other.Budget) || other.Due)
                { other.Pause(null); yield return null; other.Resume(FoliageTick()); slice.Reset(); slice.Start(); }
            }
            DynamicAddMeshes();                                    // proxy CPU meshes for dynamic objects
            other.Stop();
            double groundMs = other.WallMs;
            yield return null;

            // per unique mesh variant its layout and native buffers, each frame's slice handed over at once
            var ptr = new StepClock("pointers");
            ptr.Start(FoliageTick());
            _ptrSyncMs = _ptrFirstMs = 0; _ptrMeshes = _ptrFirstN = 0; _ptrFrameFirst = true;
            var meshBatch = new List<RtMeshDesc>();
            var subBatch = new List<RtSubmeshDesc>();
            var batchVariants = new List<int>();
            var ptrCache = new Dictionary<int, IntPtr[]>();
            for (int v = 0; v < _variants.Count; v++)
            {
                Describe(v, meshBatch, subBatch, batchVariants, ptrCache);
                if (ptr.Due && v + 1 < _variants.Count)
                {
                    if (!Flush(meshBatch, subBatch, batchVariants)) yield break;
                    ptr.Pause(_variants[v].Mesh);
                    yield return null;
                    ptr.Resume(FoliageTick());
                    _ptrFrameFirst = true;
                }
            }
            if (!Flush(meshBatch, subBatch, batchVariants)) yield break;
            ptrCache = null;
            ptr.Stop();
            _pointerFrames = ptr.Frames;

            // wait for the albedo readback (mean colour per slot), bounded by AlbedoTimeout, and for the foliage step
            var wait = Stopwatch.StartNew();
            bool albedoDone = false;
            while (true)
            {
                yield return null;
                FoliageTick();
                if (!albedoDone)
                {
                    if (RtAlbedo.Poll()) albedoDone = true;
                    else if (Time.realtimeSinceStartup - albedoAt > AlbedoTimeout) { RtAlbedo.Abandon(); albedoDone = true; }
                }
                if (albedoDone && _foliage == null) break;
            }
            double waitMs = wait.Elapsed.TotalMilliseconds;
            yield return null;   // the hand-over starts in a fresh frame

            // materials (per instance: one row per final kept submesh, deduplicated by variant x material run) and instances,
            // sliced; the native calls follow in one frame
            var hand = new StepClock("hand-over");
            hand.Start();
            var mats = new List<RtMaterialDesc>(4096);
            var runFirst = new Dictionary<long, int>();
            var inst = new RtInstanceDesc[_insts.Count + _terrainInsts.Count];
            int ni = 0;
            for (int i = 0; i < _insts.Count; i++)
            {
                Inst it = _insts[i];
                Variant va = _variants[it.Variant];
                if (va.Native < 0) { _instDropped++; continue; }
                long key = ((long)it.Variant << 32) | (uint)it.Run;
                if (!runFirst.TryGetValue(key, out int first))
                {
                    first = mats.Count;
                    int[] run = _runs[it.Run];
                    uint shadowOnly = _runShadowOnly[it.Run] ? RtNative.MatShadowOnly : 0u;
                    for (int k = 0; k < run.Length; k++)
                        if (va.Final[k])
                        {
                            GlowRow(mats.Count, run[k], it.Run, va.Flags[k]); SpecRow(mats.Count, run[k]);
                            RtMaterialDesc d = (va.Flags[k] & RtNative.SubGlass) != 0 ? RtGlass.RowFor(RtAlbedo.Desc(run[k]), va.Flags[k], run[k]) : RtAlbedo.Desc(run[k]);   // 1.4: RowFor (the glass row by albedo slot: material coverage)   // glass submeshes get a glass material row
                            d.flags |= shadowOnly;
                            mats.Add(d);
                        }
                    runFirst[key] = first;
                }
                OnInstanceRow(i, ni);                              // dynamic-object bookkeeping
                RtGlass.OnRow(i, ni);                              // broken-window bookkeeping
                uint mk = it.Mask; RtHideout.OnRow(i, ni, ref mk);  // hideout parts whose level is off now: mask 0
                inst[ni++] = Instance(it.L2W, va.Native, first, mk, 0u);
                if ((i & 255) == 255 && hand.Due) { hand.Pause(null); yield return null; hand.Resume(); }
            }
            for (int i = 0; i < _terrainInsts.Count; i++)
            {
                TerrainInst t = _terrainInsts[i];
                int first = mats.Count;
                mats.Add(RtAlbedo.Desc(t.Slot));
                inst[ni++] = Instance(t.L2W, t.Mesh, first, RtNative.MaskWorld, RtNative.InstCullBack);
            }
            DynamicAppend(ref inst, ref ni, mats);                 // proxy pool for dynamic objects
            // the native hand-over: each call in a frame of its own, the instances in batches (one frame took 23 ms otherwise)
            hand.Pause(null); yield return null; hand.Resume();
            RtMaterialDesc[] matArr = mats.ToArray();
            if (matArr.Length > 0 && (rc = RtNative.RtSceneAddMaterials(matArr, matArr.Length)) < 0) { Fail("RtSceneAddMaterials returned " + rc); yield break; }
            int firstRow = matArr.Length > 0 ? rc : 0;              // rc = first global material row
            hand.Pause(null); yield return null; hand.Resume();
            GlowRowsAdded(firstRow);
            hand.Pause(null); yield return null; hand.Resume();
            SpecRowsAdded(firstRow);
            hand.Pause(null); yield return null; hand.Resume();
            if (ni == 0) { Fail("no instances left after the pointer pass"); yield break; }
            int firstInst = -1;
            var batch = new RtInstanceDesc[Math.Min(ni, InstanceBatch)];
            for (int from = 0; from < ni; from += InstanceBatch)
            {
                int count = Math.Min(InstanceBatch, ni - from);
                Array.Copy(inst, from, batch, 0, count);
                if ((rc = RtNative.RtSceneAddInstances(batch, count)) < 0) { Fail("RtSceneAddInstances returned " + rc); yield break; }
                if (firstInst < 0) firstInst = rc;
                else if (rc != firstInst + from) { Fail("RtSceneAddInstances appended at " + rc + ", expected " + (firstInst + from)); yield break; }
                if (from + count < ni && hand.Due) { hand.Pause(null); yield return null; hand.Resume(); }
            }
            batch = null;
            hand.Pause(null); yield return null; hand.Resume();
            OnInstancesAdded(firstInst);                           // first global instance index
            hand.Pause(null); yield return null; hand.Resume();
            RtGlass.OnInstancesAdded(firstInst);
            RtHideout.OnInstancesAdded(firstInst);                 // hideout
            if ((rc = RtNative.RtSceneCommit()) != 0) { Fail("RtSceneCommit returned " + rc); yield break; }
            hand.Pause(null); yield return null; hand.Resume();

            // VRAM guard (decided here, native only logs): used + estimate vs the DXGI budget
            string vram = VramGuard(ni, _estTriangles + RtTerrain.Triangles, out bool refuse);
            if (refuse) { Fail(vram + " - \"VRAM guard\" is Refuse"); yield break; }
            bool budgetRefuse = false; SceneBudgetReport(ni, _estTriangles + RtTerrain.Triangles, ref budgetRefuse);
            if (budgetRefuse) { Fail("not enough free video memory for ray tracing this raid (card under 16 GB; see the notice)"); yield break; }
            hand.Pause(null); yield return null; hand.Resume();

            // the build itself is native: one render event, behind the loading screen when we are in time
            _issuedInLoading = !RaidStarted();
            RtHost.Issue(RtNative.EventBuildScene, IntPtr.Zero);
            _handedAt = Time.realtimeSinceStartup;
            State = RtNative.ScenePending;
            hand.Pause(null); yield return null; hand.Resume();
            Camera cam = Camera.main;
            if (cam != null) RtFrame.LoadPrewarm(cam);   // at the size the raid renders at (the game's pending SSAA ratio), not the camera's size now
            // A Fika client can have no main camera at the first hand-over; this was then skipped silently and the first raid frame's
            // camera size (the screen, SSAA ratio still pending) was prewarmed by RtFrame.TickGuarded; that path now waits for the size
            else RtModule.Log("[frame] raid-load prewarm: no main camera yet; the prepared " + RtFrame.W + "x" + RtFrame.H + " stays (the first raid frame checks the game's pending render size)");
            hand.Stop();
            yield return null;   // the read's log lines in a frame of their own

            int meshesIn = 0, geoms = 0;
            foreach (Variant va in _variants) if (va.Native >= 0) { meshesIn++; foreach (bool f in va.Final) if (f) geoms++; }
            Summary0 = ni + " instances, " + meshesIn + " meshes + " + _terrainInsts.Count + " terrain tiles, " + geoms + " geometries";
            if (vram.Contains("OVER BUDGET")) Summary0 += ", VRAM OVER BUDGET";
            Summary = Map + ": building, " + Summary0;
            RtOverlayInfo.Scene = Summary;
            RtModule.Log("[scene] map " + Map + ": " + candidates + " candidates, built " + (_issuedInLoading ? "in loading" : "in raid")
                         + " (read " + (Time.realtimeSinceStartup - t0).ToString("F1") + " s wall, list " + list.WallMs.ToString("F0") + " ms, terrain "
                         + groundMs.ToString("F0") + " ms, pointers " + ptr.WallMs.ToString("F0") + " ms over " + _pointerFrames + " frames)");
            RtModule.Log("[scene] read steps (budget " + SliceLoadingMs.ToString("F0") + " ms a frame behind the loading screen, " + SliceRaidMs.ToString("F0")
                         + " ms in the raid): " + list.Text() + "; " + other.Text() + "; " + ptr.Text() + "; albedo and foliage wait "
                         + waitMs.ToString("F0") + " ms; " + hand.Text() + "; foliage step beside them " + _foliageWallMs.ToString("F0") + " ms wall ("
                         + _foliageWorkMs.ToString("F0") + " ms work); walk " + _walkNodes + " nodes (" + _walkSplit + " split, " + _walkProbed + " counted); render-thread syncs: "
                         + _ptrMeshes + " meshes (2 pointer calls each), " + _ptrSyncMs.ToString("F0") + " ms in all, first call of a frame "
                         + (_ptrFirstN > 0 ? (_ptrFirstMs / _ptrFirstN).ToString("F2") : "-") + " ms on average, the others "
                         + (_ptrMeshes > _ptrFirstN ? ((_ptrSyncMs - _ptrFirstMs) / (_ptrMeshes - _ptrFirstN)).ToString("F3") : "-") + " ms");
            if (vram.Length > 0) RtModule.Log("[scene] " + vram);
            RtModule.Log("[scene] handed over: " + Summary0 + ", " + matArr.Length + " material rows (" + RtAlbedo.Slots + " albedo slots from "
                         + RtAlbedo.Textures + " textures via " + RtAlbedo.How + ", " + RtAlbedo.BlackTints + " black tints read as white, "
                         + RtAlbedo.Fallbacks + " grey fallbacks); " + _instDropped + " instances of skipped meshes dropped");
            RtModule.Log("[scene] sources: " + _lodGroups + " LOD groups (" + _lodRenderers + " LOD0 renderers), " + _renderersSeen + " renderers tested; kept "
                         + RtSceneFilter.KeptSubs + " submeshes (" + RtSceneFilter.KeptAlphaSubs + " alpha-tested -> non-opaque), "
                         + RtSceneFilter.KeptUntextured + " renderers with untextured-but-drawn parts, " + RtSceneFilter.KeptCulledNow
                         + " switched off by the game's culling right now, " + RtSceneFilter.KeptHighPoly + " HighPolyCollider, " + RtSceneFilter.KeptCullLayer
                         + " CullingMask (" + RtSceneFilter.KeptSunless + " no-sun instances), " + RtSceneFilter.KeptSkyLayer + " Sky, " + RtSceneFilter.KeptFixtures
                         + " lamp fixtures (mask 0x02; " + RtSceneFilter.KeptHousings + " found by the light inside); "
                         + RtSceneFilter.CullingSources + " culling lists, " + RtSceneFilter.Doors + " doors (" + RtSceneFilter.DoorParts + " parts, frozen as loaded)");
            RtModule.Log("[scene] skipped: " + RtSceneFilter.SkipText() + (_subNotTriangles > 0 ? ", SubNotTriangles " + _subNotTriangles : "")
                         + (_cpuMeshFailed > 0 ? ", terrain tiles refused " + _cpuMeshFailed : ""));
            RtModule.Log("[scene] shadow proxies (ShadowsOnly renderers, kept textured): " + RtSceneFilter.KeptShadowsOnly + " instances; "
                         + (_shadowOnlyRows ? _shadowOnlyInst + " with shadow-only material rows (sun and lamp shadows only, no GI / AO / reflection hits)"
                                            : "drawn as normal surfaces (" + (RtSceneConfig.ShadowOnlyRows ? "ToastRT.dll has no \"" + RtNative.FeatureShadowOnlyRows + "\"" : "setting off") + ")"));
            RtModule.Log("[scene] terrain: " + RtTerrain.Terrains + " terrains, " + _terrainInsts.Count + " tiles (" + RtTerrain.EmptyTiles + " all holes), "
                         + RtTerrain.Triangles + " triangles, " + RtTerrain.HoleCells + " hole cells" + (RtTerrain.Detail.Length > 0 ? " [" + RtTerrain.Detail + "]" : ""));
            RtModule.Log("[glass] " + RtGlass.SceneLine());
            if (RtSceneFilter.Skips[(int)RtSkip.MergedCopy] > 0)
                RtModule.Log("[scene] " + RtSceneFilter.Skips[(int)RtSkip.MergedCopy] + " merged copies made by the ToastMerge mod left out (their originals are in)");

            // never keep the map's meshes / materials reachable from a static field after the hand-over
            ClearLists();
            RtAlbedo.Reset();
            RtTerrain.Reset();
            _phase = Phase.Built;
            if (_rebuildQueued) { _rebuildQueued = false; RtHideout.RequestRebuild("a change during the read", RtHideout.RebuildDelay); }   // hideout
        }

        // ------------------------------------------------------------------ the foliage step beside the hand-over steps
        private static IEnumerator _foliage;
        private static double _foliageWorkMs, _foliageWallMs;
        private static Stopwatch _foliageWall;

        /// One step of the foliage enumerator (its own slice is 4 ms); returns the milliseconds it took (the caller's frame budget
        /// shrinks by that).
        private static double FoliageTick()
        {
            if (_foliage == null) return 0;
            if (_foliageWall == null) { _foliageWall = Stopwatch.StartNew(); _foliageWorkMs = 0; }
            long t = Stopwatch.GetTimestamp();
            bool more;
            try { more = _foliage.MoveNext(); }
            catch (Exception e) { more = false; RtModule.Log("[foliage] step failed: " + e.Message); }
            double ms = (Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency;
            _foliageWorkMs += ms;
            if (!more)
            {
                _foliage = null;
                _foliageWallMs = _foliageWall.Elapsed.TotalMilliseconds;
                _foliageWall = null;
            }
            return ms;
        }

        // ------------------------------------------------------------------ map-loaded hook
        private static int _mapLoads, _mapLoadsAtWorld, _seasonInits, _seasonInitsAtWorld, _seasonFixes, _seasonFixesAtWorld, _seasonFixesRead;
        private static float _mapLoadedAt, _seasonAt, _seasonFixAt;
        internal const float SeasonWaitSeconds = 3f;
        private static bool _readHooked, _seasonHooked;

        /// Postfix on AmbientLight.RuntimeOptimizePrepare (static, called once per raid load right after every map scene is active
        /// and the baked occlusion is initialised): the read may start without the settle wait. Installed
        /// from RtModule's patch list.
        internal static void InstallReadTrigger(Harmony h, Action<string> warn)
        {
            try
            {
                MethodBase m = AccessTools.DeclaredMethod(typeof(AmbientLight), nameof(AmbientLight.RuntimeOptimizePrepare));
                if (m == null) throw new MissingMethodException("AmbientLight.RuntimeOptimizePrepare");
                h.Patch(m, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtScene), nameof(MapLoadedPostfix))));
                _readHooked = true;
            }
            catch (Exception e) { warn?.Invoke("[scene] map-loaded hook not installed (" + e.Message + "): the map read waits " + SettleSeconds.ToString("F0") + " s as before"); }
            // the game's season report (Seasons.OnInitialized, raised at the end of SeasonsController.Run, after the season's terrain
            // and material swap of LocalGame / NetworkGame): the early read waits for it
            try
            {
                MethodBase f = AccessTools.DeclaredMethod(typeof(global::SeasonsMaterialsFixer), nameof(global::SeasonsMaterialsFixer.FixMaterials));
                if (f == null) throw new MissingMethodException("SeasonsMaterialsFixer.FixMaterials");
                h.Patch(f, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtScene), nameof(SeasonFixPostfix))));
            }
            catch (Exception e) { warn?.Invoke("[scene] season material hook not installed (" + e.Message + "): a season applied after the read is not checked"); }
            try { global::Seasons.OnInitialized += SeasonInitialized; _seasonHooked = true; }
            catch (Exception e) { warn?.Invoke("[scene] season report not subscribed (" + e.Message + "): the early map read waits for the LocationId"); }
        }

        private static void MapLoadedPostfix()
        {
            try { _mapLoads++; _mapLoadedAt = Time.realtimeSinceStartup; } catch (Exception) { }
        }

        private static void SeasonFixPostfix()
        {
            try { _seasonFixes++; _seasonFixAt = Time.realtimeSinceStartup; } catch (Exception) { }
        }

        private static void SeasonInitialized(global::ISeasonsController c)
        {
            try { _seasonInits++; _seasonAt = Time.realtimeSinceStartup; } catch (Exception) { }
        }

        // ------------------------------------------------------------------ the source listing
        /// Walk: a subtree is read with one GetComponentsInChildren per type when it holds at most LeafTransforms transforms (a
        /// scene root's count is exact: Transform.hierarchyCount; below a root it is estimated) and at most SplitChildren direct
        /// children; a bigger node is read child by child. The four type reads of a subtree are separate steps (a frame may end
        /// between them), so an underestimated subtree spreads over up to four frames. test/ReadTimingTest.cs replays the rule.
        internal const int LeafTransforms = 800, SplitChildren = 64, ChainLook = 8;
        /// How many items of a long inner loop run between two budget checks (powers of two): a split node's children, the census
        /// behaviours, one occlusion group's renderers, one LOD group's renderers, the renderers no LOD group manages.
        // Finer chunks (coarser ones left 16-27 ms frames ending at tree02 / pine02 LOD groups, the SBG_Full_art / SBG_trees
        // occlusion groups and two doors); a check is one Stopwatch read (~30 ns), a Consider 5-60 us
        internal const int ChunkChildren = 8, ChunkBehaviours = 8, ChunkOcclusion = 64, ChunkLod = 1, ChunkRenderers = 4;
        internal static bool SplitNode(int est, int childCount) => childCount > 0 && (est > LeafTransforms || childCount > SplitChildren);

        /// A child's weight for the estimate: the transforms it surely holds - itself, a chain of single children below it (followed
        /// up to ChainLook steps: a wrapper object around a big group must not look small) and the direct children of the node the
        /// chain ends at. Pure.
        internal static int ChildWeight(int chainSteps, int branchChildren) => 1 + chainSteps + branchChildren;

        /// The estimates of a split node's children (the node itself excluded): est - 1 shared in proportion to the children's
        /// weights (ChildWeight), never less than the weight itself. Pure.
        internal static void ChildEstimates(int est, int[] weights, int n, int[] into)
        {
            long sum = 0;
            for (int i = 0; i < n; i++) sum += Math.Max(1, weights[i]);
            long rest = Math.Max((long)est - 1, n);
            for (int i = 0; i < n; i++)
            {
                long w = Math.Max(1, weights[i]);
                long share = sum > 0 ? rest * w / sum : 1;
                into[i] = (int)Math.Min(int.MaxValue, Math.Max(share, w));
            }
        }

        private struct WalkItem { internal Transform T; internal int Est; }
        private static readonly List<Transform> _probe = new List<Transform>(1024);
        private static int _walkProbed;

        /// The transforms of t's subtree, counted up to limit (limit + 1 = "more"): depth first, stopping as soon as the counted
        /// nodes plus the nodes waiting on the stack pass the limit. At most limit + 1 nodes are visited.
        private static int CountUpTo(Transform t, int limit, List<Transform> st)
        {
            st.Clear(); st.Add(t);
            int n = 0;
            while (st.Count > 0)
            {
                Transform x = st[st.Count - 1];
                st.RemoveAt(st.Count - 1);
                n++;
                int cc = x != null ? x.childCount : 0;
                if (n + st.Count + cc > limit) { st.Clear(); return limit + 1; }
                for (int i = 0; i < cc; i++) st.Add(x.GetChild(i));
            }
            return n;
        }

        /// A leaf candidate's estimate after the bounded count: the exact size when it fits a leaf, else at least one over the
        /// leaf size (the node is split; its children share the larger of the two). Pure.
        internal static int ProbeEst(int est, int counted) => counted > LeafTransforms ? Math.Max(est, counted) : counted;
        private static double _leafMsPerTransform = LeafMsStart;
        internal const double LeafMsStart = 0.0005;   // 0.5 us per transform for the four reads (measured: walk 174 ms on Customs)

        /// The walk's running cost per estimated transform of a subtree read (for the yield-before test). The estimate is a lower
        /// bound of the subtree's size, so the measured cost per estimated transform errs high (safe). Pure.
        internal static double LeafCost(double prev, double ms, int est)
        {
            if (est <= 0 || !(ms >= 0)) return prev;
            double c = ms / est;
            return c > prev ? 0.5 * (prev + c) : 0.9 * prev + 0.1 * c;   // up fast, down slowly
        }
        private static int _walkNodes, _walkSplit;

        // census results other parts take later (the read's walk replaces their whole-scene searches)
        private static List<VolumetricLight> _censusVLights;

        /// Everything the read lists before the candidate check, as frame steps of Run (yield null = continue next frame):
        ///   1. one walk of every loaded scene's roots (inactive objects included; no asset objects, no other scenes' prefabs, a fixed
        ///      per-scene depth-first order) collecting MeshRenderers, LODGroups, Lights and MonoBehaviours;
        ///   2. the census: culling lists, occlusion groups, lamps, lights, windows, doors, split roads, stand-ins (RtSceneFilter.Note*);
        ///      the lamp set goes to RtLamps, the driven-emission set to RtGlow, the door roots and character parts to
        ///      RtScene.Dynamic.cs, the volumetric lights to RtShafts (VolumetricLightsNow): no whole-scene search in any of them;
        ///   3. every LOD group at its chosen level (0, or 1 when the scene budget swaps it), the foliage LOD decided per group;
        ///   4. every MeshRenderer that no LOD group manages.
        /// Every phase runs on the step clock: SliceBudget of work a frame.
        private static IEnumerable CollectSources(StepClock clk)
        {
            FoliageReset();
            FoliageListingBegin();
            _walkNodes = _walkSplit = _walkProbed = 0;
            _leafMsPerTransform = LeafMsStart;
            if (_isHideout) RtHideout.BeginRead();   // the switchable roots, before any presence test

            // ---- 1. the walk
            var renderers = new List<MeshRenderer>(65536);
            var groups = new List<LODGroup>(16384);
            var lights = new List<Light>(4096);
            var behaviours = new List<MonoBehaviour>(65536);
            var stack = new List<WalkItem>(4096);
            var roots = new List<GameObject>();
            var order = new List<WalkItem>();
            int scenes = 0;
            for (int s = 0; s < SceneManager.sceneCount; s++)
            {
                Scene sc = SceneManager.GetSceneAt(s);
                if (!sc.IsValid() || !sc.isLoaded) continue;
                scenes++;
                roots.Clear();
                sc.GetRootGameObjects(roots);
                for (int i = 0; i < roots.Count; i++)
                    if (roots[i] != null) { Transform rt = roots[i].transform; order.Add(new WalkItem { T = rt, Est = Math.Max(1, rt.hierarchyCount) }); }
            }
            for (int i = order.Count - 1; i >= 0; i--) stack.Add(order[i]);   // popped in scene / root order
            order = null;
            var tR = new List<MeshRenderer>(); var tG = new List<LODGroup>(); var tL = new List<Light>(); var tB = new List<MonoBehaviour>();
            var kids = new List<Transform>(); int[] kidWeight = new int[256], kidEst = new int[256];
            while (stack.Count > 0)
            {
                WalkItem it = stack[stack.Count - 1];
                stack.RemoveAt(stack.Count - 1);
                Transform t = it.T;
                if (t == null) continue;
                _walkNodes++;
                int cc = t.childCount;
                // Below a scene root the subtree size is only estimated; a subtree read as one leaf that is much
                // bigger than its estimate made the GARLANDS stretch (6.6-6.9 ms in one GetComponentsInChildren, 16-17 ms
                // frames, NewYear_Event/GARLANDS holds ~18,500 renderers). A bounded count (at most LeafTransforms + 1 transforms,
                // stopping as soon as the known lower bound is over) decides: exact size for a leaf, a split when it is bigger.
                if (cc > 0 && !SplitNode(it.Est, cc)) { it.Est = ProbeEst(it.Est, CountUpTo(t, LeafTransforms, _probe)); _walkProbed++; }
                if (SplitNode(it.Est, cc))
                {
                    _walkSplit++;
                    GameObject g = t.gameObject;
                    g.GetComponents(tR); renderers.AddRange(tR);
                    g.GetComponents(tG); groups.AddRange(tG);
                    g.GetComponents(tL); lights.AddRange(tL);
                    g.GetComponents(tB); behaviours.AddRange(tB);
                    if (kidWeight.Length < cc) { kidWeight = new int[cc * 2]; kidEst = new int[cc * 2]; }
                    kids.Clear();
                    // the children and their weights, resumable: a node with thousands of children (garlands, prop sets)
                    // spreads over frames; nothing else is walked until its children are pushed
                    for (int c = 0; c < cc; c++)
                    {
                        Transform k = t.GetChild(c);
                        kids.Add(k);
                        int steps = 0;
                        Transform x = k;
                        while (x != null && x.childCount == 1 && steps < ChainLook) { x = x.GetChild(0); steps++; }
                        kidWeight[c] = ChildWeight(steps, x != null ? x.childCount : 0);
                        if ((c & (ChunkChildren - 1)) == ChunkChildren - 1 && clk.DueAt("walk: children of a split node")) { clk.Pause(t); yield return null; clk.Resume(); if (t == null) break; }
                    }
                    int n = kids.Count;
                    ChildEstimates(it.Est, kidWeight, n, kidEst);
                    for (int c = n - 1; c >= 0; c--) stack.Add(new WalkItem { T = kids[c], Est = kidEst[c] });   // depth first, child order
                    kids.Clear();
                }
                else
                {
                    // a subtree read that would not fit in what is left of this frame starts in the next one (its cost predicted
                    // from the estimate and the cost per transform measured so far in this read)
                    if (clk.FrameMs > 0.5 && clk.FrameMs + it.Est * _leafMsPerTransform > clk.Budget) { clk.Pause(t); yield return null; clk.Resume(); if (t == null) continue; }
                    // the four type reads of the subtree; a frame may end between them (an underestimated subtree spreads out)
                    long l0 = Stopwatch.GetTimestamp();
                    t.GetComponentsInChildren(true, tR); renderers.AddRange(tR);
                    long l1 = Stopwatch.GetTimestamp();
                    if (clk.DueAt("walk: subtree MeshRenderers")) { clk.Pause(t); yield return null; clk.Resume(); if (t == null) continue; }
                    long l2 = Stopwatch.GetTimestamp();
                    t.GetComponentsInChildren(true, tG); groups.AddRange(tG);
                    long l3 = Stopwatch.GetTimestamp();
                    if (clk.DueAt("walk: subtree LODGroups")) { clk.Pause(t); yield return null; clk.Resume(); if (t == null) continue; }
                    long l4 = Stopwatch.GetTimestamp();
                    t.GetComponentsInChildren(true, tL); lights.AddRange(tL);
                    long l5 = Stopwatch.GetTimestamp();
                    if (clk.DueAt("walk: subtree Lights")) { clk.Pause(t); yield return null; clk.Resume(); if (t == null) continue; }
                    long l6 = Stopwatch.GetTimestamp();
                    t.GetComponentsInChildren(true, tB); behaviours.AddRange(tB);
                    long l7 = Stopwatch.GetTimestamp();
                    double ms = ((l1 - l0) + (l3 - l2) + (l5 - l4) + (l7 - l6)) * 1000.0 / Stopwatch.Frequency;
                    _leafMsPerTransform = LeafCost(_leafMsPerTransform, ms, it.Est);
                }
                if (clk.DueAt("walk: node done (subtree MonoBehaviours / split node)")) { clk.Pause(t); yield return null; clk.Resume(); }
            }
            stack = null; kids = null; tR = null; tG = null; tL = null; tB = null;
            double walkMs = clk.WorkMs + clk.FrameMs;

            // ---- 2. the census (culling lists first: the light census asks them)
            var lamps = new List<EFT.Interactive.LampController>(); var lampGroups = new List<ControlledLampGroup>();
            var baseLights = new List<BaseLight>(); var adv = new List<AdvancedLight>();
            var flickers = new List<EFT.Visual.EmissionFlicker>(); var ambients = new List<AmbientLight>();
            var wios = new List<EFT.Interactive.WorldInteractiveObject>(); var chars = new List<MonoBehaviour>();
            var vlights = new List<VolumetricLight>();
            var occlusion = new List<Koenigz.PerfectCulling.EFT.PerfectCullingCrossSceneGroup>();
            var later = new List<MonoBehaviour>();
            for (int i = 0; i < behaviours.Count; i++)
            {
                MonoBehaviour b = behaviours[i];
                switch (b)
                {
                    case null: break;
                    case CullingObject co: RtSceneFilter.NoteCuller(co, co._gameObjectsToTurnOff, co._componentsToTurnOff, null); break;
                    case DisablerCullingObject dco: RtSceneFilter.NoteCuller(dco, dco._gameObjectsToTurnOff, dco._componentsToTurnOff, dco._compsToTurnOffWhoIgnoreInversedColliders); break;
                    case Koenigz.PerfectCulling.EFT.PerfectCullingCrossSceneGroup pg: occlusion.Add(pg); break;   // its renderers below, resumable
                    case EFT.Interactive.LampController lc: lamps.Add(lc); later.Add(b); break;
                    case ControlledLampGroup cg: lampGroups.Add(cg); break;
                    case BaseLight bl: baseLights.Add(bl); later.Add(b); break;
                    case AdvancedLight al: adv.Add(al); break;
                    case EFT.Interactive.Door d: later.Add(b); wios.Add(d); break;
                    case EFT.Interactive.WorldInteractiveObject wio: wios.Add(wio); break;
                    case Player _: case EFT.Interactive.Corpse _: chars.Add(b); break;
                    case EFT.Visual.EmissionFlicker ef: flickers.Add(ef); break;
                    case VolumetricLight vl: vlights.Add(vl); break;
                    case AmbientLight am: ambients.Add(am); break;
                    case EFT.Interactive.WindowBreaker _: case RoadSplineGenerator _:
                    case Koenigz.PerfectCulling.EFT.ScreenDistanceSwitcher _: case TerrainLod _: case Koenigz.PerfectCulling.EFT.SharedOccluder _:
                    case EFT.Impostors.AmplifyImpostorsArrayElement _:
                        later.Add(b); break;
                }
                if ((i & (ChunkBehaviours - 1)) == ChunkBehaviours - 1 && clk.DueAt("census: behaviour types")) { clk.Pause(b); yield return null; clk.Resume(); }
            }
            behaviours = null;
            // baked-occlusion groups: up to tens of thousands of renderers each (one group was a 9-20 ms step unsliced),
            // read with the frame budget checked inside a group
            for (int gi = 0; gi < occlusion.Count; gi++)
            {
                Koenigz.PerfectCulling.EFT.PerfectCullingCrossSceneGroup pg = occlusion[gi];
                if (pg == null) continue;
                Koenigz.PerfectCulling.PerfectCullingBakeGroup[] bgs = pg.bakeGroups;
                if (bgs == null) continue;
                RtSceneFilter.NoteOcclusionGroupBegin();
                for (int bi = 0; bi < bgs.Length; bi++)
                {
                    Renderer[] rs = bgs[bi] != null ? bgs[bi].renderers : null;
                    if (rs == null) continue;
                    for (int k = 0; k < rs.Length; k++)
                    {
                        RtSceneFilter.NoteOcclusionRenderer(rs[k]);
                        if ((k & (ChunkOcclusion - 1)) == ChunkOcclusion - 1 && clk.DueAt("census: occlusion renderers")) { clk.Pause(pg); yield return null; clk.Resume(); }
                    }
                }
                if (clk.DueAt("census: occlusion group done")) { clk.Pause(pg); yield return null; clk.Resume(); }
            }
            occlusion = null;
            for (int i = 0; i < later.Count; i++)
            {
                switch (later[i])
                {
                    case EFT.Interactive.LampController lc: RtSceneFilter.NoteLampController(lc); break;
                    case BaseLight bl: RtSceneFilter.NoteBaseLight(bl); break;
                    case EFT.Interactive.WindowBreaker wb: RtSceneFilter.NoteWindow(wb); break;
                    case EFT.Interactive.Door d: RtSceneFilter.NoteDoor(d); break;
                    case RoadSplineGenerator rg: RtSceneFilter.NoteRoad(rg); break;
                    case Koenigz.PerfectCulling.EFT.ScreenDistanceSwitcher sd: RtSceneFilter.NoteSwitcher(sd); break;
                    case TerrainLod tl: RtSceneFilter.NoteTerrainCopy(tl); break;
                    case Koenigz.PerfectCulling.EFT.SharedOccluder so: RtSceneFilter.NoteOccluderProxy(so); break;
                    case EFT.Impostors.AmplifyImpostorsArrayElement ie: RtSceneFilter.NoteImpostor(ie); break;
                }
                if (clk.DueAt("census: notes")) { clk.Pause(later[i]); yield return null; clk.Resume(); }
            }
            later = null;
            for (int i = 0; i < lights.Count; i++)
            {
                RtSceneFilter.NoteLight(lights[i]);
                if ((i & 63) == 63 && clk.DueAt("census: lights")) { clk.Pause(lights[i]); yield return null; clk.Resume(); }
            }
            RtSceneFilter.EndCensus();
            RtLamps.ReceiveCensus(lamps.ToArray(), lampGroups.ToArray(), lights.ToArray(), baseLights.ToArray(), adv.ToArray(), ambients.ToArray(),
                               RtSceneFilter.CullListObjects, RtSceneFilter.DisabledByList, RtSceneFilter.OcclusionManaged);
            RtGlow.ReceiveDriven(lamps, lampGroups, flickers);   // 1.4: the driven-emission set from the census (no search)
            _censusVLights = vlights;
            string handed = lamps.Count + " LampControllers + " + lampGroups.Count + " ControlledLampGroups + " + flickers.Count + " EmissionFlickers (glow: driven emission), "
                            + vlights.Count + " VolumetricLights (light shafts census), " + ambients.Count + " AmbientLights (lamps: indoor factor), ";
            lamps = null; lampGroups = null; lights = null; baseLights = null; adv = null; flickers = null; ambients = null; vlights = null;
            // door roots (innermost WorldInteractiveObject of each MeshRenderer) and the parts of characters on the map, sliced
            foreach (object y in DynamicCensus(wios, chars, clk)) yield return y;
            RtModule.Log("[scene] census hand-out (instead of whole-scene searches): " + handed + wios.Count + " WorldInteractiveObjects -> "
                         + DynamicRootCount + " door roots over " + DynamicPartCount + " MeshRenderers (dynamic), " + chars.Count
                         + " players / bodies on the map -> " + DynamicCharPartCount + " MeshRenderers kept out of the static scene");
            wios = null; chars = null;
            LogCensus(scenes, renderers.Count, groups.Count, walkMs, clk.WorkMs + clk.FrameMs);
            clk.DueAt("census hand-out and log"); clk.Pause(null); yield return null; clk.Resume();   // the LOD groups start in a fresh frame

            // ---- 3. LOD groups: the chosen level of each, considered once per renderer; every level's renderers are LOD-managed
            var managed = new HashSet<int>();
            var seen = new HashSet<int>();
            bool foliageLod = RtFoliageConfig.FoliageLod == null || RtFoliageConfig.FoliageLod.Value == 1;
            for (int gi = 0; gi < groups.Count; gi++)
            {
                LODGroup g = groups[gi];
                if (g == null) continue;
                LOD[] lods = g.GetLODs();
                if (lods == null || lods.Length == 0) continue;
                _lodGroups++;
                AddLodMembers(lods, managed);
                int level = 0;
                BudgetLodLevel(g, lods, ref level);
                if (level < 0 || level >= lods.Length) level = 0;
                // trees: when this group can swap to a mesh LOD1, its LOD0 foliage is held back and the LOD1 meshes go in instead
                bool swap = foliageLod && level == 0 && lods.Length >= 2 && lods[0].renderers != null && lods[1].renderers != null && HasMeshRenderer(lods[1].renderers);
                FoliageGroupBegin(swap);
                Renderer[] chosen = lods[level].renderers;
                if (chosen != null)
                    for (int k = 0; k < chosen.Length; k++)
                    {
                        if (!(chosen[k] is MeshRenderer mr) || mr == null) continue;
                        if (!seen.Add(mr.GetInstanceID())) { FoliageSeenAgain(mr); continue; }
                        _lodRenderers++;
                        Consider(mr);
                        // a building's LOD group can hold hundreds of renderers (one was an 18 ms step unsliced): the
                        // budget is checked inside the group; the group's foliage state waits across the frame boundary
                        if ((k & (ChunkLod - 1)) == ChunkLod - 1 && clk.DueAt("LOD groups: renderer considered")) { clk.Pause(g); yield return null; clk.Resume(); }
                    }
                if (FoliageGroupEnd())
                {
                    Renderer[] lod1 = lods[1].renderers;
                    for (int k = 0; k < lod1.Length; k++)
                    {
                        if (lod1[k] is MeshRenderer mr1 && mr1 != null && seen.Add(mr1.GetInstanceID())) ConsiderLod1(mr1);
                        if ((k & (ChunkLod - 1)) == ChunkLod - 1 && clk.DueAt("LOD groups: LOD1 renderer considered")) { clk.Pause(g); yield return null; clk.Resume(); }
                    }
                }
                if (clk.DueAt("LOD groups: group done")) { clk.Pause(g); yield return null; clk.Resume(); }
            }
            groups = null; seen = null;

            // ---- 4. every other MeshRenderer (SkinnedMeshRenderers are never listed: RtSkin / RtDynamic)
            for (int i = 0; i < renderers.Count; i++)
            {
                MeshRenderer r = renderers[i];
                if (r != null && !managed.Contains(r.GetInstanceID())) Consider(r);
                if ((i & (ChunkRenderers - 1)) == ChunkRenderers - 1 && clk.DueAt("renderers: considered")) { clk.Pause(r); yield return null; clk.Resume(); }
            }
            _curMesh = null;
            RtSceneFilter.EndListing();
        }

        /// RtShafts' census (first frame with the FPS renderer): every VolumetricLight the read's walk found (map scenes, inactive
        /// included) plus those under the players alive now (their weapon lights and held devices came after the read); null when
        /// the read handed none over (the caller then searches). Taken once: the list is dropped.
        internal static VolumetricLight[] VolumetricLightsNow()
        {
            List<VolumetricLight> l = _censusVLights;
            _censusVLights = null;
            if (l == null) return null;
            try
            {
                GameWorld w = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
                List<Player> ps = w != null ? w.AllAlivePlayersList : null;
                if (ps != null && ps.Count > 0)
                {
                    var have = new HashSet<int>();
                    for (int i = 0; i < l.Count; i++) if (l[i] != null) have.Add(l[i].GetInstanceID());
                    var tmp = new List<VolumetricLight>();
                    for (int i = 0; i < ps.Count; i++)
                    {
                        if (ps[i] == null) continue;
                        ps[i].GetComponentsInChildren(true, tmp);
                        for (int k = 0; k < tmp.Count; k++) if (tmp[k] != null && have.Add(tmp[k].GetInstanceID())) l.Add(tmp[k]);
                    }
                }
            }
            catch (Exception) { }
            return l.ToArray();
        }

        /// Every renderer of every level of an LOD group is LOD-managed: the group, not the renderer, decides what is drawn.
        private static void AddLodMembers(LOD[] tiers, HashSet<int> into)
        {
            foreach (LOD tier in tiers)
            {
                if (tier.renderers == null) continue;
                foreach (Renderer member in tier.renderers)
                    if (member != null) into.Add(member.GetInstanceID());
            }
        }

        private static bool HasMeshRenderer(Renderer[] rs)
        {
            for (int i = 0; i < rs.Length; i++) if (rs[i] is MeshRenderer && rs[i] != null) return true;
            return false;
        }

        private static void LogCensus(int scenes, int renderers, int groups, double walkMs, double censusMs)
        {
            string cam = "";
            try
            {
                Camera c = Camera.main;
                int wm = RtSceneFilter.TracedLayerMask();
                if (c != null)
                {
                    int cm = c.cullingMask;
                    cam = "; main camera culling mask 0x" + cm.ToString("x8") + " vs world layers 0x" + wm.ToString("x8")
                          + ((cm & wm) == wm ? " (camera draws every world layer" : " (camera skips world layers 0x" + (wm & ~cm).ToString("x8"))
                          + ", draws other layers 0x" + (cm & ~wm).ToString("x8") + ")";
                }
                else cam = "; no main camera yet (read behind the loading screen)";
            }
            catch (Exception) { }
            RtModule.Log("[scene] census: " + scenes + " loaded scenes walked (" + renderers + " MeshRenderers, " + groups + " LOD groups; walk "
                         + walkMs.ToString("F0") + " ms, census " + censusMs.ToString("F0") + " ms of work); " + RtSceneFilter.CensusText() + cam);
        }

        private static void Fail(string why)
        {
            RtModule.Log("[scene] map " + Map + ": hand-over failed: " + why + " - no ray tracing this raid (" + RtHost.StatusText + ")");
            try { RtNative.RtSceneBegin(); } catch (Exception) { }   // drop what native holds
            State = RtNative.SceneFailed;
            Summary = Map + ": hand-over failed";
            RtOverlayInfo.Scene = Summary;
            _foliage = null; _foliageWall = null;
            ClearLists();
            RtAlbedo.Reset();
            RtTerrain.Reset();
            _phase = Phase.GaveUp;
        }

        // Resident memory estimate per triangle (compacted BLAS + triangle normals) and per instance (TLAS + descriptors),
        // plus the Ray Regeneration contexts and frame resources (~0.62 GB) when they are not allocated yet. For scale:
        // Customs, about 11 M triangles and 67 k instances, needs about 0.6 GB of scene memory. Budget unknown (no stats yet)
        // = no check.
        internal const double BytesPerTriangle = 52.0, BytesPerInstance = 330.0, FrameAndRrMB = 620.0;
        internal static double EstimateMB(long triangles, int instances, bool frameAllocated) =>
            (triangles * BytesPerTriangle + instances * BytesPerInstance) / (1024.0 * 1024.0) + (frameAllocated ? 0.0 : FrameAndRrMB);

        private static string VramGuard(int instances, long triangles, out bool refuse)
        {
            refuse = false;
            var st = new RtStats { structSize = 200, gpuMs = new float[16], gpuMsAvg = new float[16] };
            try { RtNative.RtQueryStats(ref st); } catch (Exception) { return ""; }
            double est = EstimateMB(triangles, instances, st.rrMB > 1f);
            string line = "VRAM: " + st.vramUsedMB.ToString("F0") + " MB used + ~" + est.ToString("F0") + " MB estimate (" + triangles + " triangles, "
                          + instances + " instances" + (st.rrMB > 1f ? "" : ", RR + frame resources") + ") vs budget " + st.vramBudgetMB.ToString("F0") + " MB";
            if (st.vramBudgetMB <= 0f) return line + " (budget unknown: not checked)";
            if (st.vramUsedMB + est <= st.vramBudgetMB) return line + ": ok";
            refuse = RtConfig.VramGuard != null && RtConfig.VramGuard.Value == 1;
            return line + ": OVER BUDGET" + (refuse ? "" : " (\"VRAM guard\" is Warn: building anyway)");
        }

        private static RtInstanceDesc Instance(Matrix4x4 m, int mesh, int firstMaterial, uint mask, uint flags) => new RtInstanceDesc
        {
            t00 = m.m00, t01 = m.m01, t02 = m.m02, t03 = m.m03,
            t10 = m.m10, t11 = m.m11, t12 = m.m12, t13 = m.m13,
            t20 = m.m20, t21 = m.m21, t22 = m.m22, t23 = m.m23,
            meshIndex = mesh, firstMaterial = firstMaterial, mask = mask, flags = flags,
        };

        // ------------------------------------------------------------------ per renderer

        private static void Consider(MeshRenderer r)
        {
            _renderersSeen++;
            int glow = 0; GlowConsider(r, ref glow);   // emissive materials (before the filter: small glowing props count too)
            RtSkip s = RtSceneFilter.Test(r, _matList, ref _subFlags, _minSize, out Mesh mesh, out Matrix4x4 l2w, out uint mask, out int kept);
            if (s != RtSkip.Count) { RtSceneFilter.Skips[(int)s]++; return; }
            bool skip = false; DynamicFilter(r, ref skip); if (skip) { RtSceneFilter.Skips[(int)RtSkip.Dynamic]++; return; }
            bool shadowOnly = RtSceneFilter.LastShadowsOnly && _shadowOnlyRows;   // a textured shadow proxy -> shadow-only rows

            // Category mask bit (foliage, dynamic). Asked before the variants (they only read r, _subFlags, _matList) so the glass
            // submeshes of a world renderer can go into an instance of their own (mask GLASS: rays without the bit never meet
            // them); door / fixture / foliage glass stays inside its instance (it moves with the door; whether rays of each kind
            // pass it is decided in the shader by gRay.y)
            _curMesh = mesh;
            FoliageClassify(r, ref mask); DynamicClassify(r, ref mask);
            if (FoliageWithheld(r, mask)) return;   // a LOD0 tree whose group contributes its LOD1 instead (RtScene.Foliage.cs)
            int subs = mesh.subMeshCount, glassSubs = 0;
            for (int k = 0; k < subs; k++) if (_subFlags[k] > 0 && (_subFlags[k] & (int)RtNative.SubGlass) != 0) glassSubs++;
            bool split = glassSubs > 0 && mask == RtNative.MaskWorld;
            if (!split || glassSubs < kept)
            {
                // World geometry on the game's no-sun layer gets its own bit (RtRays.SunWord decides whether the sun sees it);
                // done after the category hooks and the glass split, which test for exactly MaskWorld
                if (mask == RtNative.MaskWorld && RtSceneFilter.OnSunlessLayer(r.gameObject)) { mask = RtNative.MaskSunless; RtSceneFilter.KeptSunless++; }
                AddInst(mesh, subs, split ? 1 : 0, l2w, mask, r, glow, shadowOnly);
                OnInstanceAdded(r, _insts.Count - 1);
                if (_isHideout) RtHideout.OnInstanceAdded(r, _insts.Count - 1, mask);   // hideout
            }
            if (split)
            {
                AddInst(mesh, subs, 2, l2w, RtNative.MaskGlass, r, glow, false);
                RtGlass.OnGlassInstance(r, _insts.Count - 1);
                if (_isHideout) RtHideout.OnInstanceAdded(r, _insts.Count - 1, RtNative.MaskGlass);   // hideout
            }
        }

        /// One instance of the renderer's kept submeshes: which 0 = all, 1 = all but glass, 2 = glass only. The mesh variant:
        /// (mesh, kept submeshes, their flags) - a copy with other kept submeshes is its own BLAS entry, so a submesh glass on one
        /// copy and solid on another is right on both (the buffers are shared, AddRef'd twice). shadowOnly: the run's material
        /// rows are shadow-only (a run of its own, never shared with a drawn renderer's run).
        private static void AddInst(Mesh mesh, int subs, int which, Matrix4x4 l2w, uint mask, MeshRenderer r, int glow, bool shadowOnly)
        {
            int n = 0;
            for (int k = 0; k < subs; k++) if (Pick(k, which)) n++;
            var vkey = new int[1 + 2 * n];
            var rkey = new int[n];
            vkey[0] = mesh.GetInstanceID();
            int j = 0;
            for (int k = 0; k < subs; k++)
            {
                if (!Pick(k, which)) continue;
                vkey[1 + 2 * j] = k;
                vkey[2 + 2 * j] = _subFlags[k];
                Material m = _matList[k];
                rkey[j] = RtAlbedo.MaterialSlot(m, RtSceneFilter.Material(m).Kind);
                if (!_isHideout) NotePrint(m);   // the season check's fingerprint (once per material)
                j++;
            }
            if (!_variantOf.TryGetValue(vkey, out int vi))
            {
                vi = _variants.Count;
                var va = new Variant { Mesh = mesh, Subs = new int[n], Flags = new uint[n], Final = new bool[n] };
                for (int q = 0; q < n; q++) { va.Subs[q] = vkey[1 + 2 * q]; va.Flags[q] = (uint)vkey[2 + 2 * q]; }
                _variants.Add(va);
                _variantOf[vkey] = vi;
            }
            int ri;
            Dictionary<int[], int> runOf = shadowOnly ? _runOfShadowOnly : _runOf;
            if (glow == 2) { ri = _runs.Count; _runs.Add(rkey); _runShadowOnly.Add(shadowOnly); }   // emission the game drives per renderer: material rows of its own
            else if (!runOf.TryGetValue(rkey, out ri))
            {
                ri = _runs.Count;
                _runs.Add(rkey);
                _runShadowOnly.Add(shadowOnly);
                runOf[rkey] = ri;
            }
            if (shadowOnly) _shadowOnlyInst++;
            if (glow > 0) GlowRun(r, ri, glow == 2);
            _insts.Add(new Inst { Variant = vi, Run = ri, L2W = l2w, Mask = mask });
            _instR.Add(r);   // the presence check after a season fix
        }

        private static bool Pick(int k, int which)
        {
            int f = _subFlags[k];
            if (f < 0) return false;
            if (which == 0) return true;
            bool glass = (f & (int)RtNative.SubGlass) != 0;
            return which == 2 ? glass : !glass;
        }

        // ------------------------------------------------------------------ per mesh variant (native pointers)
        // render-thread sync statistics of the pointer step (the "[scene] read steps" line)
        private static double _ptrSyncMs, _ptrFirstMs;
        private static int _ptrMeshes, _ptrFirstN;
        private static bool _ptrFrameFirst;

        private static void Describe(int v, List<RtMeshDesc> meshes, List<RtSubmeshDesc> subs, List<int> which, Dictionary<int, IntPtr[]> ptrCache)
        {
            Variant va = _variants[v];
            Mesh m = va.Mesh;
            if (m == null) { RtSceneFilter.Skips[(int)RtSkip.MeshGone]++; return; }
            int stream = m.GetVertexAttributeStream(VertexAttribute.Position);
            if (stream < 0) { RtSceneFilter.Skips[(int)RtSkip.MeshNoPositions]++; return; }
            int pf = RtSceneFilter.PositionFormat((int)m.GetVertexAttributeFormat(VertexAttribute.Position), m.GetVertexAttributeDimension(VertexAttribute.Position));
            if (pf < 0) { RtSceneFilter.Skips[(int)RtSkip.MeshOddFormat]++; return; }
            int firstLocal = subs.Count, count = 0;
            long tris = 0, glassTris = 0;
            for (int q = 0; q < va.Subs.Length; q++)
            {
                SubMeshDescriptor sd = m.GetSubMesh(va.Subs[q]);
                if (sd.topology != MeshTopology.Triangles || sd.indexCount < 3) { _subNotTriangles++; continue; }
                subs.Add(new RtSubmeshDesc { indexStart = sd.indexStart, indexCount = sd.indexCount, baseVertex = sd.baseVertex, flags = RtGlass.NativeSubFlags(va.Flags[q]) });
                va.Final[q] = true;
                count++;
                tris += sd.indexCount / 3;
                if ((va.Flags[q] & RtNative.SubGlass) != 0) glassTris += sd.indexCount / 3;   // the glass share of the BLAS
            }
            if (count == 0) { RtSceneFilter.Skips[(int)RtSkip.MeshNoTriangles]++; return; }
            // GetNative*BufferPtr syncs with the render thread: once per Mesh (variants share it), inside the frame's slice
            int mid = m.GetInstanceID();
            if (!ptrCache.TryGetValue(mid, out IntPtr[] p))
            {
                long ts = Stopwatch.GetTimestamp();
                p = new[] { m.GetNativeVertexBufferPtr(stream), m.GetNativeIndexBufferPtr() };
                double ms = (Stopwatch.GetTimestamp() - ts) * 1000.0 / Stopwatch.Frequency;
                _ptrSyncMs += ms; _ptrMeshes++;
                if (_ptrFrameFirst) { _ptrFrameFirst = false; _ptrFirstMs += ms; _ptrFirstN++; }
                ptrCache[mid] = p;
            }
            if (p[0] == IntPtr.Zero || p[1] == IntPtr.Zero)
            {
                RtSceneFilter.Skips[(int)RtSkip.MeshNoBuffer]++;
                subs.RemoveRange(firstLocal, subs.Count - firstLocal);
                for (int q = 0; q < va.Final.Length; q++) va.Final[q] = false;
                return;
            }
            _estTriangles += tris;
            if (glassTris > 0) RtGlass.NoteGlassBlas(glassTris, glassTris == tris);
            meshes.Add(new RtMeshDesc
            {
                vertexBuffer = p[0], indexBuffer = p[1], vertexCount = m.vertexCount,
                vertexStride = m.GetVertexBufferStride(stream), positionOffset = m.GetVertexAttributeOffset(VertexAttribute.Position),
                positionFormat = pf, indexFormat = m.indexFormat == IndexFormat.UInt32 ? 1 : 0,
                firstSubmesh = firstLocal,   // local to this batch: Flush adds the global first index
                submeshCount = count, flags = 0,
            });
            which.Add(v);
        }

        /// Hand the slice's meshes to native in the frame their pointers were read (RtSceneAddMeshes AddRefs them).
        private static bool Flush(List<RtMeshDesc> meshes, List<RtSubmeshDesc> subs, List<int> which)
        {
            if (meshes.Count == 0) { subs.Clear(); which.Clear(); return true; }
            RtSubmeshDesc[] sa = subs.ToArray();
            int firstSub = RtNative.RtSceneAddSubmeshes(sa, sa.Length);
            if (firstSub < 0) { Fail("RtSceneAddSubmeshes returned " + firstSub); return false; }
            RtMeshDesc[] ma = meshes.ToArray();
            for (int i = 0; i < ma.Length; i++) ma[i].firstSubmesh += firstSub;
            int firstMesh = RtNative.RtSceneAddMeshes(ma, ma.Length);
            if (firstMesh < 0) { Fail("RtSceneAddMeshes returned " + firstMesh); return false; }
            for (int i = 0; i < which.Count; i++) _variants[which[i]].Native = firstMesh + i;
            meshes.Clear(); subs.Clear(); which.Clear();
            return true;
        }

        private sealed class IntArrayComparer : IEqualityComparer<int[]>
        {
            internal static readonly IntArrayComparer Instance = new IntArrayComparer();
            public bool Equals(int[] a, int[] b)
            {
                if (ReferenceEquals(a, b)) return true;
                if (a == null || b == null || a.Length != b.Length) return false;
                for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
                return true;
            }
            public int GetHashCode(int[] a)
            {
                unchecked
                {
                    int h = (int)2166136261;
                    for (int i = 0; i < a.Length; i++) h = (h ^ a[i]) * 16777619;
                    return h;
                }
            }
        }
    }
}
