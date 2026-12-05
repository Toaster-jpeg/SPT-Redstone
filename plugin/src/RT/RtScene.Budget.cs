// RtScene.Budget.cs - the scene budget and the raid-start video memory checks. Called from RtScene.Run: SceneBudgetBegin at
// the start, BudgetLodLevel per LOD group (which LOD level the group contributes), SceneBudgetReport after the VRAM guard line.
//   LOD1 rule: a LOD group whose LOD0 MeshRenderers have more than "Scene: simpler models above N triangles" triangles contributes its
//   LOD1 instead, unless (a) LOD0 is a big structure (world bounds over BigStructureM on any axis: a coarser level of a large
//   building can miss whole parts, such as a roof), (b) LOD1's bounds do not cover LOD0's (each axis >= 90 %: a level that leaves
//   parts out), (c) LOD1 has no triangles or is not smaller. What was replaced is logged (count, triangles saved, the 12 biggest by name).
//   Terrain step and Min object size are separate settings (RtConfig), read by Run.
//   Estimate at hand-over: unique triangles x 59.2 B + instances x 352 B (for scale: about 7.3 M triangles and 67 k instances
//   come to about 434 MB resident), logged as "scene estimate X MB, budget Y MB".
using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx.Configuration;
using UnityEngine;

namespace ToastRT
{
    internal static partial class RtScene
    {
        internal const float BigStructureM = 20f, Lod1BoundsShare = 0.9f;
        internal const double SceneBytesPerTriangle = 59.2, SceneBytesPerInstance = 352.0, VramMarginMB = 300.0;
        // Video memory (1.5.3): no longer a gate. Every RDNA 4 card reads the scene; a card under 16 GB (Redstone.GpuGate.LowVram: a
        // 16 GB card reports about 16,300 MB, a 12 GB card about 12,272 MB, an 8 GB card about 8,180 MB) is warned at raid start when
        // its settings are above its baseline (12 GB: Medium, 8 GB: Low; RtPresets.WarnSmallCard). The raid-start free-memory check (SceneBudgetReport, rule in
        // RtVramRule) is the safety net: on such a card ray tracing stays off for a raid that would push the game into shared
        // memory, with a notice that says so; a 16 GB card only gets the "nearly full" notice (as before 1.5.3).

        private static int _lodN, _lodSwitched, _lodKeptBig, _lodKeptBounds;
        private static long _lodSaved;
        private static readonly List<KeyValuePair<long, string>> _lodTop = new List<KeyValuePair<long, string>>();
        internal static double LastEstimateMB;
        // what-if (log only): the LOD groups each preset threshold would switch, counted in every read whatever the setting
        internal static readonly int[] WhatIf = { 10000, 20000, 50000 };
        private static readonly int[] _whatIfGroups = new int[3];
        private static readonly long[] _whatIfSaved = new long[3];
        private static readonly HashSet<int>[] _whatIfMeshes = { new HashSet<int>(), new HashSet<int>(), new HashSet<int>() };
        private static readonly HashSet<int> _lodMeshes = new HashSet<int>();   // the last hand-over's scene estimate (overlay / report)

        /// Run, first step: the knobs of this read; the small-card warning (never refuses since 1.5.3; refuse stays for the signature).
        static partial void SceneBudgetBegin(ref string refuse)
        {
            _lodN = RtPresets.Lod1Above != null ? RtPresets.Lod1Above.Value : 0;
            _lodSwitched = _lodKeptBig = _lodKeptBounds = 0; _lodSaved = 0; _lodTop.Clear();
            for (int k = 0; k < WhatIf.Length; k++) { _whatIfGroups[k] = 0; _whatIfSaved[k] = 0; _whatIfMeshes[k].Clear(); }
            _lodMeshes.Clear(); _meshTris.Clear();
            RtPresets.SceneRead(RtPresets.SceneKey());
            int mb = 0;
            try { mb = SystemInfo.graphicsMemorySize; } catch (Exception) { }
            RtPresets.WarnSmallCard(true);   // a card under 16 GB above Low: the "at your own risk" warning, every raid
            RtModule.Log("[scene] budget: preset " + RtPresets.Current + ", terrain step " + F(RtConfig.TerrainStep) + ", min object size " + F(RtConfig.MinObjectSize)
                         + " m, simpler models above " + (_lodN > 0 ? _lodN.ToString(CultureInfo.InvariantCulture) + " triangles" : "off (always LOD0)")
                         + ", budget " + Budget() + " MB; card " + mb + " MB" + (refuse != null ? ": not read (" + refuse + ")" : ""));
        }

        private static string F(ConfigEntry<float> e) => e != null ? e.Value.ToString("G4", CultureInfo.InvariantCulture) : "-";
        private static int Budget() => RtPresets.SceneBudgetMB != null ? RtPresets.SceneBudgetMB.Value : 0;

