// RtScene.Dynamic.cs - the scene-load half of characters and doors (the per-frame half is RtDynamic.cs).
// Hook order inside RtScene.Run: Consider -> DynamicFilter (skip cause "Dynamic") -> FoliageClassify/DynamicClassify -> _insts.Add
// -> OnInstanceAdded(r, enumeration index); after the terrain CPU meshes: DynamicAddMeshes (RtSceneAddCpuMesh is legal there);
// instance pass: OnInstanceRow(enumeration index, row) before each row is written, DynamicAppend after the terrain rows (may grow
// inst), OnInstancesAdded(first global instance index) after RtSceneAddInstances; EndRaid: DynamicEndRaid.
//
//   DynamicCensus  : (the read's census, before the first Consider) the door roots from the walk's WorldInteractiveObjects and
//                    the MeshRenderers under every active Player / Corpse on the map, sliced on the read's step clock: no
//                    whole-scene search and no per-renderer parent walk (1.4; the search was a 95-142 ms frame at raid start).
//   DynamicFilter  : a MeshRenderer under a Player or a Corpse (gear, weapons, held items on a world layer) never enters the
//                    static scene (characters come as proxies instead).
//   DynamicClassify: a MeshRenderer under a WorldInteractiveObject (Door, KeycardDoor, SlidingDoor, Switch, containers with
//                    lids, car trunks ...) is a door part: mask RT_MASK_DOOR. Its innermost WIO is its root.
//   OnInstanceAdded: door part -> (root, matrix relative to the root at this moment) - the TLAS gets the part where it is now,
//                    so root x rel reproduces it, and any later root move (DoorRandomizer's flips after our read, Fika's door
//                    sync, a player opening it) is caught by comparing the root with its matrix at this moment.
//   DynamicAppend  : the proxy pool (320 capsule + 192 box instances, mask 0, one grey material row of albedo 0.25), then, when
//                    the DLL announces real character shapes, RT_SKIN_MAX_SLOTS hidden skin slot rows (RtSkin.RowsToReserve).
using System.Collections;
using System.Collections.Generic;
using EFT;
using EFT.Interactive;
using UnityEngine;

namespace ToastRT
{
    internal static partial class RtScene
    {
        private static Dictionary<int, int> _dynRootOf;                 // MeshRenderer instance id -> index in _dynRoots
        private static readonly List<Transform> _dynRoots = new List<Transform>();
        private static readonly List<string> _dynKinds = new List<string>();
        private static readonly List<Matrix4x4> _dynRootAtLoad = new List<Matrix4x4>();
        private static readonly List<int> _dynPartRoot = new List<int>(), _dynPartEnum = new List<int>(), _dynPartRow = new List<int>();
        private static readonly List<Matrix4x4> _dynPartRel = new List<Matrix4x4>();
        private static readonly List<Renderer> _dynPartR = new List<Renderer>();
        private static readonly Dictionary<int, int> _dynPartOfEnum = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> _dynRootSeen = new Dictionary<int, int>();   // WIO instance id -> _dynRoots index
        private static int _dynPoolNi = -1, _dynSkipped, _dynLastSeen;
        private static int _dynSkinNi = -1;                             // skinned characters: first skin slot row (local index)
        private static HashSet<int> _dynCharParts;                      // MeshRenderer ids under an active Player / Corpse (census)

        /// A new read starts with ClearLists (_renderersSeen back to 0): drop what the previous read collected.
        private static void DynamicRunCheck()
        {
            if (_renderersSeen < _dynLastSeen) DynamicReset();
            _dynLastSeen = _renderersSeen;
        }

        private static void DynamicReset()
        {
            _dynRootOf = null;
            _dynRoots.Clear(); _dynKinds.Clear(); _dynRootAtLoad.Clear();
            _dynPartRoot.Clear(); _dynPartEnum.Clear(); _dynPartRow.Clear(); _dynPartRel.Clear(); _dynPartR.Clear();
            _dynPartOfEnum.Clear(); _dynRootSeen.Clear();
            _dynPoolNi = -1; _dynSkipped = 0; _dynLastSeen = 0; _dynSkinNi = -1;
            _dynCharParts = null;
        }

        private static int DynamicRootCount => _dynRoots.Count;
        private static int DynamicPartCount => _dynRootOf != null ? _dynRootOf.Count : 0;
        private static int DynamicCharPartCount => _dynCharParts != null ? _dynCharParts.Count : 0;

