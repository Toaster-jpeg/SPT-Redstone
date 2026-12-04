// RtScene.Foliage.cs - trees and bushes in the scene read.
//   FoliageClassify (every kept renderer): every kept alpha-tested submesh's material goes to RtFoliage (the opacity source of all
//     alpha-tested materials); a renderer with a vegetation material and the world mask becomes a foliage instance (mask 0x08).
//   Foliage LOD ("Foliage LOD" 1, the default), decided in the LOD-group pass itself: for a group that would contribute LOD0
//     and whose LOD1 is a mesh, the LOD0 renderers that become foliage are held back (never added) and the group's LOD1 meshes are
//     considered instead; the other LOD0 renderers of the group stay. Forest leaf triangles about halve with no visible change. The
//     result equals the earlier add-then-drop rule (same instances, same log counts) without a second LOD-group search and without
//     dead instances or their unused BLAS.
//   FoliageStep (after the listing): the opacity measurement (RtFoliage.Measure / FinishLoad) and the "[foliage]" log line.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace ToastRT
{
    internal static partial class RtScene
    {
        private static readonly Dictionary<int, int> _fInstOf = new Dictionary<int, int>();   // foliage renderer id -> _insts index
        private static readonly List<int> _fInsts = new List<int>();
        private static int _fLastCount, _fAlphaSeen, _fDroppedVariant = -1;

        // Foliage LOD bookkeeping of one listing
        private static readonly HashSet<int> _fHeld = new HashSet<int>();   // LOD0 foliage renderers held back (their LOD1 went in)
        private static bool _fGroupSwaps, _fLod1;                             // the group being listed can swap; LOD1 meshes being added
        private static int _fGroupFoliage, _fSwapped, _fAdded, _fDropped, _fLod1Instances;
        private static long _fHeldTris, _fLod1Tris;

        private static void FoliageReset()
        {
            _fInstOf.Clear(); _fInsts.Clear(); _fAlphaSeen = 0; _fDroppedVariant = -1; _fLastCount = 0;
            RtFoliage.Reset();
        }

        private static void FoliageListingBegin()
        {
            _fHeld.Clear(); _fGroupSwaps = false; _fLod1 = false;
            _fGroupFoliage = _fSwapped = _fAdded = _fDropped = _fLod1Instances = 0;
            _fHeldTris = _fLod1Tris = 0;
        }

        /// Called by Consider for every kept renderer, after RtSceneFilter.Test filled _subFlags / _matList: registers the kept
        /// alpha-tested submeshes' materials with RtFoliage and turns a vegetation instance's MaskWorld into MaskFoliage.
        static partial void FoliageClassify(MeshRenderer r, ref uint mask)
        {
            Mesh mesh = _curMesh;   // the mesh RtSceneFilter.Test passed for r (Consider sets it; no second GetComponent)
            if (mesh == null) { MeshFilter mf = r.GetComponent<MeshFilter>(); mesh = mf != null ? mf.sharedMesh : null; }
            if (mesh == null) return;
            int subs = mesh.subMeshCount;
            bool vegetation = false;
            for (int k = 0; k < subs && k < _subFlags.Length; k++)
            {
                int f = _subFlags[k];
                if (f < 0 || (f & (int)RtNative.SubAlphaTested) == 0) continue;
                Material m = k < _matList.Count ? _matList[k] : null;
                if (m == null) continue;
                _fAlphaSeen++;
                if (RtFoliage.Register(m, mesh, k)) vegetation = true;
            }
            if (!vegetation || mask != RtNative.MaskWorld) return;
            mask = RtNative.MaskFoliage;
            int id = r.GetInstanceID();
            _fInstOf[id] = _insts.Count;   // the instance Consider adds next
            _fInsts.Add(_insts.Count);
        }

        /// After the classify hooks in Consider: true = do not add this renderer (a LOD0 tree whose group contributes LOD1).
        private static bool FoliageWithheld(MeshRenderer r, uint mask)
        {
            if (mask != RtNative.MaskFoliage) return false;
            if (_fLod1) { _fLod1Instances++; _fLod1Tris += KeptAlphaTriangles(r); return false; }
            if (!_fGroupSwaps) return false;
            int id = r.GetInstanceID();
            _fInstOf.Remove(id);
            if (_fInsts.Count > 0 && _fInsts[_fInsts.Count - 1] == _insts.Count) _fInsts.RemoveAt(_fInsts.Count - 1);
            _fHeld.Add(id);
            _fGroupFoliage++; _fDropped++;
            _fHeldTris += KeptAlphaTriangles(r);
            return true;
        }

        /// A LOD0 renderer of this group was listed before (another group, or another level): a foliage one still decides the swap,
        /// and its instance (if it was added) leaves the scene like the old add-then-drop rule did.
        private static void FoliageSeenAgain(MeshRenderer r)
        {
            if (!_fGroupSwaps) return;
            int id = r.GetInstanceID();
            if (_fHeld.Contains(id)) { _fGroupFoliage++; return; }
            if (!_fInstOf.TryGetValue(id, out int ii)) return;
            _fGroupFoliage++; _fDropped++;
            _fHeldTris += InstanceAlphaTriangles(ii);
            DropInstance(ii);
            _fInstOf.Remove(id);
            _fHeld.Add(id);
        }

        private static void FoliageGroupBegin(bool swaps) { _fGroupSwaps = swaps; _fGroupFoliage = 0; }

        /// End of a group's chosen level: true = it held foliage back, so its LOD1 meshes are added now (ConsiderLod1).
        private static bool FoliageGroupEnd()
        {
            bool swap = _fGroupSwaps && _fGroupFoliage > 0;
            _fGroupSwaps = false;
            if (swap) _fSwapped++;
            return swap;
        }

        private static void ConsiderLod1(MeshRenderer r)
        {
            int before = _insts.Count;
            _fLod1 = true;
            try { Consider(r); }
            finally { _fLod1 = false; }
            _fAdded += _insts.Count - before;
        }

        /// The kept alpha-tested submeshes' triangles of the renderer Test just passed (what LeafTriangles counts for its instance).
        private static long KeptAlphaTriangles(MeshRenderer r)
        {
            Mesh mesh = _curMesh;
            if (mesh == null) { MeshFilter mf = r.GetComponent<MeshFilter>(); mesh = mf != null ? mf.sharedMesh : null; }
            if (mesh == null) return 0;
            long t = 0;
            for (int k = 0; k < mesh.subMeshCount && k < _subFlags.Length; k++)
                if (_subFlags[k] >= 0 && (_subFlags[k] & (int)RtNative.SubAlphaTested) != 0) t += mesh.GetSubMesh(k).indexCount / 3;
            return t;
        }

        private static long InstanceAlphaTriangles(int ii)
        {
            if (ii < 0 || ii >= _insts.Count) return 0;
            Variant va = _variants[_insts[ii].Variant];
            if (va.Mesh == null) return 0;
            long t = 0;
            for (int q = 0; q < va.Subs.Length; q++)
                if ((va.Flags[q] & RtNative.SubAlphaTested) != 0 && va.Subs[q] < va.Mesh.subMeshCount) t += va.Mesh.GetSubMesh(va.Subs[q]).indexCount / 3;
            return t;
        }

        /// After the renderer listing: the opacity measurement (RtFoliage.Measure / FinishLoad) and the "[foliage]" log line.
        private static IEnumerable FoliageStep()
        {
            var sw = Stopwatch.StartNew();
            int lod = RtFoliageConfig.FoliageLod != null ? RtFoliageConfig.FoliageLod.Value : 1;
            long leaf = LeafTriangles(out int instances);
            _fLastCount = instances;
            int lod0Instances = instances - _fLod1Instances + _fDropped;
            long lod0Leaf = leaf - _fLod1Tris + _fHeldTris;
            foreach (object y in RtFoliage.Measure(RtFoliageConfig.OpacitySource != null ? RtFoliageConfig.OpacitySource.Value : 0)) yield return y;
            RtFoliage.FinishLoad();
            string line = "[foliage] map " + Map + ": " + instances + " tree/bush instances (mask 0x08), " + RtFoliage.Count + " alpha-tested materials; Foliage LOD " + lod;
            if (lod == 1)
                line += " (" + _fSwapped + " LOD groups swapped to LOD1, " + _fAdded + " LOD1 instances added, " + _fDropped + " of " + lod0Instances + " LOD0 instances dropped)";
            line += "; leaf triangles instanced " + (leaf / 1e6).ToString("F2") + " M";
            if (lod == 1) line += " (LOD0 would be " + (lod0Leaf / 1e6).ToString("F2") + " M)";
            line += "; step " + sw.Elapsed.TotalMilliseconds.ToString("F0") + " ms wall; no terrain-tree step (every tree is a GameObject)";
            RtModule.Log(line);
            _fInstOf.Clear(); _fHeld.Clear();
        }

        /// Point an instance at an empty variant: the instance pass drops it like an instance of a skipped mesh.
        private static void DropInstance(int ii)
        {
            if (ii < 0 || ii >= _insts.Count) return;
            if (_fDroppedVariant < 0)
            {
                _fDroppedVariant = _variants.Count;
                _variants.Add(new Variant { Mesh = null, Subs = new int[0], Flags = new uint[0], Final = new bool[0] });
            }
            Inst it = _insts[ii];
            it.Variant = _fDroppedVariant;
            _insts[ii] = it;
        }

        /// Sum over the foliage instances still in of their alpha-tested submeshes' triangles.
        private static long LeafTriangles(out int instances)
        {
            long sum = 0; instances = 0;
            var perVariant = new Dictionary<int, long>();
            for (int i = 0; i < _insts.Count; i++)
            {
                Inst it = _insts[i];
                if (it.Mask != RtNative.MaskFoliage || it.Variant == _fDroppedVariant) continue;
                instances++;
                if (!perVariant.TryGetValue(it.Variant, out long t))
                {
                    t = 0;
                    Variant va = _variants[it.Variant];
                    if (va.Mesh != null)
                        for (int q = 0; q < va.Subs.Length; q++)
                            if ((va.Flags[q] & RtNative.SubAlphaTested) != 0 && va.Subs[q] < va.Mesh.subMeshCount) t += va.Mesh.GetSubMesh(va.Subs[q]).indexCount / 3;
                    perVariant[it.Variant] = t;
                }
                sum += t;
            }
            return sum;
        }
    }
}