        /// Run gives up without reading (SceneBudgetBegin refused).
        private static void BudgetGiveUp(string why)
        {
            State = RtNative.SceneFailed;
            Summary = Map + ": no ray tracing this raid (" + why + ")";
            RtOverlayInfo.Scene = Summary;
            _phase = Phase.GaveUp;
        }

        /// Which level of this LOD group is taken (0 = the finest, the default).
        static partial void BudgetLodLevel(LODGroup g, LOD[] lods, ref int level)
        {
            if (lods.Length < 2) return;
            // triangles first (per-mesh cache, no bounds): almost every group is below the lowest threshold and stops here
            long t0 = Tris(lods[0].renderers, out bool any0, out int m0);
            if (!any0 || t0 <= WhatIf[0]) return;   // below the lowest threshold of the what-if table and of every preset
            bool want = _lodN > 0 && t0 > _lodN;
            Bounds b0 = WorldBounds(lods[0].renderers);
            Vector3 s0 = b0.size;
            if (s0.x > BigStructureM || s0.y > BigStructureM || s0.z > BigStructureM) { if (want) _lodKeptBig++; return; }
            long t1 = Tris(lods[1].renderers, out bool any1, out int m1);
            if (!any1 || t1 <= 0 || t1 >= t0) return;
            Bounds b1 = WorldBounds(lods[1].renderers);
            Vector3 s1 = b1.size;
            if (s1.x < Lod1BoundsShare * s0.x || s1.y < Lod1BoundsShare * s0.y || s1.z < Lod1BoundsShare * s0.z) { if (want) _lodKeptBounds++; return; }
            for (int k = 0; k < WhatIf.Length; k++) if (t0 > WhatIf[k]) { _whatIfGroups[k]++; if (_whatIfMeshes[k].Add(m0)) _whatIfSaved[k] += t0 - t1; }   // what-if table (log only); saved = unique LOD0 models (BLAS memory)
            if (!want) return;
            level = 1;
            _lodSwitched++;
            if (_lodMeshes.Add(m0)) _lodSaved += t0 - t1;   // unique LOD0 models replaced
            long saved = t0 - t1;
            if (_lodTop.Count < 12 || saved > _lodTop[_lodTop.Count - 1].Key)
            {
                string name;
                try { name = g.name + " " + t0 + "->" + t1 + " at (" + b0.center.x.ToString("F0", CultureInfo.InvariantCulture) + " " + b0.center.y.ToString("F0", CultureInfo.InvariantCulture) + " " + b0.center.z.ToString("F0", CultureInfo.InvariantCulture) + ")"; }
                catch (Exception) { name = "?"; }
                _lodTop.Add(new KeyValuePair<long, string>(saved, name));
                _lodTop.Sort((a, b) => b.Key.CompareTo(a.Key));
                if (_lodTop.Count > 12) _lodTop.RemoveAt(12);
            }
        }

        private static readonly Dictionary<int, long> _meshTris = new Dictionary<int, long>();   // per read: mesh id -> triangles

        /// Triangles of the level's MeshRenderers (index counts: no CPU access needed; cached per mesh for the read). any = a
        /// MeshRenderer with a mesh is in the level (the renderers whose world bounds WorldBounds encapsulates).
        private static long Tris(Renderer[] rs, out bool any, out int firstMesh)
        {
            any = false; firstMesh = 0;
            long t = 0;
            if (rs == null) return 0;
            for (int i = 0; i < rs.Length; i++)
            {
                if (!(rs[i] is MeshRenderer r) || r == null) continue;
                MeshFilter mf = r.GetComponent<MeshFilter>();
                Mesh m = mf != null ? mf.sharedMesh : null;
                if (m == null) continue;
                int id = m.GetInstanceID();
                if (firstMesh == 0) firstMesh = id;
                if (!_meshTris.TryGetValue(id, out long mt))
                {
                    mt = 0;
                    for (int s = 0; s < m.subMeshCount; s++)
                        if (m.GetTopology(s) == MeshTopology.Triangles) mt += (long)m.GetIndexCount(s) / 3;
                    _meshTris[id] = mt;
                }
                t += mt;
                any = true;
            }
            return t;
        }

        /// World bounds of the level's MeshRenderers that have a mesh (the ones Tris counted), in their order.
        private static Bounds WorldBounds(Renderer[] rs)
        {
            Bounds b = default(Bounds); bool any = false;
            if (rs == null) return b;
            for (int i = 0; i < rs.Length; i++)
            {
                if (!(rs[i] is MeshRenderer r) || r == null) continue;
                MeshFilter mf = r.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null) continue;
                if (!any) { b = r.bounds; any = true; } else b.Encapsulate(r.bounds);
            }
            return b;
        }

        internal static double SceneEstimateMB(long triangles, int instances) =>
            (triangles * SceneBytesPerTriangle + instances * SceneBytesPerInstance) / (1024.0 * 1024.0);