        /// The read's census hands over its WorldInteractiveObjects and its Players / Corpses (MonoBehaviours of the walk, inactive
        /// included): the door-root map (innermost WIO of each MeshRenderer, as DynamicCollectRoots) and the character-part set,
        /// sliced on the read's clock. Runs before the first Consider of the read.
        private static IEnumerable DynamicCensus(List<WorldInteractiveObject> wios, List<MonoBehaviour> chars, StepClock clk)
        {
            DynamicReset();
            var parts = new List<MeshRenderer>();
            var charParts = new HashSet<int>();
            for (int i = 0; i < chars.Count; i++)
            {
                MonoBehaviour c = chars[i];
                // GetComponentInParent<Player / Corpse>() (the earlier per-renderer test) finds only components on active objects
                if (c == null || !c.gameObject.activeInHierarchy) continue;
                c.GetComponentsInChildren(true, parts);
                for (int k = 0; k < parts.Count; k++) if (parts[k] != null) charParts.Add(parts[k].GetInstanceID());
                if (clk.DueAt("census: character parts")) { clk.Pause(c); yield return null; clk.Resume(); }
            }
            var dynRootOf = new Dictionary<int, int>(8192);
            var owner = new Dictionary<int, WorldInteractiveObject>(8192);
            for (int i = 0; i < wios.Count; i++)
            {
                WorldInteractiveObject w = wios[i];
                if (w == null) continue;
                w.GetComponentsInChildren(true, parts);
                for (int k = 0; k < parts.Count; k++)
                {
                    MeshRenderer mr = parts[k];
                    if (mr == null) continue;
                    int id = mr.GetInstanceID();
                    if (owner.TryGetValue(id, out WorldInteractiveObject o) && o != null && !w.transform.IsChildOf(o.transform)) continue;
                    owner[id] = w;
                }
                if (clk.DueAt("census: door parts")) { clk.Pause(w); yield return null; clk.Resume(); }
            }
            parts.Clear();
            foreach (var kv in owner)
            {
                WorldInteractiveObject w = kv.Value;
                int wid = w.GetInstanceID();
                if (!_dynRootSeen.TryGetValue(wid, out int ri))
                {
                    ri = _dynRoots.Count;
                    _dynRoots.Add(w.transform);
                    _dynKinds.Add(w.GetType().Name);
                    _dynRootAtLoad.Add(w.transform.localToWorldMatrix);
                    _dynRootSeen[wid] = ri;
                }
                dynRootOf[kv.Key] = ri;
            }
            _dynRootOf = dynRootOf;
            _dynCharParts = charParts;
            _dynLastSeen = _renderersSeen;
        }

        /// Every WorldInteractiveObject of the loaded scenes and the MeshRenderers below it (innermost WIO wins). Fallback only:
        /// the read's census (DynamicCensus) normally made the map already.
        private static void DynamicCollectRoots()
        {
            _dynRootOf = new Dictionary<int, int>(8192);
            var owner = new Dictionary<int, WorldInteractiveObject>(8192);
            foreach (WorldInteractiveObject w in Resources.FindObjectsOfTypeAll<WorldInteractiveObject>())
            {
                if (w == null || !w.gameObject.scene.IsValid()) continue;
                foreach (MeshRenderer mr in w.GetComponentsInChildren<MeshRenderer>(true))
                {
                    int id = mr.GetInstanceID();
                    if (owner.TryGetValue(id, out WorldInteractiveObject o) && o != null && !w.transform.IsChildOf(o.transform)) continue;
                    owner[id] = w;
                }
            }
            foreach (var kv in owner)
            {
                WorldInteractiveObject w = kv.Value;
                int wid = w.GetInstanceID();
                if (!_dynRootSeen.TryGetValue(wid, out int ri))
                {
                    ri = _dynRoots.Count;
                    _dynRoots.Add(w.transform);
                    _dynKinds.Add(w.GetType().Name);
                    _dynRootAtLoad.Add(w.transform.localToWorldMatrix);
                    _dynRootSeen[wid] = ri;
                }
                _dynRootOf[kv.Key] = ri;
            }
        }

        static partial void DynamicFilter(MeshRenderer r, ref bool skip)
        {
            DynamicRunCheck();
            bool under = _dynCharParts != null ? _dynCharParts.Contains(r.GetInstanceID())
                                               : r.GetComponentInParent<Player>() != null || r.GetComponentInParent<Corpse>() != null;
            if (under) { skip = true; _dynSkipped++; }
        }

        static partial void DynamicClassify(MeshRenderer r, ref uint mask)
        {
            DynamicRunCheck();
            if (_dynRootOf == null) DynamicCollectRoots();
            if (_dynRootOf.ContainsKey(r.GetInstanceID()) && mask == RtNative.MaskWorld) mask = RtNative.MaskDoor;
        }

