// RtGlass.cs - glass and other transparent surfaces in the ray-traced scene: the "Glass in rays" settings, the per-frame
// glass ray constants, the glass material row, and hiding window panes from the rays when they break.
//
// Which glass is kept is decided by RtSceneFilter.GlassClass. This covers transparent panes (shop fronts, car glass, shaders
// such as "Global Fog/Transparent Reflective Specular" in render queue 3000) and glass-named materials the game draws opaque
// (glass-block walls, opaque facade windows). Glass goes into the scene as non-opaque geometry with a glass material row
// (ToastRT.h RT_SUB_GLASS / RT_MAT_GLASS). A world renderer's glass gets an instance of its own (mask RT_MASK_GLASS) so it can be
// hidden when it breaks; door and fixture glass stays in the instance of the door or fixture it belongs to.
// In the shaders (Rays.hlsli) GI and reflection rays, and lamp shadow rays when "Foliage in rays" is 2, stop on glass with the
// probability 1 - T x (1 - o_row): T = "Glass transmission" for clear panes, 0.77 for glass blocks, 0 (solid) for glass the
// game draws opaque. AO rays never see glass (a pane is not an occluder), and neither do sun shadow rays or the sun ray from a
// GI hit, because the game's own sun shadows ignore glass and the sunlit patch below a window must match them.
// Glass is only seen by rays that also see leaves ("Foliage in rays" >= 1, within the GI leaf range); with leaves off, glass
// is transparent too.
// Broken windows: a WindowBreaker.Break postfix queues the pane, and its glass instance gets mask 0 through
// RtSceneUpdateInstances (applied by the native side on the next frame with RT_FF_DYNAMIC). Panes already broken when the map
// is read are left out (RtSkip.SubGlassBroken). Breakable panes live on the TransparentCollider layer (30), which
// RtSceneFilter.LayerClass accepts for glass. Windows with BrakeByDefault break in Awake while the map loads; those breaks are
// counted apart from breaks of panes that are not in the scene.
// "Glass in rays" 0 takes glass out of every ray mask and sets gRay.y = 0, so rays pass every glass triangle (useful for A/B
// comparisons, applies live).
// 1.4: "Glass opacity from the material" (default on): a pane drawn by "Global Fog/Transparent Reflective Specular"
// (the shader that declares _DirtStrength and _AlphaOffset) gets the game's own coverage as its opacity byte: the shader blends
// with alpha = saturate(pow(_MainTex.a, _DirtStrength) + _AlphaOffset), taken at the texture's mean
// alpha (RtAlbedo.RawMean; pow of the mean, not the mean of pow: a dirty pane's coverage is under-estimated a little). Only clear
// panes (opacity class 0) change; glass blocks and glass drawn opaque keep their class. Applies at the next scene read.
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    internal static class RtGlass
    {
        internal const float TilesT = 0.9f;   // for reference: GlassOpacityTiles 26 / 255 = 0.1 -> T x 0.9
        internal static ConfigEntry<int> Mode;
        internal static ConfigEntry<float> Transmission;

        internal static void Bind(ConfigFile c)
        {
            var attrs = new Redstone.ConfigurationManagerAttributes { Order = 480 };
            Mode = c.Bind(RtFoliageConfig.S7, "Glass in rays", 1, new ConfigDescription(
                // 1 = GI and reflection rays pass glass with the transmission below (glass the game draws solid blocks them). AO and
                // sun shadows ignore glass, as the game's own shadows do. Only active where leaves are seen ("Foliage in rays" >= 1).
                "Windows, glass doors and car glass: 1 = light through glass is dimmed a little and reflections show the glass, " +
                "0 = ray tracing ignores glass. Needs \"Foliage in rays\" 1 or 2.",
                new AcceptableValueRange<int>(0, 1), attrs));
            Transmission = c.Bind(RtFoliageConfig.S7, "Glass transmission", 0.85f, new ConfigDescription(
                "How much light a clear window lets through (real glass: about 0.8-0.9).",
                new AcceptableValueRange<float>(0.5f, 1f), new Redstone.ConfigurationManagerAttributes { Order = 479 }));
            BindMaterialOpacity(c);
        }

        internal static ConfigEntry<bool> MaterialOpacity;

        internal static bool On => Mode == null || Mode.Value != 0;

        /// 1.4: binds "Glass opacity from the material" (called from RtGlass.Bind).
        private static void BindMaterialOpacity(ConfigFile c)
        {
            MaterialOpacity = c.Bind(RtFoliageConfig.S7, "Glass opacity from the material", true, new ConfigDescription(
                "Dirty or tinted windows block as much light in ray tracing as the game draws them blocking. Applies at the next map load.",
                null, new Redstone.ConfigurationManagerAttributes { Order = 478 }));
        }

        /// 1.4: the coverage inputs of a glass material (null = not the shader that blends by _DirtStrength / _AlphaOffset).
        internal sealed class Coverage { internal int AlphaCell = -1; internal float Dirt = 1f, Offset; }
        internal static Coverage CoverageOf(Material m, Func<Material, string, int> cell)
        {
            try
            {
                if (m == null || !m.HasProperty("_DirtStrength") || !m.HasProperty("_AlphaOffset")) return null;
                return new Coverage { AlphaCell = cell != null ? cell(m, "_MainTex") : -1, Dirt = m.GetFloat("_DirtStrength"), Offset = m.GetFloat("_AlphaOffset") };
            }
            catch (Exception) { return null; }
        }
        /// The game's coverage saturate(pow(a, dirt) + offset).
        internal static float CoverageAt(float a, float dirt, float offset)
        {
            float p = a <= 0f ? (dirt <= 0f ? 1f : 0f) : Mathf.Pow(Mathf.Clamp01(a), Mathf.Max(dirt, 0f));
            return Mathf.Clamp01(p + offset);
        }
        internal static int CoverageChanged, CoverageRows;
        /// The glass row of an albedo slot: as Row, with a clear pane's opacity byte from the material's coverage (setting on).
        internal static RtMaterialDesc RowFor(RtMaterialDesc albedo, uint subFlags, int slot)
        {
            uint o = (subFlags >> 16) & 0xFFu;
            Coverage cv = RtAlbedo.GlassOf(slot);
            if (cv != null && o == (uint)RtSceneFilter.GlassOpacityClear && (MaterialOpacity == null || MaterialOpacity.Value))
            {
                float a = RtAlbedo.RawMean(cv.AlphaCell, out Color mc) ? mc.a : 1f;   // no texture: white (alpha 1)
                uint o2 = (uint)Mathf.Clamp(Mathf.RoundToInt(CoverageAt(a, cv.Dirt, cv.Offset) * 255f), 0, 254);   // 255 = "drawn opaque" class
                CoverageRows++;
                if (o2 != o) { CoverageChanged++; subFlags = (subFlags & ~(0xFFu << 16)) | (o2 << 16); }
            }
            return Row(albedo, subFlags);
        }

        /// Per frame, called from RtRays.FillConstants after the masks are set: adds the glass bits to the GI (and reflection) and
        /// lamp masks and fills gRay.y (glass transmission and the ray kinds that see glass).
        internal static void FillConstants(ref RtFrameConstants g)
        {
            if (!On) { g.ray.y = 0u; return; }
            float t = Transmission != null ? Transmission.Value : 0.85f;
            uint t16 = (uint)Mathf.Clamp(Mathf.RoundToInt(t * 65535f), 0, 65535);
            // Glass instances only for ray kinds that resolve non-opaque triangles at all (others would cull them anyway).
            if ((g.ray.x & RtNative.RfGi) != 0) g.masks.y |= RtNative.MaskGlass;     // GI + reflections
            if ((g.ray.x & RtNative.RfLamp) != 0) g.masks.w |= RtNative.MaskGlass;   // lamp shadow rays ("Foliage in rays" 2)
            g.ray.y = (t16 << RtNative.GlassTShift) | (1u << 1) /* RT_RAY_GI */ | (1u << 4) /* RT_RAY_LAMP */;
        }

        // ------------------------------------------------------------------ scene upload (called from RtScene)

        /// RtSubmeshDesc.flags for the native side. C# keeps the glass opacity byte in bits 16..23 of its own variant flags; only
        /// the low 16 bits are passed on.
        internal static uint NativeSubFlags(uint f) => (f & RtNative.SubGlass) != 0 ? RtNative.SubGlass | RtNative.SubAlphaTested : f & 0xFFFFu;

        /// The glass material row: RT_MAT_GLASS plus the glass's own opacity byte. rgb is what a ray that stops there sees: the
        /// pane's mean colour times its opacity (at least 0.1, since a clear pane reflects a little); glass drawn solid keeps its
        /// full colour.
        internal static RtMaterialDesc Row(RtMaterialDesc albedo, uint subFlags)
        {
            uint o = (subFlags >> 16) & 0xFFu;
            float k = Mathf.Max(o / 255f, 0.1f);
            return new RtMaterialDesc { r = albedo.r * k, g = albedo.g * k, b = albedo.b * k, flags = RtNative.MatGlass | (o << RtNative.MatOpacityShift) };
        }

        private static readonly Dictionary<int, int> _paneEnum = new Dictionary<int, int>();   // pane renderer id -> enumeration index
        private static readonly Dictionary<int, int> _enumRow = new Dictionary<int, int>();    // enumeration index -> row (glass insts only)
        private static readonly Dictionary<int, int> _paneGlobal = new Dictionary<int, int>(); // pane renderer id -> global instance
        private static readonly HashSet<int> _windowRenderers = new HashSet<int>();
        private static readonly HashSet<int> _brokenAtRead = new HashSet<int>();  // panes already broken when the map was read (BrakeByDefault)
        private static readonly HashSet<int> _gone = new HashSet<int>();         // panes hidden this raid
        private static int _glassInsts, _hidden, _hiddenLogged, _breaksUnknown, _breaksOut;
        private static readonly Queue<int> _broken = new Queue<int>();
        private static RtInstanceUpdate[] _upd = new RtInstanceUpdate[16];

        /// A world renderer's glass got an instance of its own (enumeration index inst).
        internal static void OnGlassInstance(MeshRenderer r, int inst) => OnGlassInstanceId(r.GetInstanceID(), inst);

        /// The same by renderer id. Makes no Unity call, so tests can drive the bookkeeping directly.
        internal static void OnGlassInstanceId(int id, int inst)
        {
            _glassInsts++;
            _enumRow[inst] = -1;
            if (_windowRenderers.Contains(id)) _paneEnum[id] = inst;
        }

        /// A new map read starts (RtScene.Run, before the ID sets): drop the previous read's lists, keep the raid's counters.
        internal static void BeginRead()
        {
            _paneEnum.Clear(); _enumRow.Clear(); _windowRenderers.Clear(); _brokenAtRead.Clear();
            _glassInsts = 0;
            GlassTriangles = 0; GlassBlas = GlassOnlyBlas = 0;
            CoverageChanged = CoverageRows = 0;
        }

        /// Called from RtSceneFilter.CollectIdSets: the pane renderer of every WindowBreaker (WindowBreaker.Renderer), and whether it
        /// is broken already.
        internal static void NoteWindow(Renderer r, bool damaged) { if (r != null) NoteWindowId(r.GetInstanceID(), damaged); }

        internal static void NoteWindowId(int id, bool damaged)
        {
            _windowRenderers.Add(id);
            if (damaged) _brokenAtRead.Add(id);
        }

        internal static void OnRow(int enumIndex, int row)
        {
            if (_enumRow.ContainsKey(enumIndex)) _enumRow[enumIndex] = row;
        }

        internal static void OnInstancesAdded(int firstGlobal)
        {
            _paneGlobal.Clear();
            if (firstGlobal < 0) return;
            foreach (var kv in _paneEnum)
                if (_enumRow.TryGetValue(kv.Value, out int row) && row >= 0) _paneGlobal[kv.Key] = firstGlobal + row;
            _paneEnum.Clear(); _enumRow.Clear();
        }

        /// Number of breakable panes currently tracked (read by tests).
        internal static int Tracked => _paneGlobal.Count;

        // What glass costs in the BLAS, counted at the pointer pass (RtScene.Describe). Only the variant's kept submeshes are built,
        // so a pane's BLAS is its glass submesh, shared by every window with the same mesh. Logged so the glass share of the scene
        // memory can be read from the log.
        internal const double BytesPerTriangle = 55.8;   // average on Customs: (306.6 MB compacted BLAS + 23.7 MB normals) / 6,210,835 triangles
        internal static long GlassTriangles;
        internal static int GlassBlas, GlassOnlyBlas;
        internal static void NoteGlassBlas(long glassTris, bool glassOnly)
        {
            GlassTriangles += glassTris; GlassBlas++;
            if (glassOnly) GlassOnlyBlas++;
        }
        internal static double GlassMB => GlassTriangles * BytesPerTriangle / (1024.0 * 1024.0);

        internal static string SceneLine()
        {
            int untracked = Math.Max(0, _windowRenderers.Count - _paneGlobal.Count - _brokenAtRead.Count);
            string s = RtSceneFilter.KeptGlassSubs + " glass submeshes kept (" + RtSceneFilter.KeptGlassOpaque + " drawn opaque, " + RtSceneFilter.KeptGlassTiles
                       + " glass blocks / frosted) in " + GlassBlas + " BLAS (" + GlassOnlyBlas + " glass only), " + GlassTriangles + " glass triangles (~"
                       + GlassMB.ToString("F1") + " MB), " + _glassInsts + " glass instances (mask 0x04; " + RtSceneFilter.KeptGlassLayer
                       + " renderers from the TransparentCollider layer, " + RtSceneFilter.GlassLayerOther + " non-glass parts there left out), "
                       + _paneGlobal.Count + " breakable panes tracked of " + RtSceneFilter.WindowBreakers + " windows (" + _brokenAtRead.Count
                       + " broken at load, " + untracked + " not in the scene: inactive, filtered or door glass); left out: "
                       + RtSceneFilter.Skips[(int)RtSkip.SubGlass] + " shadow proxies / shards, "
                       + RtSceneFilter.Skips[(int)RtSkip.SubGlassBroken] + " panes broken before the read, " + RtSceneFilter.Skips[(int)RtSkip.SubGlassShadow]
                       + " on shadow-only renderers; material coverage (\"Glass opacity from the material\" " + (MaterialOpacity == null || MaterialOpacity.Value ? "on" : "off")
                       + "): " + CoverageRows + " clear-pane rows from the game's shader, " + CoverageChanged + " changed; \"Glass in rays\" " + (On ? "on, transmission " + (Transmission != null ? Transmission.Value : 0.85f).ToString("F2") : "off");
            return s;
        }

        // ------------------------------------------------------------------ broken windows

        internal static void Install(Harmony h, Action<string> warn)
        {
            try
            {
                var m = AccessTools.Method(typeof(EFT.Interactive.WindowBreaker), nameof(EFT.Interactive.WindowBreaker.Break));
                if (m == null) throw new MissingMethodException("WindowBreaker.Break");
                h.Patch(m, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtGlass), nameof(BreakPostfix))));
                RtModule.Log("[glass] hook installed (WindowBreaker.Break): broken panes leave the ray-traced scene");
            }
            catch (Exception e) { warn?.Invoke("[glass] WindowBreaker hook not installed (" + e.Message + "): broken panes stay as glass in the rays"); }
        }

        private static void BreakPostfix(EFT.Interactive.WindowBreaker __instance)
        {
            try
            {
                Renderer r = __instance != null ? __instance.Renderer : null;
                if (r != null) _broken.Enqueue(r.GetInstanceID());
            }
            catch (Exception) { }
        }

        /// Every frame with a ready scene (RtScene.Tick): broken panes get mask 0 (staged; the native side applies them with
        /// RT_FF_DYNAMIC).
        internal static void Tick()
        {
            if (_broken.Count == 0) return;
            int n = 0;
            while (_broken.Count > 0 && n < _upd.Length)
            {
                int id = _broken.Dequeue();
                if (BreakVerdict(id, out int g) != BreakHide) continue;
                _upd[n++] = new RtInstanceUpdate { instance = g, mask = 0u, flags = RtNative.UpdMask };
            }
            if (n == 0) return;
            var a = n == _upd.Length ? _upd : SubArray(n);
            int rc = RtNative.RtSceneUpdateInstances(a, n);
            _hidden += n;
            if (_hiddenLogged < 20 || rc < 0)
            {
                _hiddenLogged++;
                RtModule.Log("[glass] " + n + " broken pane(s) hidden (instance mask 0, rc " + rc + "); " + _hidden + " this raid, " + _breaksOut
                             + " breaks of panes already out (broken at load / again), " + _breaksUnknown + " breaks of panes not in the scene");
            }
        }

        /// What a WindowBreaker.Break of pane renderer id means: BreakHide = hide its glass instance (global index g; the pane
        /// leaves the tracked set), BreakOut = already out (broken at load, e.g. BrakeByDefault windows break in Awake while the map
        /// loads, or a second Break of a hidden pane), BreakUnknown = not in the scene (inactive, filtered, door glass). Counted for
        /// the log.
        internal const int BreakHide = 0, BreakOut = 1, BreakUnknown = 2;
        internal static int BreakVerdict(int id, out int g)
        {
            if (_paneGlobal.TryGetValue(id, out g)) { _paneGlobal.Remove(id); _gone.Add(id); return BreakHide; }
            if (_gone.Contains(id) || _brokenAtRead.Contains(id)) { _breaksOut++; return BreakOut; }
            _breaksUnknown++;
            return BreakUnknown;
        }

        private static RtInstanceUpdate[] SubArray(int n) { var a = new RtInstanceUpdate[n]; Array.Copy(_upd, a, n); return a; }

        internal static void EndRaid()
        {
            if (_hidden > 0 || _breaksUnknown > 0 || _breaksOut > 0)
                RtModule.Log("[glass] raid over: " + _hidden + " broken panes hidden, " + _breaksOut + " breaks of panes already out, " + _breaksUnknown + " breaks of panes not in the scene");
            _paneGlobal.Clear(); _paneEnum.Clear(); _enumRow.Clear(); _broken.Clear(); _windowRenderers.Clear(); _brokenAtRead.Clear(); _gone.Clear();
            _glassInsts = _hidden = _hiddenLogged = _breaksUnknown = _breaksOut = 0;
        }
    }
}
