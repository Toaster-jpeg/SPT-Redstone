// RtSceneFilter.cs - which renderers and submeshes go into the ray-traced scene: the game's scene, light and shader facts (read
// from the game) and our own glass / housing rules.
//
// The scene is read once per raid while the map loads. At that moment the game's culling systems have switched parts of the map
// off depending on where the spawn camera stands; the read must give the map as the player meets it anywhere:
//   - present: active, or inactive only because a culling list (CullingObject / DisablerCullingObject and subclasses) or the
//     hideout switched it off (3.1); a memo per visited GameObject makes every inactive subtree a single walk;
//   - drawn: enabled, or disabled by a culling list's component list, or managed by the baked occlusion (PerfectCulling bake
//     groups write Renderer.enabled per camera cell) - only untextured materials ask this (helpers vs surfaces);
//   - far stand-ins and bake proxies (ScreenDistanceSwitcher LOD copies, TerrainLod mesh copies, SharedOccluder proxies, impostor
//     elements) stand for geometry that is in the scene anyway: out on every layer;
//   - a road generator that split itself into pieces (SplitForLods) keeps only its pieces.
// Materials are classed by what the shader shows the engine (from its passes): its light-mode passes, RenderType, queue and
// properties, read at run time; the one fact a running game cannot read - whether a lit pass blends into the frame - comes from
// the game's shader files (BlendsOver, test/scene-data/make-shader-facts.py). No mod's name is in any rule.
// The census (RtScene.CollectSources) hands every culling list, lamp, window, road, stand-in and occlusion group to the Note*
// functions below before the first Test. Every set holds instance ids only.
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    /// Why a renderer, a submesh or a mesh is not in the scene; one counter each, printed by SkipText in the "[scene] skipped:" line.
    /// The names are the log interface; the order must stay (RtGlass indexes the array).
    internal enum RtSkip
    {
        NotInScene = 0,
        NotPresent,
        MergedCopy,
        Layer,
        StandIn,
        ReplacedRoad,
        NoMesh,
        Size,
        NoSubmesh,
        SubNoMaterial,
        SubNotSolid,
        SubGlass,
        SubRoadDecal,
        SubHelper,
        MeshGone,
        MeshNoPositions,
        MeshOddFormat,
        MeshNoTriangles,
        MeshNoBuffer,
        Dynamic,
        SubCutoutDecal,
        SubGlassBroken,
        SubGlassShadow,
        Count
    }

    /// What a shader is to the frame. The first four are surfaces that can stop light.
    internal enum SurfaceClass { Opaque, Cutout, OpaqueOrCutout, ForwardOpaque, Decal, Transparent, TransparentUnlit, Sky, Helper, Utility }

    internal static partial class RtSceneFilter
    {
        // ============================================================== pure rules (also used by RtSkin, RtGlass and the offline tests)

        internal const string MergePrefix = "ToastMerge ";
        internal const float MaxObjectSize = 3000f;

        /// Merged copies made by the ToastMerge mesh-merging mod: a scene root whose object name and mesh name both start with
        /// "ToastMerge ". The originals stay in the scene, so the copies are left out.
        internal static bool IsMergedCopy(bool sceneRoot, string objectName, string meshName) =>
            sceneRoot && objectName != null && meshName != null
            && objectName.StartsWith(MergePrefix, StringComparison.Ordinal) && meshName.StartsWith(MergePrefix, StringComparison.Ordinal);

        /// The visible world's layers: Default (0), 11, and the layers the project names Sky, HighPolyCollider and CullingMask
        /// (-1 = the project has no such layer: matches nothing).
        internal static bool TracedLayer(int layer, int sky, int highPoly, int culling) =>
            layer >= 0 && (layer == 0 || layer == 11 || layer == sky || layer == highPoly || layer == culling);

        /// LayerOut = skipped (RtSkip.Layer), LayerWorld = every rule, LayerGlassOnly = glass submeshes only (the
        /// TransparentCollider layer, glass round).
        internal const int LayerOut = 0, LayerWorld = 1, LayerGlassOnly = 2;
        internal static int LayerClass(int layer, int sky, int highPoly, int culling, int transparent) =>
            TracedLayer(layer, sky, highPoly, culling) ? LayerWorld : (transparent >= 0 && layer == transparent ? LayerGlassOnly : LayerOut);

        /// The surface test on a shader NAME, for callers that only have a name (RtSkin's character materials, the offline tests).
        /// Families the game ships that are not surfaces: shadow proxies ("shadow*"), deferred and box decals
        /// ("Decal/"), hidden and utility shaders ("Hidden/"), the window glass ("Global Fog/"), the sky ("Time of Day/"), GPU
        /// Instancer grass and detail cards ("GPUInstancer/"), particles and additive effects, glass. The scene read itself classes
        /// materials by their shader's passes and tags (ClassOf), which also keeps the far-LOD geometry with a "Hidden/" name.
        internal static bool ShaderNameSolid(string n)
        {
            if (string.IsNullOrEmpty(n)) return false;
            if (n.StartsWith("shadow", StringComparison.Ordinal) || n.StartsWith("Decal/", StringComparison.Ordinal) || n.StartsWith("Hidden/", StringComparison.Ordinal)
                || n.StartsWith("Global Fog/", StringComparison.Ordinal) || n.StartsWith("Time of Day/", StringComparison.Ordinal)
                || n.StartsWith("GPUInstancer/", StringComparison.Ordinal)) return false;
            return n.IndexOf("Particle", StringComparison.Ordinal) < 0 && n.IndexOf("Additive", StringComparison.Ordinal) < 0 && n.IndexOf("Glass", StringComparison.Ordinal) < 0;
        }

        /// A material whose name says glass (any case). Also used by RtSkin.
        internal static bool MaterialNameIsGlass(string n) => n != null && n.IndexOf("glass", StringComparison.OrdinalIgnoreCase) >= 0;

        /// Game shaders whose lit pass blends into the frame (Blend other than One Zero, or ZWrite off) although their light modes,
        /// RenderType and queue look like an opaque surface: deferred decals (they paint over the G-buffer of what lies under them)
        /// and a few blended forward shaders. Read from the game's shader files (their passes' blend
        /// state, listed offline); a running game cannot read a pass's blend state.
        private static readonly HashSet<string> BlendsOverSet = new HashSet<string>(StringComparer.Ordinal)
        {
            "Custom/Swamp SoftCutout Decal", "Custom/Vert Paint SoftCutout Decal", "Custom/Vert Paint SoftCutout Decal OLD FPS EATER",
            "Decal/Ultra Deferred Decal Of God 3000", "Decal/Ultra Deferred Decal Of God 3000 Dissolve", "Decal/Water Deferred Decal",
            "EFT/Road Transparent Diffuse Cutout", "EFT/Road Transparent Specular Cutout", "GPUInstancer/Foliage", "Hidden/Terrain/TerrainLodAddPass",
            "Hidden/TerrainEngine/Splatmap/Diffuse-AddPass", "Hidden/TerrainEngine/Splatmap/Standard-AddPass", "Particles/Smoke Distorted",
            "Particles/Standard Unlit", "Toon/Basic Outline", "p0/AlphaBumpedFresnel", "p0/CrossFade/CrossFadeTwoSided", "p0/SoftCutoutBumpedFresnelDeferred",
        };
        internal static bool BlendsOver(string shaderName) => shaderName != null && BlendsOverSet.Contains(shaderName);

        /// The class of a shader from what it shows the engine (in that order). deferred = a pass with LightMode
        /// Deferred; forward = a ForwardBase / Vertex / Always pass; surfaceProps = it declares a property other than the shadow
        /// proxies' depth-offset pair (_Factor, _Units); cutoffProp = _Cutoff / _CutoutValue / _ClipMask (any case); renderType and
        /// queue are the shader's own (first subshader); blends = BlendsOver. Pure.
        internal static SurfaceClass ClassOf(bool deferred, bool forward, bool surfaceProps, bool cutoffProp, string renderType, int queue, bool blends)
        {
            if (renderType == "Background" || (queue < 1500 && !deferred)) return SurfaceClass.Sky;
            if (deferred)
            {
                if (blends) return SurfaceClass.Decal;
                if (!surfaceProps) return SurfaceClass.Helper;
                if (renderType == "TransparentCutout" || (queue >= 2450 && queue < 2500)) return SurfaceClass.Cutout;
                return cutoffProp || queue >= 2450 ? SurfaceClass.OpaqueOrCutout : SurfaceClass.Opaque;
            }
            if (forward) return blends || queue >= 2500 || renderType == "Transparent" ? SurfaceClass.Transparent : SurfaceClass.ForwardOpaque;
            return queue >= 2500 || renderType == "Transparent" || renderType == "Overlay" ? SurfaceClass.TransparentUnlit : SurfaceClass.Utility;
        }

        internal static bool IsSurface(SurfaceClass c) => c <= SurfaceClass.ForwardOpaque;

        /// Alpha-tested (built as non-opaque geometry, skippable per ray kind). SpeedTree: leaves and fronds only (keyword
        /// GEOM_TYPE_FROND / LEAF / FACING_LEAF, or the cutout queue for SpeedTree8 leaves), so trunks always block rays. Every other
        /// shader: queue >= 2450, keyword _ALPHATEST_ON or ALPHACLIPPING_ON (the game's own occlusion-bake test), a
        /// "Cutout" / "Cutoff" shader, or a shader whose class always discards (SMap Baked LODLAST walls, dithered glass).
        internal static bool AlphaTestedRule(string shader, int queue, bool alphaKeyword, bool leafKeyword, bool cutoutClass)
        {
            string s = shader ?? "";
            if (s.IndexOf("SpeedTree", StringComparison.Ordinal) >= 0) return leafKeyword || queue >= 2450;
            return queue >= 2450 || alphaKeyword || cutoutClass || s.IndexOf("Cutout", StringComparison.Ordinal) >= 0 || s.IndexOf("Cutoff", StringComparison.Ordinal) >= 0;
        }

        // Glass (glass round, ours): GlassNone (not glass: the other rules decide), GlassDrop (glass that stays out, SubGlass), or the
        // glass row's opacity byte 0..255 (0 clear pane, 255 drawn opaque by the game).
        internal const int GlassNone = -1, GlassDrop = -2;
        internal const int GlassOpacityClear = 0, GlassOpacityTiles = 26, GlassOpacityOpaque = 255;

        /// The glass class of a material. solid = the material passed the solid-surface test (queue and shader).
        internal static int GlassClass(string material, string shader, bool solid)
        {
            string n = material ?? "", sh = shader ?? "";
            bool nameGlass = n.IndexOf("glass", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("steklo", StringComparison.OrdinalIgnoreCase) >= 0
                             || n.IndexOf("windshield", StringComparison.OrdinalIgnoreCase) >= 0;
            bool shards = n.IndexOf("shard", StringComparison.OrdinalIgnoreCase) >= 0;
            if (solid)
            {
                if (!nameGlass) return GlassNone;
                if (shards || n.IndexOf("shadow", StringComparison.OrdinalIgnoreCase) >= 0) return GlassDrop;
                return n.IndexOf("opaque", StringComparison.OrdinalIgnoreCase) >= 0 ? GlassOpacityOpaque : GlassOpacityTiles;
            }
            // not solid: only real transparent surfaces, never shadow casters, decals, helpers, particles, fog or sky
            if (sh.StartsWith("shadow", StringComparison.Ordinal) || sh.StartsWith("Decal/", StringComparison.Ordinal) || sh.StartsWith("Hidden/", StringComparison.Ordinal)
                || sh.StartsWith("Time of Day/", StringComparison.Ordinal) || sh.StartsWith("GPUInstancer/", StringComparison.Ordinal)
                || sh.Contains("Particle") || sh.Contains("Additive")) return GlassNone;
            bool shaderGlass = sh.Contains("Glass") || (sh.Contains("Transparent") && sh.Contains("Reflective"));
            bool nameWindow = n.IndexOf("window", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!(nameGlass || shaderGlass || nameWindow)) return GlassNone;
            // glass shaders also draw glow cards over signs and lamps ("shopping_mall_banner_map_light", "..._neon",
            // "Decor_ground_light_DIF_OPACITY"): not a pane, leave them out
            if (!nameGlass && !nameWindow && (n.IndexOf("light", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("neon", StringComparison.OrdinalIgnoreCase) >= 0))
                return GlassNone;
            return shards ? GlassDrop : GlassOpacityClear;
        }

        /// Opaque or alpha-test queue: below 2500 (Unity RenderQueue Geometry 2000, AlphaTest 2450, GeometryLast 2500, Transparent 3000).
        internal static bool QueueSolid(int queue) => queue < 2500;

        /// Size test on the largest world-AABB side: below minSize = clutter, above 3 km = sky domes and fog cards.
        internal static bool SizeOk(float extent, float minSize) =>
            !(extent < minSize) && !(extent > MaxObjectSize) && !float.IsNaN(extent);

        /// Largest side of a local AABB (half extents e) after an affine transform given by its 3x3 part (rows).
        internal static float MaxWorldExtent(float ex, float ey, float ez,
                                             float m00, float m01, float m02, float m10, float m11, float m12, float m20, float m21, float m22)
        {
            float wx = Math.Abs(m00) * ex + Math.Abs(m01) * ey + Math.Abs(m02) * ez;
            float wy = Math.Abs(m10) * ex + Math.Abs(m11) * ey + Math.Abs(m12) * ez;
            float wz = Math.Abs(m20) * ex + Math.Abs(m21) * ey + Math.Abs(m22) * ez;
            return 2f * Math.Max(wx, Math.Max(wy, wz));
        }

        /// A black tint on a textured material counts as white (the game's shader ignores it); on an untextured one the tint is the colour.
        internal static bool TintIsIgnored(float r, float g, float b, bool textured) => textured && r + g + b < 0.003f;

        /// Mesh position format -> RT_POS_* (-1 = odd: counted, skipped). Unity VertexAttributeFormat: Float32 = 0, Float16 = 1.
        internal static int PositionFormat(int unityFormat, int dimension)
        {
            if (dimension < 3) return -1;
            return unityFormat == 0 ? 0 : unityFormat == 1 ? 1 : -1;
        }

        /// Lamp housing: a kept renderer at most this large (largest world side, m) whose world box holds a light.
        internal const float HousingMaxSize = 2.5f, HousingTolerance = 0.02f;

        /// Is p inside the box (min, max) grown by tol? (test/ModuleTest.cs "LOOK: housing box test" calls it by reflection.)
        internal static bool BoxHolds(Vector3 min, Vector3 max, Vector3 p, float tol) =>
            p.x >= min.x - tol && p.x <= max.x + tol && p.y >= min.y - tol && p.y <= max.y + tol && p.z >= min.z - tol && p.z <= max.z + tol;

        // ============================================================== counters (printed by RtScene / RtGlass)

        internal static readonly int[] Skips = new int[(int)RtSkip.Count];
        internal static int CullingSources, Doors, DoorParts, Lamps;
        internal static int KeptHousings, LightPositions, KeptSunless;
        internal static int KeptFixtures, KeptAlphaSubs, KeptSubs, KeptUntextured, KeptCulledNow, KeptHighPoly, KeptCullLayer, KeptSkyLayer;
        internal static int KeptGlassSubs, KeptGlassOpaque, KeptGlassTiles, WindowBreakers;
        internal static int KeptGlassLayer, GlassLayerOther;
        internal static int KeptShadowsOnly;         // kept renderers drawn only into shadow maps (ShadowCastingMode.ShadowsOnly)
        /// The renderer Test just kept is a shadow proxy (ShadowCastingMode.ShadowsOnly): its rows may be shadow-only.
        internal static bool LastShadowsOnly;
        // census of this read (the "[scene] census:" line)
        internal static int FarSwitcherParts, FarTerrainCopies, FarOccluderParts, FarImpostorParts, SplitRoads, OcclusionGroups, OcclusionRenderers;
        internal static int ZoneLights;              // Light / BaseLight under a GameObject a culling list has switched off right now
        internal static int DecalSheets;             // materials of blending (decal-class) shaders: never a surface

        /// Per-material verdict (cached per material for one read). Cause = RtSkip.Count when kept; Alpha = alpha-tested
        /// (RtNative.SubAlphaTested); Kind = colour source for RtAlbedo.MaterialSlot (0 tint only, 1 _MainTex, 2 painted layers);
        /// Glass = the glass row's opacity byte when kept as glass, else GlassNone.
        internal sealed class MatInfo
        {
            internal RtSkip Cause = RtSkip.Count;
            internal bool Alpha;
            internal int Kind;
            internal int Glass = GlassNone;
        }

        // ============================================================== per-read state (ids only; never a Unity object)

        private static HashSet<int> _cullListObjects = new HashSet<int>();        // GameObjects a culling list deactivates
        private static HashSet<int> _disabledByList = new HashSet<int>();         // components a culling list disables
        private static HashSet<int> _occlusionManaged = new HashSet<int>();       // renderers in PerfectCulling bake groups
        private static readonly HashSet<int> _fixtureParts = new HashSet<int>();  // MeshRenderers under a LampController / BaseLight
        private static readonly HashSet<int> _farCopies = new HashSet<int>();     // stand-ins and bake proxies
        private static readonly HashSet<int> _splitRoadRenderers = new HashSet<int>();
        private static readonly HashSet<int> _brokenPanes = new HashSet<int>();
        private static readonly HashSet<int> _countedCullers = new HashSet<int>();
        private static readonly Dictionary<int, bool> _chainVerdict = new Dictionary<int, bool>();
        private static readonly Dictionary<int, MatInfo> _matInfo = new Dictionary<int, MatInfo>();
        private static readonly Dictionary<int, SurfaceClass> _shaderClass = new Dictionary<int, SurfaceClass>();
        private static readonly List<Vector3> _lightSpots = new List<Vector3>();
        private static RtPointIndex _lightIndex;
        private static bool _memoOn, _layersKnown;
        private static int _laySky = -1, _layHigh = -1, _layCull = -1, _layGlass = -1;

        /// The read's culling-list sets, for RtLamps (lamps culled by zone / distance / occlusion keep their real switch state).
        /// Reset makes new sets, so a holder keeps a consistent snapshot.
        internal static HashSet<int> CullListObjects => _cullListObjects;
        internal static HashSet<int> DisabledByList => _disabledByList;
        internal static HashSet<int> OcclusionManaged => _occlusionManaged;

        /// A new read starts (RtScene.Run / Abort / re-read): every per-read set and counter back to empty.
        internal static void Reset()
        {
            Array.Clear(Skips, 0, Skips.Length);
            CullingSources = Doors = DoorParts = Lamps = 0;
            KeptHousings = LightPositions = KeptSunless = 0;
            KeptFixtures = KeptAlphaSubs = KeptSubs = KeptUntextured = KeptCulledNow = KeptHighPoly = KeptCullLayer = KeptSkyLayer = 0;
            KeptGlassSubs = KeptGlassOpaque = KeptGlassTiles = WindowBreakers = 0;
            KeptGlassLayer = GlassLayerOther = 0;
            KeptShadowsOnly = 0; LastShadowsOnly = false;
            FarSwitcherParts = FarTerrainCopies = FarOccluderParts = FarImpostorParts = SplitRoads = OcclusionGroups = OcclusionRenderers = ZoneLights = DecalSheets = 0;
            _cullListObjects = new HashSet<int>(); _disabledByList = new HashSet<int>(); _occlusionManaged = new HashSet<int>();
            _fixtureParts.Clear(); _farCopies.Clear(); _splitRoadRenderers.Clear(); _brokenPanes.Clear(); _countedCullers.Clear();
            _chainVerdict.Clear(); _matInfo.Clear(); _shaderClass.Clear(); _lightSpots.Clear();
            _lightIndex = null; _memoOn = false; _layersKnown = false;
        }

        // ============================================================== census (RtScene.CollectSources, before the first Test)

        /// A culling component (CullingObject or DisablerCullingObject, any subclass): what its lists switch is "off for now".
        internal static void NoteCuller(Component c, List<GameObject> objects, List<Component> parts, List<Component> moreParts)
        {
            if (c == null || !_countedCullers.Add(c.GetInstanceID())) return;
            CullingSources++;
            if (objects != null) for (int i = 0; i < objects.Count; i++) if (objects[i] != null) _cullListObjects.Add(objects[i].GetInstanceID());
            AddIds(_disabledByList, parts);
            AddIds(_disabledByList, moreParts);
        }

        private static void AddIds(HashSet<int> set, List<Component> list)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++) if (list[i] != null) set.Add(list[i].GetInstanceID());
        }

        private static readonly List<MeshRenderer> _tmpRenderers = new List<MeshRenderer>();

        private static int AddRenderersUnder(GameObject root, HashSet<int> set, bool countNewOnly)
        {
            if (root == null) return 0;
            _tmpRenderers.Clear();
            root.GetComponentsInChildren(true, _tmpRenderers);
            int added = 0;
            for (int i = 0; i < _tmpRenderers.Count; i++)
                if (_tmpRenderers[i] != null && (set.Add(_tmpRenderers[i].GetInstanceID()) || !countNewOnly)) added++;
            _tmpRenderers.Clear();
            return added;
        }

        /// A LampController: its MeshRenderers (incl. inactive) are lamp fixtures. Lamps counts controllers that bring a new one.
        internal static void NoteLampController(EFT.Interactive.LampController lc)
        {
            if (lc == null) return;
            if (AddRenderersUnder(lc.gameObject, _fixtureParts, true) > 0) Lamps++;
        }

        /// A Unity Light: its position for the housing rule (non-directional only).
        internal static void NoteLight(Light l)
        {
            if (l == null || l.type == LightType.Directional) return;
            AddLightSpot(l.transform.position);
            if (!l.gameObject.activeInHierarchy && SwitchedOffOnPath(l.transform, _cullListObjects, true)) ZoneLights++;
        }

        /// A BaseLight (area / tube): its source quads are fixtures; its position counts for the housing rule.
        internal static void NoteBaseLight(BaseLight b)
        {
            if (b == null) return;
            AddRenderersUnder(b.gameObject, _fixtureParts, true);
            AddLightSpot(b.transform.position);
            if (!b.gameObject.activeInHierarchy && SwitchedOffOnPath(b.transform, _cullListObjects, true)) ZoneLights++;
        }

        private static void AddLightSpot(Vector3 p)
        {
            if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsNaN(p.z)) return;
            _lightSpots.Add(p);
            LightPositions++;
        }

        /// Is there an object on the path from `start` up to its root (start included) that is switched off itself (activeSelf
        /// false) and whose instance id is (wantListed) or is not (!wantListed) in `ids`? Shared by the census and the lamp checks.
        internal static bool SwitchedOffOnPath(Transform start, HashSet<int> ids, bool wantListed)
        {
            Transform node = start;
            while (node)
            {
                GameObject obj = node.gameObject;
                if (!obj.activeSelf && ids.Contains(obj.GetInstanceID()) == wantListed) return true;
                node = node.parent;
            }
            return false;
        }

        /// A breakable window: RtGlass learns the pane; a pane broken before the read stays out (SubGlassBroken).
        internal static void NoteWindow(EFT.Interactive.WindowBreaker wb)
        {
            if (wb == null) return;
            WindowBreakers++;
            bool damaged = wb.IsDamaged;
            RtGlass.NoteWindow(wb.Renderer, damaged);
            if (damaged && wb.Renderer != null) _brokenPanes.Add(wb.Renderer.GetInstanceID());
        }

        /// A door (log only: RtDynamic moves door parts).
        internal static void NoteDoor(EFT.Interactive.Door d)
        {
            if (d == null) return;
            Doors++;
            _tmpRenderers.Clear();
            d.GetComponentsInChildren(true, _tmpRenderers);
            DoorParts += _tmpRenderers.Count;
            _tmpRenderers.Clear();
        }

        /// A road generator that split itself into pieces: the game disables its own renderer for that (enabled = !SplitForLods);
        /// its pieces carry the road and stay.
        internal static void NoteRoad(RoadSplineGenerator g)
        {
            if (g == null || !g.SplitForLods) return;
            MeshRenderer own = g.GetComponent<MeshRenderer>();
            if (own != null && _splitRoadRenderers.Add(own.GetInstanceID())) SplitRoads++;
        }

        /// Far-view stand-ins and bake proxies: the detailed geometry they stand for is in the scene anyway.
        internal static void NoteSwitcher(Koenigz.PerfectCulling.EFT.ScreenDistanceSwitcher s)
        {
            if (s != null && s._controlLodGroup != null) FarSwitcherParts += AddRenderersUnder(s._controlLodGroup.gameObject, _farCopies, true);
        }
        internal static void NoteTerrainCopy(TerrainLod t)
        {
            if (t != null && t._terrainLod != null) FarTerrainCopies += AddRenderersUnder(t._terrainLod, _farCopies, true);
        }
        internal static void NoteOccluderProxy(Koenigz.PerfectCulling.EFT.SharedOccluder o)
        {
            if (o != null) FarOccluderParts += AddRenderersUnder(o.gameObject, _farCopies, true);
        }
        internal static void NoteImpostor(EFT.Impostors.AmplifyImpostorsArrayElement e)
        {
            if (e == null) return;
            _tmpRenderers.Clear();
            e.GetComponents(_tmpRenderers);   // the game's own filter rejects renderers on the element's GameObject
            for (int i = 0; i < _tmpRenderers.Count; i++) if (_tmpRenderers[i] != null && _farCopies.Add(_tmpRenderers[i].GetInstanceID())) FarImpostorParts++;
            _tmpRenderers.Clear();
        }

        /// A baked-occlusion group: every renderer of its bake groups is switched per camera cell (Renderer.enabled), so it counts as
        /// drawn whatever its state at the read.
        internal static void NoteOcclusionGroup(Koenigz.PerfectCulling.EFT.PerfectCullingCrossSceneGroup g)
        {
            if (g == null || g.bakeGroups == null) return;
            OcclusionGroups++;
            foreach (var bg in g.bakeGroups)
            {
                if (bg == null || bg.renderers == null) continue;
                foreach (Renderer r in bg.renderers) if (r != null && _occlusionManaged.Add(r.GetInstanceID())) OcclusionRenderers++;
            }
        }

        /// The resumable form of NoteOcclusionGroup (the scene read slices a group's renderers over frames): a group begins, then
        /// each renderer of its bake groups.
        internal static void NoteOcclusionGroupBegin() { OcclusionGroups++; }
        internal static void NoteOcclusionRenderer(Renderer r) { if (r != null && _occlusionManaged.Add(r.GetInstanceID())) OcclusionRenderers++; }

        /// The census is complete: the light-position index for the housing rule; the presence memo is on for the listing.
        internal static void EndCensus()
        {
            _lightIndex = RtPointIndex.Build(_lightSpots);
            _lightSpots.Clear();
            _memoOn = true;
        }

        /// The listing is over: presence asked later (RtGlow, the lamp gather) walks the live hierarchy again.
        internal static void EndListing() { _memoOn = false; _chainVerdict.Clear(); }

        internal static string CensusText() =>
            CullingSources + " culling lists (" + _cullListObjects.Count + " objects, " + _disabledByList.Count + " components), " + OcclusionGroups
            + " occlusion groups (" + OcclusionRenderers + " renderers), stand-ins left out: " + FarSwitcherParts + " screen-distance LOD parts, "
            + FarTerrainCopies + " terrain mesh copies, " + FarOccluderParts + " occluder proxies, " + FarImpostorParts + " impostor parts; "
            + SplitRoads + " split roads, " + WindowBreakers + " windows, " + LightPositions + " light positions (" + ZoneLights
            + " lights switched off by a culling list now), " + DecalSheets + " decal-class materials";

        // ============================================================== presence

        /// Part of the loaded map: active, or inactive only for reasons the game reverses at run time (a culling list, or a root the
        /// hideout switches). Called by RtGlow and RtHideout too.
        internal static bool CountsAsLoaded(GameObject go)
        {
            if (go == null) return false;
            if (go.activeInHierarchy) return true;
            return ChainLoaded(go.transform);
        }

        private static readonly List<Transform> _path = new List<Transform>();
        private static readonly List<int> _pathIds = new List<int>();

        /// Every inactive object from t up to its scene root must be off only for a reason the game reverses. While the listing runs
        /// the verdict of every visited object is kept (its own and its ancestors'), so a subtree is walked once.
        private static bool ChainLoaded(Transform t)
        {
            _path.Clear(); _pathIds.Clear();
            bool ok = true;
            for (Transform p = t; p != null; p = p.parent)
            {
                int id = p.gameObject.GetInstanceID();
                if (_memoOn && _chainVerdict.TryGetValue(id, out bool v)) { ok = v; break; }
                _path.Add(p); _pathIds.Add(id);
            }
            for (int i = _path.Count - 1; i >= 0; i--)
            {
                if (ok && !_path[i].gameObject.activeSelf)
                {
                    int id = _pathIds[i];
                    ok = RtHideout.AncestorOk(false, _cullListObjects.Contains(id), RtHideout.IsSwitchableRoot(id));
                }
                if (_memoOn) _chainVerdict[_pathIds[i]] = ok;
            }
            _path.Clear(); _pathIds.Clear();
            return ok;
        }

        /// The game's no-sun layer (CullingMask): RtNative.MaskSunless for world instances there.
        internal static bool OnSunlessLayer(GameObject go) { EnsureLayers(); return go != null && _layCull >= 0 && go.layer == _layCull; }

        private static void EnsureLayers()
        {
            if (_layersKnown) return;
            _layersKnown = true;
            _laySky = LayerMask.NameToLayer("Sky"); _layHigh = LayerMask.NameToLayer("HighPolyCollider");
            _layCull = LayerMask.NameToLayer("CullingMask"); _layGlass = LayerMask.NameToLayer("TransparentCollider");
        }

        /// The visible-world layer set as a mask (for the census comparison with the main camera's culling mask).
        internal static int TracedLayerMask()
        {
            EnsureLayers();
            int m = 0;
            for (int l = 0; l < 32; l++) if (TracedLayer(l, _laySky, _layHigh, _layCull)) m |= 1 << l;
            return m;
        }

        // ============================================================== materials

        private static ShaderTagId _lightModeTag, _renderTypeTag;   // made on first use (a Unity call: the offline tests load this type)
        private static bool _tagsMade;
        private static int IdMainTex = -1, IdMainTex0, IdMainTex1;

        /// The shader's class from its passes, tags, queue and properties (cached per shader for the read).
        private static SurfaceClass ShaderClassOf(Shader sh)
        {
            int id = sh.GetInstanceID();
            if (_shaderClass.TryGetValue(id, out SurfaceClass c)) return c;
            if (!_tagsMade) { _lightModeTag = new ShaderTagId("LightMode"); _renderTypeTag = new ShaderTagId("RenderType"); _tagsMade = true; }
            bool deferred = false, forward = false, surface = false, cutoff = false;
            for (int p = 0; p < sh.passCount; p++)
            {
                string lm = sh.FindPassTagValue(p, _lightModeTag).name ?? "";
                if (lm.Equals("Deferred", StringComparison.OrdinalIgnoreCase)) deferred = true;
                else if (lm.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase) || lm.Equals("Vertex", StringComparison.OrdinalIgnoreCase)
                         || lm.Equals("Always", StringComparison.OrdinalIgnoreCase)) forward = true;
            }
            int np = sh.GetPropertyCount();
            for (int i = 0; i < np; i++)
            {
                string pn = sh.GetPropertyName(i) ?? "";
                if (pn != "_Factor" && pn != "_Units") surface = true;
                if (pn.Equals("_Cutoff", StringComparison.OrdinalIgnoreCase) || pn.Equals("_CutoutValue", StringComparison.OrdinalIgnoreCase)
                    || pn.Equals("_ClipMask", StringComparison.OrdinalIgnoreCase)) cutoff = true;
            }
            string rt = sh.FindSubshaderTagValue(0, _renderTypeTag).name ?? "";
            c = ClassOf(deferred, forward, surface, cutoff, rt, sh.renderQueue, BlendsOver(sh.name));
            _shaderClass[id] = c;
            return c;
        }

        /// The cached per-material verdict. Called by RtScene.AddInst and RtFoliage (.Kind).
        internal static MatInfo Material(Material m)
        {
            if (m == null) return new MatInfo { Cause = RtSkip.SubNoMaterial };
            int id = m.GetInstanceID();
            if (_matInfo.TryGetValue(id, out MatInfo info)) return info;
            if (IdMainTex == -1) { IdMainTex = Shader.PropertyToID("_MainTex"); IdMainTex0 = Shader.PropertyToID("_MainTex0"); IdMainTex1 = Shader.PropertyToID("_MainTex1"); }
            info = new MatInfo();
            Shader sh = m.shader;
            string shaderName = sh != null ? sh.name : "";
            string name = RtFoliage.StripInstance(m.name);
            SurfaceClass cls = sh != null ? ShaderClassOf(sh) : SurfaceClass.Utility;
            int queue = m.renderQueue;
            bool solid = sh != null && QueueSolid(queue) && IsSurface(cls);
            Texture main = m.HasProperty(IdMainTex) ? m.GetTexture(IdMainTex) : null;
            bool painted = m.HasProperty(IdMainTex0) && m.HasProperty(IdMainTex1) && m.GetTexture(IdMainTex0) != null;
            int glass = GlassClass(name, shaderName, solid);
            if (cls == SurfaceClass.Decal) DecalSheets++;
            if (glass >= 0) { info.Glass = glass; info.Kind = main != null ? 1 : 0; }
            else if (!solid)
                // a blending (decal-class) shader painting layered road / sidewalk sheets a few cm over the ground: the painted decal
                // cause, as before; anything else that is no surface
                info.Cause = cls == SurfaceClass.Decal && painted && QueueSolid(queue) ? RtSkip.SubRoadDecal : RtSkip.SubNotSolid;
            else if (glass == GlassDrop || MaterialNameIsGlass(name)) info.Cause = RtSkip.SubGlass;
            else
            {
                info.Kind = painted ? 2 : main != null ? 1 : 0;
                bool leaf = m.IsKeywordEnabled("GEOM_TYPE_FROND") || m.IsKeywordEnabled("GEOM_TYPE_LEAF") || m.IsKeywordEnabled("GEOM_TYPE_FACING_LEAF");
                bool alphaKw = m.IsKeywordEnabled("_ALPHATEST_ON") || m.IsKeywordEnabled("ALPHACLIPPING_ON");
                info.Alpha = AlphaTestedRule(shaderName, queue, alphaKw, leaf, cls == SurfaceClass.Cutout) || GameAlphaTests(m);
                // a cutout sheet lying on walls and floors (cracks, sand, moss, stains) must never stop a GI, AO or sun ray
                if (info.Alpha && !RtFoliage.IsVegetationShader(shaderName) && RtFoliage.IsDecalName(name, main != null ? main.name : ""))
                    info.Cause = RtSkip.SubCutoutDecal;
            }
            _matInfo[id] = info;
            return info;
        }

        // RtFoliage.GameAlphaTest (A-mat round): the game discards texels of SMap Baked and Cloth materials in their G-buffer pass at
        // any queue and without a keyword.
        private static bool GameAlphaTests(Material m)
        {
            try { return RtFoliage.GameAlphaTest(m); } catch (Exception) { return false; }
        }

        // ============================================================== the per-renderer test

        /// The per-renderer test. Out: the mesh, its placement, the instance mask (RtNative.Mask*), the number of kept submeshes;
        /// per submesh in subFlags[k]: -1 = not kept, else RT_SUB_* flags (glass: SubGlass | opacity << 16); mats = the renderer's
        /// shared materials. Returns RtSkip.Count when kept, else the renderer-level cause (the caller counts it; submesh causes are
        /// counted here).
        internal static RtSkip Test(MeshRenderer r, List<Material> mats, ref int[] subFlags, float minSize,
                                    out Mesh mesh, out Matrix4x4 l2w, out uint mask, out int kept)
        {
            mesh = null; l2w = Matrix4x4.identity; mask = RtNative.MaskWorld; kept = 0;
            LastShadowsOnly = false;
            GameObject go = r.gameObject;
            if (!go.scene.IsValid()) return RtSkip.NotInScene;
            if (!CountsAsLoaded(go)) return RtSkip.NotPresent;
            Transform t = r.transform;
            MeshFilter mf = null;
            if (t.parent == null && go.name.StartsWith(MergePrefix, StringComparison.Ordinal))
            {
                mf = r.GetComponent<MeshFilter>();
                Mesh mm = mf != null ? mf.sharedMesh : null;
                if (IsMergedCopy(true, go.name, mm != null ? mm.name : null)) return RtSkip.MergedCopy;
            }
            int rid = r.GetInstanceID();
            if (_farCopies.Contains(rid)) return RtSkip.StandIn;
            EnsureLayers();
            int layer = go.layer;
            int lc = LayerClass(layer, _laySky, _layHigh, _layCull, _layGlass);
            if (lc == LayerOut) return RtSkip.Layer;
            if (_splitRoadRenderers.Contains(rid)) return RtSkip.ReplacedRoad;
            if (mf == null) mf = r.GetComponent<MeshFilter>();
            Mesh ms = mf != null ? mf.sharedMesh : null;
            if (ms == null) return RtSkip.NoMesh;
            Matrix4x4 m = t.localToWorldMatrix;
            Bounds lb = ms.bounds;
            Vector3 e = lb.extents;
            float extent = MaxWorldExtent(e.x, e.y, e.z, m.m00, m.m01, m.m02, m.m10, m.m11, m.m12, m.m20, m.m21, m.m22);
            if (!SizeOk(extent, minSize)) return RtSkip.Size;

            // submeshes
            r.GetSharedMaterials(mats);
            int subs = ms.subMeshCount;
            if (subFlags.Length < subs) subFlags = new int[Math.Max(subs, subFlags.Length * 2)];
            bool glassOnly = lc == LayerGlassOnly;
            bool shadowsOnly = r.shadowCastingMode == ShadowCastingMode.ShadowsOnly;
            int drawn = -1, alpha = 0, glassN = 0, glassOpaque = 0, glassTiles = 0;
            bool untextured = false;
            for (int k = 0; k < subs; k++)
            {
                subFlags[k] = -1;
                Material mat = k < mats.Count ? mats[k] : null;
                MatInfo mi = mat != null ? Material(mat) : null;
                if (glassOnly && (mi == null || mi.Glass < 0)) { GlassLayerOther++; continue; }
                if (mi == null) { Skips[(int)RtSkip.SubNoMaterial]++; continue; }   // Unity does not draw a submesh without a material
                if (mi.Cause != RtSkip.Count) { Skips[(int)mi.Cause]++; continue; }
                if (mi.Glass >= 0)
                {
                    // glass never asks "drawn": WindowsManager disables every window renderer and draws the panes itself
                    if (shadowsOnly) { Skips[(int)RtSkip.SubGlassShadow]++; continue; }
                    if (_brokenPanes.Contains(rid)) { Skips[(int)RtSkip.SubGlassBroken]++; continue; }
                    subFlags[k] = (int)(RtNative.SubGlass | ((uint)mi.Glass << 16));
                    kept++; glassN++;
                    if (mi.Glass == GlassOpacityOpaque) glassOpaque++; else if (mi.Glass > 0) glassTiles++;
                    continue;
                }
                if (mi.Kind == 0)
                {
                    if (drawn < 0) drawn = Drawn(r, shadowsOnly, rid) ? 1 : 0;
                    if (drawn == 0) { Skips[(int)RtSkip.SubHelper]++; continue; }   // an untextured mesh the game never draws: a helper
                    untextured = true;
                }
                subFlags[k] = mi.Alpha ? (int)RtNative.SubAlphaTested : 0;
                kept++;
                if (mi.Alpha) alpha++;
            }
            if (kept == 0) return glassOnly ? RtSkip.Layer : RtSkip.NoSubmesh;

            // instance mask: a lamp's own fixture never shadows its light
            if (_fixtureParts.Contains(rid)) { mask = RtNative.MaskFixture; KeptFixtures++; }
            else if (_lightIndex != null && _lightIndex.Count > 0 && extent <= HousingMaxSize)
            {
                Vector3 c = m.MultiplyPoint3x4(lb.center);
                Vector3 h = new Vector3(Math.Abs(m.m00) * e.x + Math.Abs(m.m01) * e.y + Math.Abs(m.m02) * e.z,
                                        Math.Abs(m.m10) * e.x + Math.Abs(m.m11) * e.y + Math.Abs(m.m12) * e.z,
                                        Math.Abs(m.m20) * e.x + Math.Abs(m.m21) * e.y + Math.Abs(m.m22) * e.z);
                Vector3 g = new Vector3(HousingTolerance, HousingTolerance, HousingTolerance);
                if (_lightIndex.AnyInBox(c - h - g, c + h + g)) { mask = RtNative.MaskFixture; KeptFixtures++; KeptHousings++; }
            }

            KeptSubs += kept; KeptAlphaSubs += alpha;
            KeptGlassSubs += glassN; KeptGlassOpaque += glassOpaque; KeptGlassTiles += glassTiles;
            if (untextured) KeptUntextured++;
            if (!go.activeInHierarchy) KeptCulledNow++;
            if (layer == _layHigh) KeptHighPoly++;
            else if (layer == _layCull) KeptCullLayer++;
            else if (layer == _laySky) KeptSkyLayer++;
            if (glassOnly) KeptGlassLayer++;
            if (shadowsOnly) KeptShadowsOnly++;
            LastShadowsOnly = shadowsOnly;
            mesh = ms; l2w = m;
            return RtSkip.Count;
        }

        /// Is the renderer drawn by the game at some point of the raid? Not a shadow-only proxy, and enabled, or disabled for now by
        /// a culling list's component list, or switched per camera cell by the baked occlusion.
        private static bool Drawn(MeshRenderer r, bool shadowsOnly, int rid) =>
            !shadowsOnly && (r.enabled || _disabledByList.Contains(rid) || _occlusionManaged.Contains(rid));

        /// "Cause count, Cause count, ..." over the non-zero causes, or "none".
        internal static string SkipText()
        {
            var parts = new List<string>();
            for (int c = 0; c < (int)RtSkip.Count; c++)
                if (Skips[c] != 0) parts.Add((RtSkip)c + " " + Skips[c]);
            return parts.Count == 0 ? "none" : string.Join(", ", parts.ToArray());
        }
    }
}