        /// After the VRAM guard line: the estimate, the budget notice, the raid-start free-memory check.
        static partial void SceneBudgetReport(int instances, long triangles, ref bool refuse)
        {
            _meshTris.Clear();
            double est = SceneEstimateMB(triangles, instances);
            LastEstimateMB = est;
            int budget = Budget();
            var inv = CultureInfo.InvariantCulture;
            RtModule.Log("[scene] scene estimate " + est.ToString("F0", inv) + " MB, budget " + budget + " MB (" + RtPresets.Current + "; "
                         + (triangles / 1e6).ToString("F2", inv) + " M unique triangles, " + instances + " instances)"
                         + (budget > 0 && est > budget ? ": OVER BUDGET" : ""));
            if (_lodN > 0)
            {
                var top = new List<string>();
                foreach (KeyValuePair<long, string> kv in _lodTop) top.Add(kv.Value);
                RtModule.Log("[scene] simpler models: " + _lodSwitched + " LOD groups took LOD1 (unique models: -" + (_lodSaved / 1e6).ToString("F2", inv) + " M triangles), "
                             + _lodKeptBig + " kept at LOD0 as big structures (> " + BigStructureM.ToString("F0", inv) + " m), " + _lodKeptBounds
                             + " kept (LOD1 smaller than LOD0)" + (top.Count > 0 ? "; biggest: " + string.Join("; ", top.ToArray()) : ""));
            }
            var wi = new List<string>();
            for (int k = 0; k < WhatIf.Length; k++)
                wi.Add("above " + WhatIf[k] + ": " + _whatIfGroups[k] + " groups, unique models -" + (_whatIfSaved[k] / 1e6).ToString("F2", inv) + " M triangles (~-"
                       + (_whatIfSaved[k] * SceneBytesPerTriangle / (1024.0 * 1024.0)).ToString("F0", inv) + " MB)");
            RtModule.Log("[scene] simpler models what-if (LOD1 where allowed; big structures and smaller-bounds LOD1 kept): " + string.Join("; ", wi.ToArray()));
            if (budget > 0 && est > budget)
                Redstone.Notices.Once("rt.scene.budget." + Map, RtNotices.SceneOverBudget(Map, est, budget, RtPresets.Current));

            // raid-start free video memory (DXGI budget numbers from the native stats)
            var st = new RtStats { structSize = 200, gpuMs = new float[16], gpuMsAvg = new float[16] };
            try { RtNative.RtQueryStats(ref st); } catch (Exception) { return; }
            if (st.vramBudgetMB <= 0f) return;
            double need = RtVramRule.NeedMB(est, st.rrMB > 1f);
            double free = st.vramBudgetMB - st.vramUsedMB;
            int mb = 0;
            try { mb = SystemInfo.graphicsMemorySize; } catch (Exception) { }
            RtVramRule.Verdict v = RtVramRule.Decide(Redstone.GpuGate.LowVram(mb), st.vramBudgetMB, st.vramUsedMB, need);
            RtModule.Log("[scene] video memory at raid start: " + free.ToString("F0", inv) + " MB free of a " + st.vramBudgetMB.ToString("F0", inv) + " MB budget, RT needs about "
                         + need.ToString("F0", inv) + " MB: " + (v == RtVramRule.Verdict.Ok ? "ok" : v == RtVramRule.Verdict.Warn ? "not enough (16 GB card: notice only)" : "not enough: ray tracing off this raid (card under 16 GB)"));
            if (v == RtVramRule.Verdict.Ok) return;
            if (v == RtVramRule.Verdict.Warn) { Redstone.Notices.Once("rt.vram.low", RtNotices.NotEnoughVram(need, free)); return; }
            Redstone.Notices.Once("rt.vram.off." + Map, RtNotices.VramOffThisRaid(Map, need, free));   // says that ray tracing is off; the settings are not changed
            refuse = true;
        }
    }

    /// <summary>The raid-start free video memory rule (pure; test/VramTest.cs). need = scene estimate + Ray Regeneration and frame
    /// textures while not allocated yet (RtScene.FrameAndRrMB 620: about 290 MB Ray Regeneration + about 320 MB frame textures at
    /// 2293x960) + a 300 MB margin. free = DXGI budget - used. A card under 16 GB: not enough = ray tracing off for this raid (never
    /// push the game into shared memory: Ray Regeneration in shared memory costs tens of ms per frame); a 16 GB card: a notice only.</summary>
    internal static class RtVramRule
    {
        internal enum Verdict { Ok, Warn, Off }

        internal static double NeedMB(double sceneMB, bool frameAllocated) =>
            sceneMB + (frameAllocated ? 0.0 : RtScene.FrameAndRrMB) + RtScene.VramMarginMB;

        internal static Verdict Decide(bool smallCard, double budgetMB, double usedMB, double needMB)
        {
            if (budgetMB <= 0.0) return Verdict.Ok;   // DXGI numbers unknown: not checked
            if (budgetMB - usedMB >= needMB) return Verdict.Ok;
            return smallCard ? Verdict.Off : Verdict.Warn;
        }
    }
}