        static partial void OnInstanceAdded(MeshRenderer r, int inst)
        {
            DynamicRunCheck();
            if (_dynRootOf == null) DynamicCollectRoots();
            if (!_dynRootOf.TryGetValue(r.GetInstanceID(), out int ri)) return;
            if (_insts[inst].Mask != RtNative.MaskDoor) return;          // a fixture / other category under a WIO stays static
            Transform root = _dynRoots[ri];
            // rel from the root's matrix at this moment (the part's L2W was read in this same call); the root's "as loaded"
            // matrix stays the one read when the roots were collected: if the root moved in between, the first frame after
            // READY sees a difference and re-sends every part (correct either way)
            Matrix4x4 rootNow = root.localToWorldMatrix;
            _dynPartOfEnum[inst] = _dynPartRoot.Count;
            _dynPartRoot.Add(ri); _dynPartEnum.Add(inst); _dynPartRow.Add(-1);
            _dynPartRel.Add(rootNow.inverse * _insts[inst].L2W);
            _dynPartR.Add(r);
        }

        static partial void DynamicAddMeshes()
        {
            RtDynamic.CapsuleMesh = RtDynamic.BoxMesh = -1;
            RtProxies.Capsule(out float[] cp, out uint[] ci);
            RtProxies.Box(out float[] bp, out uint[] bi);
            int c = RtNative.RtSceneAddCpuMesh(cp, cp.Length / 3, ci, ci.Length);
            int b = RtNative.RtSceneAddCpuMesh(bp, bp.Length / 3, bi, bi.Length);
            if (c < 0 || b < 0) { RtModule.Log("[dynamic] proxy meshes refused (" + c + ", " + b + "): no characters this raid"); return; }
            RtDynamic.CapsuleMesh = c; RtDynamic.BoxMesh = b;
        }

        static partial void OnInstanceRow(int inst, int row)
        {
            if (_dynPartOfEnum.TryGetValue(inst, out int k)) _dynPartRow[k] = row;
        }

        static partial void DynamicAppend(ref RtInstanceDesc[] inst, ref int ni, List<RtMaterialDesc> mats)
        {
            _dynPoolNi = -1; _dynSkinNi = -1;
            if (RtDynamic.CapsuleMesh < 0 || RtDynamic.BoxMesh < 0) return;
            int grey = mats.Count;
            mats.Add(new RtMaterialDesc { r = 0.25f, g = 0.25f, b = 0.25f, flags = 0u });
            if (inst.Length < ni + RtDynamic.Pool) System.Array.Resize(ref inst, ni + RtDynamic.Pool);
            Matrix4x4 parked = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(0.01f, 0.01f, 0.01f));
            _dynPoolNi = ni;
            for (int s = 0; s < RtDynamic.Pool; s++)
                inst[ni++] = Instance(parked, s < RtDynamic.PoolCaps ? RtDynamic.CapsuleMesh : RtDynamic.BoxMesh, grey, 0u, 0u);

            // ---- skinned characters: hidden slot rows (flags RT_INST_SKIN_SLOT, meshIndex = slot number 0..47 each once; mask,
            // transform and material are ignored by native). Reserved whenever the DLL supports them, whatever the settings: 48
            // hidden rows cost next to nothing, and the real-shape settings can then be switched on during a raid.
            int skinRows = RtSkin.RowsToReserve(RtHost.NativeSkin);
            if (skinRows > 0)
            {
                if (inst.Length < ni + skinRows) System.Array.Resize(ref inst, ni + skinRows);
                _dynSkinNi = ni;
                for (int s = 0; s < skinRows; s++) inst[ni++] = RtSkin.SlotRow(s, grey);
            }
            // ---- end skinned characters
        }

        static partial void OnInstancesAdded(int firstInstance)
        {
            var partInst = new List<int>(_dynPartRow.Count);
            var partRoot = new List<int>(_dynPartRow.Count);
            var partRel = new List<Matrix4x4>(_dynPartRow.Count);
            var partR = new List<Renderer>(_dynPartRow.Count);
            for (int k = 0; k < _dynPartRow.Count; k++)
            {
                if (_dynPartRow[k] < 0) continue;                         // dropped (mesh skipped at the pointer pass)
                partInst.Add(firstInstance + _dynPartRow[k]); partRoot.Add(_dynPartRoot[k]); partRel.Add(_dynPartRel[k]); partR.Add(_dynPartR[k]);
            }
            RtDynamic.Setup(_dynPoolNi >= 0 ? firstInstance + _dynPoolNi : -1, _dynRoots, _dynKinds, partRoot, partInst, partRel, partR,
                            _dynRootAtLoad, _dynSkipped);
            RtSkin.Setup(_dynSkinNi >= 0 ? firstInstance + _dynSkinNi : -1);   // skinned characters: global index of slot row 0
            DynamicReset();
        }

        static partial void DynamicEndRaid()
        {
            RtDynamic.EndRaid();
            RtDynamic.CapsuleMesh = RtDynamic.BoxMesh = -1;
            DynamicReset();
        }
    }
}
