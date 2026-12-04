// RtDynamic.cs - characters, corpses and doors as moving instances of the ray-traced scene.
// Called from: RtConfig.FrameFlags/ShaderFlags (ORed in), RtCamera.Fill (FillConstants after g.sun), RtCamera.PreRender
// (Submit after RtSubmitFrame), RtScene.Dynamic.cs (scene upload: Setup, EndRaid).
//
// Per frame (zero GC allocations):
//   Camera.onPreCull of the FPS camera: two IJobParallelForTransform jobs are scheduled. The bone pose is final there
//     (after PostLateUpdate.UpdateAllSkinnedMeshes; EuphoriaStylePhysics adds its flinch just before that and removes it
//     at EarlyUpdate, so a pose read in LateUpdate would be one flinch stale).
//       ProxyJob: 512 pool slots, world = bone.localToWorld x Local; flags a slot that moved > 1 cm / ~0.5 deg since sent.
//       RootJob : every tracked door root (WorldInteractiveObject); flags a root whose matrix differs from the one last sent.
//   RtCamera.PreRender -> Submit: completes both, copies the flags out (memcpy), builds the RtInstanceUpdate list:
//     proxies first, then the parts of moved door roots (root x the part's matrix relative to the root at hand-over; mask 0
//     for a part whose renderer was switched off, e.g. a breached door's "Off" pieces) up to RT_MAX_DYN_UPDATES in total
//     (the rest of a big catch-up, e.g. DoorRandomizer's flips right after the scene was built, waits for the next frame,
//     round-robin), and one RtSceneUpdateInstances call.
// Every 0.5 s: the character set (GameWorld.AllAlivePlayersList minus the alive local player, keyed by ProfileId; a player
//   that left the list while its GameObject lives on is a corpse (same bones, moved by the ragdoll); the local player's
//   corpse too), alive before corpses, nearest first, tiers 15 / 6 / 1 shapes by distance (< 20 m / < 35 m / beyond),
//   corpses only within 30 m, "Characters" 1 = 8 / 2 = 32 characters, the pool is 320 capsule + 192 box instances.
//   Skinned characters: the same set is offered to RtSkin first; a character RtSkin shows with its real shape (its body slot
//   SHOWN or SHOWN_OLD) gets no capsules; when its real shape goes away or fails, RtSkin asks for a refresh and the capsules
//   come back. Without the native feature RtSkin.Real is always false: exactly the capsule behaviour.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Comfort.Common;
using EFT;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Jobs;

namespace ToastRT
{
    internal static class RtDynamic
    {
        internal const int PoolCaps = 320, PoolBoxes = 192, Pool = PoolCaps + PoolBoxes;
        private const float RefreshSeconds = 0.5f, NearM = 20f, MidM = 35f, CorpseM = 30f, FpMotionDepth = 0.7f;
        private const int MaxPerFrame = RtNative.MaxDynUpdates;

        // ------------------------------------------------------------------ scene upload data (RtScene.Dynamic.cs)
        internal static int CapsuleMesh = -1, BoxMesh = -1;
        private static bool _setup;
        private static int _poolFirst = -1;
        private static Transform[] _roots = new Transform[0];
        private static string[] _rootKinds = new string[0];
        private static int[] _partFirst = new int[0], _partCount = new int[0];   // per root: range in the part arrays
        private static int[] _partInst = new int[0];
        private static Matrix4x4[] _partRel = new Matrix4x4[0];
        private static Renderer[] _partR = new Renderer[0];
        private static uint[] _partMask = new uint[0];                           // last mask sent (RtNative.MaskDoor or 0)
        private static Matrix4x4[] _rootAtLoad = new Matrix4x4[0];
        private static int _skipDynamic;

        // ------------------------------------------------------------------ runtime
        private sealed class Ch
        {
            internal string Id;
            internal Player P;
            internal PlayerBones Pb;
            internal Transform RefT;
            internal RtProxySet Set;
            internal bool Alive, Seen, Active;
            internal float Dist;
            internal int Tier;            // 0 none, 1 near, 2 mid, 3 far
            internal int[] Slots = new int[16];
            internal int NSlots;
        }
        private static readonly Dictionary<string, Ch> _chars = new Dictionary<string, Ch>();
        private static readonly List<Ch> _order = new List<Ch>(64);
        private static readonly List<string> _drop = new List<string>(16);
        private static readonly ChCompare _cmp = new ChCompare();
        private static readonly Stack<int> _freeCaps = new Stack<int>(PoolCaps), _freeBoxes = new Stack<int>(PoolBoxes);
        private static readonly bool[] _slotUsed = new bool[Pool], _slotHide = new bool[Pool], _slotShow = new bool[Pool], _slotShown = new bool[Pool];
        private static readonly int[] _slotTier = new int[Pool];
        private static readonly bool[] _slotCorpse = new bool[Pool];

        private static TransformAccessArray _pTaa, _rTaa;
        private static NativeArray<Matrix4x4> _pLocal, _pLast, _rLast, _rNow;
        private static NativeArray<byte> _pActive, _pChanged, _rChanged;
        private static NativeArray<RtInstanceUpdate> _pOut;
        private static Unity.Jobs.JobHandle _handle;
        private static bool _scheduled, _haveJobs;
        private static GameObject _dummy;
        private static readonly byte[] _pChg = new byte[Pool];
        private static byte[] _rChg = new byte[0];
        private static bool[] _rMoving = new bool[0];
        private static int[] _rMoveFrames = new int[0];
        private static int _moveLogs, _startsThisFrame;
        private static readonly RtInstanceUpdate[] _upd = new RtInstanceUpdate[MaxPerFrame];
        private static int _rootCursor;
        private static float _nextRefresh;
        private static bool _dumped;
        private static Camera _cam;
        private static Material _lineMat;
        private static bool _hooked;
        private static int _errors, _activeSlots;
        private static bool _proxyJobRan, _rootJobRan;

        // stats (10 s window)
        private static float _nextLog;
        private static long _ticks, _ticksMax;
        private static int _frames, _updSum, _updPeak, _doorParts, _doorRoots;
        private static int _catchRoots = -1, _catchParts, _catchFrames, _catchLeft;   // the first frames after the scene is ready
        private static bool _catching;

        internal static bool SunSeesCharacters =>
            RtFrame.B(RtDynamicConfig.DebugShowProxies, false)
            || (RtFrame.B(RtDynamicConfig.CharactersInSunShadows, false) && RtFrame.I(RtConfig.SunApplyMode, 1) == 2);

        private static bool Ready => _setup && RtScene.State == RtNative.SceneReady;

        internal static uint FrameFlags() => Ready ? RtNative.FfDynamic : 0u;                            // RT_FF_DYNAMIC
        internal static uint ShaderFlags() => RtFrame.B(RtDynamicConfig.FpMotionFix, false) ? RtNative.CfFpMotion : 0u;   // RT_CF_FP_MOTION

        internal static void FillConstants(ref RtFrameConstants g)
        {
            g.dyn = new Vector4(FpMotionDepth, Mathf.Clamp(RtFrame.I(RtDynamicConfig.RebuildEvery, 120), 0, 600), 0f, 0f);
            g.reserved0 = default(RtUInt4);
            g.reserved1 = Vector4.zero;
            // gMasks are filled by RtRays.FillConstants (called before this), which ORs RtNative.MaskCharacter into the sun
            // mask when SunSeesCharacters.
        }

        // ------------------------------------------------------------------ scene upload (RtScene.Dynamic.cs, main thread)

        /// After RtSceneAddInstances: the pool's first global instance index and the door parts (global index, root, rel).
        internal static void Setup(int poolFirst, List<Transform> roots, List<string> kinds, List<int> partRoot, List<int> partInst,
                                   List<Matrix4x4> partRel, List<Renderer> partR, List<Matrix4x4> rootAtLoad, int skipDynamic)
        {
            EndRaid();
            _poolFirst = poolFirst;
            _skipDynamic = skipDynamic;
            int nr = roots.Count, np = partInst.Count;
            // parts grouped by root (counting sort)
            _roots = roots.ToArray(); _rootKinds = kinds.ToArray(); _rootAtLoad = rootAtLoad.ToArray();
            _partFirst = new int[nr]; _partCount = new int[nr];
            for (int i = 0; i < np; i++) _partCount[partRoot[i]]++;
            for (int r = 1; r < nr; r++) _partFirst[r] = _partFirst[r - 1] + _partCount[r - 1];
            var fill = new int[nr];
            _partInst = new int[np]; _partRel = new Matrix4x4[np]; _partR = new Renderer[np]; _partMask = new uint[np];
            for (int i = 0; i < np; i++)
            {
                int r = partRoot[i], k = _partFirst[r] + fill[r]++;
                _partInst[k] = partInst[i]; _partRel[k] = partRel[i]; _partR[k] = partR[i]; _partMask[k] = RtNative.MaskDoor;
            }
            _rChg = new byte[nr]; _rMoving = new bool[nr]; _rMoveFrames = new int[nr]; _moveLogs = 0;
            _setup = poolFirst >= 0 || nr > 0;
        }

        private static void Start()
        {
            // native containers + transform arrays (once per raid, at the first frame with a ready scene)
            _dummy = new GameObject("SPT-Redstone RT dynamic dummy") { hideFlags = HideFlags.HideAndDontSave };
            UnityEngine.Object.DontDestroyOnLoad(_dummy);
            var t = new Transform[Pool];
            for (int i = 0; i < Pool; i++) t[i] = _dummy.transform;
            _pTaa = new TransformAccessArray(t, 16);
            _pLocal = new NativeArray<Matrix4x4>(Pool, Allocator.Persistent);
            _pLast = new NativeArray<Matrix4x4>(Pool, Allocator.Persistent);
            _pActive = new NativeArray<byte>(Pool, Allocator.Persistent);
            _pChanged = new NativeArray<byte>(Pool, Allocator.Persistent);
            _pOut = new NativeArray<RtInstanceUpdate>(Pool, Allocator.Persistent);
            int nr = _roots.Length;
            var rt = new Transform[nr];
            for (int i = 0; i < nr; i++) rt[i] = _roots[i] != null ? _roots[i] : _dummy.transform;
            _rTaa = new TransformAccessArray(rt, 16);
            _rLast = new NativeArray<Matrix4x4>(Math.Max(nr, 1), Allocator.Persistent);
            _rNow = new NativeArray<Matrix4x4>(Math.Max(nr, 1), Allocator.Persistent);
            _rChanged = new NativeArray<byte>(Math.Max(nr, 1), Allocator.Persistent);
            for (int i = 0; i < nr; i++) _rLast[i] = _rootAtLoad[i];
            _haveJobs = true;
            _freeCaps.Clear(); _freeBoxes.Clear();
            for (int i = PoolCaps - 1; i >= 0; i--) _freeCaps.Push(i);
            for (int i = Pool - 1; i >= PoolCaps; i--) _freeBoxes.Push(i);
            _activeSlots = 0;
            Array.Clear(_slotUsed, 0, Pool); Array.Clear(_slotHide, 0, Pool); Array.Clear(_slotShow, 0, Pool); Array.Clear(_slotShown, 0, Pool);
            if (!_hooked) { Camera.onPreCull += OnPreCull; Camera.onPostRender += OnPostRender; _hooked = true; }
            _nextRefresh = 0f; _nextLog = Time.realtimeSinceStartup + 10f;
            _catching = true; _catchRoots = -1; _catchParts = 0; _catchFrames = 0;
            int parts = _partInst.Length, doors = 0;
            var kinds = new Dictionary<string, int>();
            for (int i = 0; i < nr; i++)
            {
                if (_partCount[i] == 0) continue;
                doors++;
                kinds.TryGetValue(_rootKinds[i], out int c); kinds[_rootKinds[i]] = c + 1;
            }
            var ks = new System.Text.StringBuilder();
            foreach (var kv in kinds) ks.Append(ks.Length > 0 ? ", " : "").Append(kv.Value).Append(' ').Append(kv.Key);
            RtModule.Log("[dynamic] " + parts + " door parts of " + doors + " doors tracked (" + ks + "), pool " + Pool + " proxies ("
                         + PoolCaps + " capsule + " + PoolBoxes + " box, instances " + _poolFirst + ".." + (_poolFirst + Pool - 1)
                         + (CapsuleMesh < 0 || BoxMesh < 0 ? ", no proxy meshes: characters off" : "") + "); static scene skip 'dynamic' " + _skipDynamic);
        }

        internal static void EndRaid()
        {
            RtSkin.EndRaid();   // skinned characters: slots, pose job and cached meshes
            try { _handle.Complete(); } catch (Exception) { }
            _scheduled = false;
            if (_haveJobs)
            {
                try
                {
                    if (_pTaa.isCreated) _pTaa.Dispose();
                    if (_rTaa.isCreated) _rTaa.Dispose();
                    _pLocal.Dispose(); _pLast.Dispose(); _pActive.Dispose(); _pChanged.Dispose(); _pOut.Dispose();
                    _rLast.Dispose(); _rNow.Dispose(); _rChanged.Dispose();
                }
                catch (Exception e) { RtModule.Log("[dynamic] dispose: " + e.Message); }
                _haveJobs = false;
            }
            if (_dummy != null) { UnityEngine.Object.Destroy(_dummy); _dummy = null; }
            if (_hooked) { Camera.onPreCull -= OnPreCull; Camera.onPostRender -= OnPostRender; _hooked = false; }
            _chars.Clear(); _order.Clear();
            _setup = false; _poolFirst = -1; _dumped = false;
            _roots = new Transform[0]; _rootKinds = new string[0]; _partFirst = new int[0]; _partCount = new int[0];
            _partInst = new int[0]; _partRel = new Matrix4x4[0]; _partR = new Renderer[0]; _partMask = new uint[0]; _rootAtLoad = new Matrix4x4[0];
            _rChg = new byte[0]; _rMoving = new bool[0]; _rMoveFrames = new int[0];
        }

        // ------------------------------------------------------------------ jobs

        private struct ProxyJob : IJobParallelForTransform
        {
            [ReadOnly] public NativeArray<Matrix4x4> Local;
            [ReadOnly] public NativeArray<byte> Active;
            public NativeArray<Matrix4x4> Last;
            public NativeArray<RtInstanceUpdate> Out;
            public NativeArray<byte> Changed;

            public void Execute(int i, TransformAccess t)
            {
                if (Active[i] == 0) { Changed[i] = 0; return; }
                Matrix4x4 m = t.localToWorldMatrix * Local[i];
                Matrix4x4 l = Last[i];
                float dx = m.m03 - l.m03, dy = m.m13 - l.m13, dz = m.m23 - l.m23;
                bool moved = dx * dx + dy * dy + dz * dz > 1e-4f
                    || Mathf.Abs(m.m00 - l.m00) > 0.002f || Mathf.Abs(m.m01 - l.m01) > 0.002f || Mathf.Abs(m.m02 - l.m02) > 0.002f
                    || Mathf.Abs(m.m10 - l.m10) > 0.002f || Mathf.Abs(m.m11 - l.m11) > 0.002f || Mathf.Abs(m.m12 - l.m12) > 0.002f
                    || Mathf.Abs(m.m20 - l.m20) > 0.002f || Mathf.Abs(m.m21 - l.m21) > 0.002f || Mathf.Abs(m.m22 - l.m22) > 0.002f;
                if (!moved) { Changed[i] = 0; return; }
                Last[i] = m;
                Out[i] = new RtInstanceUpdate
                {
                    t00 = m.m00, t01 = m.m01, t02 = m.m02, t03 = m.m03,
                    t10 = m.m10, t11 = m.m11, t12 = m.m12, t13 = m.m13,
                    t20 = m.m20, t21 = m.m21, t22 = m.m22, t23 = m.m23,
                };
                Changed[i] = 1;
            }
        }

        private struct RootJob : IJobParallelForTransform
        {
            [ReadOnly] public NativeArray<Matrix4x4> Last;
            public NativeArray<Matrix4x4> Now;
            public NativeArray<byte> Changed;

            public void Execute(int i, TransformAccess t)
            {
                Matrix4x4 m = t.localToWorldMatrix;
                Now[i] = m;
                Matrix4x4 l = Last[i];
                bool c = false;   // 1 mm / ~0.01 deg: some roots are re-set by game code every frame with float noise > 1e-5
                for (int k = 0; k < 9 && !c; k++) c = Mathf.Abs(m[k % 3, k / 3] - l[k % 3, k / 3]) > 2e-4f;
                for (int k = 0; k < 3 && !c; k++) c = Mathf.Abs(m[k, 3] - l[k, 3]) > 1e-3f;
                Changed[i] = c ? (byte)1 : (byte)0;
            }
        }

        private static void Schedule()
        {
            _handle.Complete();
            Unity.Jobs.JobHandle h = default(Unity.Jobs.JobHandle);
            _proxyJobRan = _activeSlots > 0;
            if (_proxyJobRan)
            {
                var pj = new ProxyJob { Local = _pLocal, Active = _pActive, Last = _pLast, Out = _pOut, Changed = _pChanged };
                h = pj.ScheduleReadOnly(_pTaa, 32);   // 1.4: it only reads the transforms: batches on every worker, not one worker per hierarchy root (as in RtSkin)
            }
            if (_roots.Length > 0 && RtFrame.B(RtDynamicConfig.MovingDoors, true))
            {
                var rj = new RootJob { Last = _rLast, Now = _rNow, Changed = _rChanged };
                h = Unity.Jobs.JobHandle.CombineDependencies(h, rj.ScheduleReadOnly(_rTaa, 64));   // 1.4: read-only, as above
                _rootJobRan = true;
            }
            else _rootJobRan = false;
            _handle = h;
            Unity.Jobs.JobHandle.ScheduleBatchedJobs();
            _scheduled = true;
        }

        private static void OnPreCull(Camera c)
        {
            try
            {
                if (!_haveJobs || c == null || c != RtFrame.Cam || !Ready) return;
                long t0 = Stopwatch.GetTimestamp();
                Schedule();
                _ticks += Stopwatch.GetTimestamp() - t0;
                RtHitch.End(t0, "dynamic.precull"); long h = RtHitch.Begin();
                RtSkin.Schedule();   // skinned characters: the pose job, same point (timed by RtSkin itself)
                RtHitch.End(h, "skin.schedule");
            }
            catch (Exception e) { RtModule.Log("[dynamic] onPreCull: " + e.Message); }
        }

        // ------------------------------------------------------------------ per frame (RtCamera.PreRender, after RtSubmitFrame)

        internal static void Submit(Camera cam)
        {
            if (!Ready) return;
            long t0 = Stopwatch.GetTimestamp();
            try { SubmitInner(cam); }
            catch (Exception e) { if (_errors++ < 5) RtModule.Log("[dynamic] Submit: " + e); }
            long dt = Stopwatch.GetTimestamp() - t0;
            _ticks += dt;
            _frames++;
            if (dt > _ticksMax) _ticksMax = dt;
        }

        private static void SubmitInner(Camera cam)
        {
            if (!_haveJobs) Start();
            _cam = cam;
            if (!_scheduled) Schedule();
            _handle.Complete();
            _scheduled = false;
            int n = 0;

            // proxies (only when the pool exists)
            bool chars = CapsuleMesh >= 0 && BoxMesh >= 0 && _poolFirst >= 0;
            if (chars)
            {
                if (_proxyJobRan) _pChanged.CopyTo(_pChg);   // 1.4: _pOut is read only where a slot changed (no 32 KB copy per frame)
                else Array.Clear(_pChg, 0, Pool);
                for (int s = 0; s < Pool; s++)
                {
                    if (_slotHide[s])
                    {
                        _slotHide[s] = false; _slotShown[s] = false;
                        _upd[n++] = new RtInstanceUpdate { instance = _poolFirst + s, mask = 0u, flags = RtNative.UpdMask };
                        continue;
                    }
                    if (_pChg[s] == 0) continue;
                    RtInstanceUpdate u = _pOut[s];
                    u.instance = _poolFirst + s;
                    u.flags = RtNative.UpdTransform;
                    if (!_slotShown[s]) { u.flags |= RtNative.UpdMask; u.mask = RtNative.MaskCharacter; _slotShown[s] = true; }
                    _upd[n++] = u;
                }
            }
            int fromProxies = n;

            // doors: parts of moved roots, round-robin under the per-frame budget
            int nr = _roots.Length, doorParts = 0, doorRoots = 0, left = 0;
            if (nr > 0 && _rootJobRan)
            {
                _rChanged.CopyTo(_rChg);
                int start = _rootCursor;
                for (int k = 0; k < nr; k++)
                {
                    int r = (start + k) % nr;
                    if (_rChg[r] == 0 || _partCount[r] == 0)
                    {
                        if (_rMoving[r] && _rChg[r] == 0)
                        {
                            _rMoving[r] = false;
                            if (_moveLogs < 120 && cam != null && _roots[r] != null && (_roots[r].position - cam.transform.position).sqrMagnitude < 1600f) { _moveLogs++; RtModule.Log("[dynamic] door " + _rootKinds[r] + " '" + (_roots[r] != null ? _roots[r].name : "?") + "' stopped at frame " + Time.frameCount + " after " + _rMoveFrames[r] + " frames of updates (" + DateTime.UtcNow.ToString("HH:mm:ss.fff") + " UTC)"); }
                        }
                        continue;
                    }
                    if (_roots[r] == null) { _rChg[r] = 0; continue; }
                    if (n + _partCount[r] > MaxPerFrame) { left++; if (left == 1) _rootCursor = r; continue; }
                    Matrix4x4 m = _rNow[r];
                    int f = _partFirst[r], e = f + _partCount[r];
                    for (int i = f; i < e; i++)
                    {
                        Matrix4x4 w = m * _partRel[i];
                        uint mask = _partMask[i];
                        if (!_rMoving[r] || (_rMoveFrames[r] & 7) == 0)
                        {
                            Renderer pr = _partR[i];
                            mask = pr != null && pr.enabled && pr.gameObject.activeInHierarchy ? RtNative.MaskDoor : 0u;
                        }
                        var u = new RtInstanceUpdate
                        {
                            t00 = w.m00, t01 = w.m01, t02 = w.m02, t03 = w.m03,
                            t10 = w.m10, t11 = w.m11, t12 = w.m12, t13 = w.m13,
                            t20 = w.m20, t21 = w.m21, t22 = w.m22, t23 = w.m23,
                            instance = _partInst[i], flags = RtNative.UpdTransform,
                        };
                        if (mask != _partMask[i]) { u.flags |= RtNative.UpdMask; u.mask = mask; _partMask[i] = mask; }
                        _upd[n++] = u;
                    }
                    _rLast[r] = m;
                    doorParts += _partCount[r]; doorRoots++;
                    if (!_rMoving[r])
                    {
                        _rMoving[r] = true; _rMoveFrames[r] = 0;
                        _startsThisFrame++;
                        if (!_catching && _moveLogs < 120 && cam != null && (_roots[r].position - cam.transform.position).sqrMagnitude < 1600f)
                        { _moveLogs++; RtModule.Log("[dynamic] door " + _rootKinds[r] + " '" + _roots[r].name + "' at " + (_roots[r].position - cam.transform.position).magnitude.ToString("F1") + " m started moving at frame " + Time.frameCount + ": " + _partCount[r] + " parts sent this frame (" + DateTime.UtcNow.ToString("HH:mm:ss.fff") + " UTC)"); }
                    }
                    _rMoveFrames[r]++;
                }
                if (left == 0) _rootCursor = 0;
                if (_startsThisFrame > 10) RtModule.Log("[dynamic] " + _startsThisFrame + " door roots started moving in frame " + Time.frameCount + " (" + doorParts + " parts sent, " + left + " roots waiting; " + DateTime.UtcNow.ToString("HH:mm:ss.fff") + " UTC)");
                _startsThisFrame = 0;
            }
            if (_catching)
            {
                if (_catchRoots < 0) { _catchRoots = doorRoots + left; }
                _catchParts += doorParts; _catchFrames++;
                if (left == 0)
                {
                    _catching = false;
                    RtModule.Log("[dynamic] first-frame door catch-up: " + _catchRoots + " door roots had moved since the scene read, "
                                 + _catchParts + " parts sent over " + _catchFrames + " frame(s)");
                }
            }
            _doorParts += doorParts; _doorRoots += doorRoots; _catchLeft = left;

            if (n > 0)
            {
                int rc = RtNative.RtSceneUpdateInstances(_upd, n);
                if (rc < 0 && Time.frameCount % 600 == 0) RtModule.Log("[dynamic] RtSceneUpdateInstances returned " + rc);
            }
            _updSum += n; if (n > _updPeak) _updPeak = n;

            float now = Time.realtimeSinceStartup;
            if (chars && now >= _nextRefresh) { _nextRefresh = now + RefreshSeconds; Refresh(cam); }
            if (now >= _nextLog) { _nextLog = now + 10f; LogWindow(fromProxies); }
        }

        // ------------------------------------------------------------------ the character set (every 0.5 s)

        private sealed class ChCompare : IComparer<Ch>
        {
            public int Compare(Ch a, Ch b)
            {
                if (a.Active != b.Active) return a.Active ? -1 : 1;
                if (a.Alive != b.Alive) return a.Alive ? -1 : 1;
                return a.Dist.CompareTo(b.Dist);
            }
        }

        private static void Refresh(Camera cam)
        {
            GameWorld w = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            if (w == null || cam == null) return;
            Vector3 cp = cam.transform.position;
            foreach (var kv in _chars) kv.Value.Seen = false;
            List<Player> alive = w.AllAlivePlayersList;
            for (int i = 0; alive != null && i < alive.Count; i++)
            {
                Player p = alive[i];
                if (p == null || p.IsYourPlayer) continue;
                Ch c = Get(p);
                if (c != null) { c.Alive = true; c.Seen = true; }
            }
            Player me = w.MainPlayer;
            if (me != null && alive != null && !alive.Contains(me)) { Ch c = Get(me); if (c != null) { c.Alive = false; c.Seen = true; } }   // the local player's corpse
            _drop.Clear();
            _order.Clear();
            foreach (var kv in _chars)
            {
                Ch c = kv.Value;
                if (c.P == null || c.Pb == null || c.RefT == null || c.P.ProfileId != c.Id) { _drop.Add(kv.Key); continue; }
                if (!c.Seen) c.Alive = false;            // left the alive list, GameObject still there: a corpse
                c.Active = c.P.gameObject.activeInHierarchy;
                c.Dist = c.Active ? Vector3.Distance(cp, c.RefT.position) : 1e9f;
                _order.Add(c);
            }
            for (int i = 0; i < _drop.Count; i++) { Ch c = _chars[_drop[i]]; Release(c); _chars.Remove(_drop[i]); }
            _order.Sort(_cmp);
            // skinned characters: offer the set to the real shapes first (no-op without the native feature)
            RtSkin.BeginRefresh(cam);
            for (int i = 0; i < _order.Count; i++) { Ch c = _order[i]; RtSkin.Offer(c.Id, c.P, c.Alive, c.Active, c.Dist); }
            RtSkin.EndRefresh(w, cam);
            int mode = RtFrame.I(RtDynamicConfig.Characters, 1);
            int maxChars = mode <= 0 ? 0 : mode == 1 ? 8 : 32;
            float range = Mathf.Clamp(RtFrame.F(RtDynamicConfig.CharacterRange, 30f), 10f, 100f);
            // pass 1: desired tier, release slots of characters whose tier changes, with hysteresis (as RtSkin's
            // real shapes): a holder stays in up to LeaveExtraM past the range, keeps its place in the count unless a newcomer is
            // RankMarginM nearer (alive still before corpses), and a tier changes only TierHystM past the 20 / 35 m boundary.
            // Before, a bot or corpse standing near 20 / 30 / 35 m or near the 8-character cut switched its shapes (15 / 6 / 1
            // capsules, or none) at every 0.5 s refresh: its ray-traced contact shade on the floor and walls popped.
            int n = _order.Count;
            if (_selDist.Length < n) { int m = Math.Max(n, 2 * _selDist.Length); _selDist = new float[m]; _selEl = new bool[m]; _selAlive = new bool[m]; _selPrev = new int[m]; _selTier = new int[m]; }
            for (int i = 0; i < n; i++)
            {
                Ch c = _order[i];
                _selDist[i] = c.Dist; _selAlive[i] = c.Alive; _selPrev[i] = c.Tier;
                _selEl[i] = !RtSkin.Real(c.Id) && c.Active && c.Set != null;
            }
            SelectCapsules(_selDist, _selAlive, _selEl, _selPrev, n, maxChars, range, _selTier);
            for (int i = 0; i < n; i++)
            {
                Ch c = _order[i];
                int tier = _selTier[i];
                if (tier != c.Tier) { Release(c); c.Tier = tier; }
            }
            // pass 2: allocate (downgrade when the pool runs short)
            for (int i = 0; i < _order.Count; i++)
            {
                Ch c = _order[i];
                if (c.Tier == 0 || c.NSlots > 0) continue;
                while (c.Tier <= 3 && !Fits(c)) c.Tier++;
                if (c.Tier > 3) { c.Tier = 0; continue; }
                Allocate(c);
            }
        }

        // Hysteresis of the capsule set (pure parts tested offline, test/SkinTest.cs "capsule tiers")
        internal const float LeaveExtraM = 2f, RankMarginM = 1.5f, TierHystM = 2f, CorpseRankM = 10000f;
        private static float[] _selDist = new float[64];
        private static bool[] _selEl = new bool[64], _selAlive = new bool[64];
        private static int[] _selPrev = new int[64], _selTier = new int[64];

        /// <summary>Raw tier by distance: 1 near (&lt; 20 m, 15 shapes), 2 mid (&lt; 35 m, 6), 3 far (1).</summary>
        internal static int TierRaw(float d) => d < NearM ? 1 : d < MidM ? 2 : 3;

        /// <summary>Tier with hysteresis: from a held tier (prev 1..3) a change needs the distance TierHystM past the boundary
        /// (20 / 35 m) between the two tiers; a newcomer (prev 0) takes the raw tier.</summary>
        internal static int TierFor(float d, int prev)
        {
            int raw = TierRaw(d);
            if (prev < 1 || prev > 3 || raw == prev) return raw;
            int finer = TierRaw(d - TierHystM), coarser = TierRaw(d + TierHystM);
            if (prev < finer) return finer;     // even 2 m nearer it would be coarser than prev: coarser
            if (prev > coarser) return coarser; // even 2 m farther it would be finer than prev: finer
            return prev;
        }

        /// <summary>Pure (tested offline): which characters get capsules and at which tier. dist / alive / usable (active, has
        /// bones, no real shape) / prev (the tier held now, 0 = none) per character; at most maxChars; alive within range,
        /// corpses within min(30 m, range); holders stay up to LeaveExtraM farther and keep their place unless a newcomer of the
        /// same kind is RankMarginM nearer (an alive newcomer still goes before a corpse); tierOut = 0 (none) or TierFor.
        /// Scratch: the class's _sel* arrays (length >= n).</summary>
        internal static void SelectCapsules(float[] dist, bool[] alive, bool[] usable, int[] prev, int n, int maxChars, float range, int[] tierOut)
        {
            if (_selEff.Length < n) { int m = Math.Max(n, 2 * _selEff.Length); _selEff = new float[m]; _selEl2 = new bool[m]; _selCur2 = new bool[m]; _selOut2 = new bool[m]; _selOrd2 = new int[m]; }
            for (int i = 0; i < n; i++)
            {
                float r = alive[i] ? range : Math.Min(CorpseM, range);
                _selCur2[i] = prev[i] > 0;
                _selEl2[i] = usable[i] && dist[i] <= r + (_selCur2[i] ? LeaveExtraM : 0f);
                _selEff[i] = dist[i] + (alive[i] ? 0f : CorpseRankM);
            }
            RtSkin.SelectNearest(_selEff, _selEl2, _selCur2, n, maxChars, float.MaxValue, 0f, RankMarginM, _selOut2, _selOrd2);
            for (int i = 0; i < n; i++) tierOut[i] = _selOut2[i] ? TierFor(dist[i], prev[i]) : 0;
        }
        private static float[] _selEff = new float[64];
        private static bool[] _selEl2 = new bool[64], _selCur2 = new bool[64], _selOut2 = new bool[64];
        private static int[] _selOrd2 = new int[64];

        /// <summary>Skinned characters: run the character refresh on the next frame (a real shape appeared, went away or failed).</summary>
        internal static void RequestRefresh() { _nextRefresh = 0f; }

        private static Ch Get(Player p)
        {
            string id = p.ProfileId;
            if (string.IsNullOrEmpty(id)) return null;
            if (_chars.TryGetValue(id, out Ch c) && c.P == p) return c;
            if (c != null) { Release(c); _chars.Remove(id); }
            PlayerBones pb = p.PlayerBones;
            c = new Ch { Id = id, P = p, Pb = pb };
            c.Set = RtProxies.Build(pb, !_dumped);
            c.RefT = pb != null && pb.Pelvis != null && pb.Pelvis.Original != null ? pb.Pelvis.Original : p.Transform.Original;
            if (c.Set != null && !_dumped)
            {
                _dumped = true;
                RtModule.Log("[dynamic] bones of " + p.GetType().Name + " " + (p.IsAI ? "(AI)" : "(human)") + ": " + c.Set.Dump);
            }
            else if (c.Set == null) RtModule.Log("[dynamic] " + p.GetType().Name + " " + id + ": no usable PlayerBones colliders: no proxies");
            _chars[id] = c;
            return c;
        }

        private static void Need(Ch c, out int caps, out int boxes)
        {
            RtProxySet s = c.Set;
            if (c.Tier == 1) { caps = s.NearCaps; boxes = s.NearBoxes; }
            else if (c.Tier == 2) { caps = s.MidCaps; boxes = s.MidBoxes; }
            else { caps = 1; boxes = 0; }
        }

        private static bool Fits(Ch c)
        {
            if (c.Tier > 3) return false;
            Need(c, out int caps, out int boxes);
            return caps <= _freeCaps.Count && boxes <= _freeBoxes.Count;
        }

        private static void Allocate(Ch c)
        {
            RtProxySet s = c.Set;
            c.NSlots = 0;
            if (c.Tier == 1) for (int i = 0; i < s.Near.Length; i++) Bind(c, ref s.Near[i]);
            else if (c.Tier == 2) for (int i = 0; i < s.Mid.Length; i++) Bind(c, ref s.Near[s.Mid[i]]);
            else Bind(c, ref s.Far);
        }

        private static void Bind(Ch c, ref RtProxyDef d)
        {
            if (d.Bone == null || c.NSlots >= c.Slots.Length) return;
            Stack<int> pool = d.Box ? _freeBoxes : _freeCaps;
            if (pool.Count == 0) return;
            int s = pool.Pop();
            c.Slots[c.NSlots++] = s;
            _slotUsed[s] = true; _slotHide[s] = false; _slotTier[s] = c.Tier; _slotCorpse[s] = !c.Alive;
            _pTaa[s] = d.Bone;
            _pLocal[s] = d.Local;
            _pLast[s] = default(Matrix4x4);    // all zero: the job sends the first pose (with the mask, _slotShown false)
            _pActive[s] = 1;
            _activeSlots++;
        }

        private static void Release(Ch c)
        {
            for (int i = 0; i < c.NSlots; i++)
            {
                int s = c.Slots[i];
                _slotUsed[s] = false;
                _pActive[s] = 0;
                _activeSlots--;
                _pTaa[s] = _dummy.transform;
                if (_slotShown[s]) _slotHide[s] = true;     // mask 0 once, next frame
                (s < PoolCaps ? _freeCaps : _freeBoxes).Push(s);
            }
            c.NSlots = 0;
        }

        // ------------------------------------------------------------------ logs + the debug overlay

        private static void LogWindow(int proxyUpdatesLastFrame)
        {
            int alive = 0, corpses = 0, near = 0, mid = 0, far = 0, slots = 0;
            var sb = new System.Text.StringBuilder(256);
            for (int i = 0; i < _order.Count; i++)
            {
                Ch c = _order[i];
                if (c.Alive) alive++; else corpses++;
                if (c.Tier == 1) near++; else if (c.Tier == 2) mid++; else if (c.Tier == 3) far++;
                slots += c.NSlots;
                if (i < 8) sb.Append(i > 0 ? "; " : "").Append(c.Alive ? "alive " : "corpse ").Append(c.Active ? c.Dist.ToString("F1") + " m" : "inactive")
                             .Append(" tier ").Append(c.Tier).Append(" x").Append(c.NSlots);
            }
            double ms = _frames > 0 ? _ticks * 1000.0 / Stopwatch.Frequency / _frames : 0, mx = _ticksMax * 1000.0 / Stopwatch.Frequency;
            RtModule.Log("[dynamic] " + (alive + corpses) + " characters (" + alive + " alive, " + corpses + " corpses; " + near + " near / " + mid + " mid / "
                         + far + " far), " + slots + " proxies visible; updates/frame " + (_frames > 0 ? (_updSum / (float)_frames).ToString("F1") : "0")
                         + " (peak " + _updPeak + "), door parts sent " + _doorParts + " (" + _doorRoots + " root moves, " + _catchLeft + " waiting); main thread "
                         + ms.ToString("F4") + " ms/frame (max " + mx.ToString("F3") + ") over " + _frames + " frames" + (sb.Length > 0 ? " | " + sb : ""));
            _ticks = 0; _ticksMax = 0; _frames = 0; _updSum = 0; _updPeak = 0; _doorParts = 0; _doorRoots = 0;
        }

        private static void OnPostRender(Camera c)
        {
            try
            {
                if (!_haveJobs || c == null || c != RtFrame.Cam || !Ready || !RtFrame.B(RtDynamicConfig.DebugShowProxies, false)) return;
                if (_lineMat == null)
                {
                    Shader sh = Shader.Find("Hidden/Internal-Colored");
                    if (sh == null) return;
                    _lineMat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
                    _lineMat.SetInt("_ZTest", 8); _lineMat.SetInt("_ZWrite", 0); _lineMat.SetInt("_Cull", 0);
                }
                _handle.Complete();
                _lineMat.SetPass(0);
                GL.PushMatrix();
                GL.Begin(GL.LINES);
                for (int s = 0; s < Pool; s++)
                {
                    if (!_slotUsed[s]) continue;
                    GL.Color(_slotCorpse[s] ? new Color(0.3f, 0.6f, 1f) : _slotTier[s] == 1 ? Color.green : _slotTier[s] == 2 ? Color.yellow : Color.red);
                    Matrix4x4 m = _pLast[s];
                    float hw = s < PoolCaps ? 1f : 0.5f;   // capsule: radius 1 (box outline of it), box: half 0.5
                    for (int e = 0; e < 12; e++)
                    {
                        int a = Edge[e * 2], b = Edge[e * 2 + 1];
                        GL.Vertex(m.MultiplyPoint3x4(Corner(a, hw)));
                        GL.Vertex(m.MultiplyPoint3x4(Corner(b, hw)));
                    }
                }
                GL.End();
                GL.PopMatrix();
            }
            catch (Exception e) { RtModule.Log("[dynamic] overlay: " + e.Message); }
        }

        private static readonly int[] Edge = { 0, 1, 2, 3, 4, 5, 6, 7, 0, 2, 1, 3, 4, 6, 5, 7, 0, 4, 1, 5, 2, 6, 3, 7 };
        private static Vector3 Corner(int i, float hw) => new Vector3((i & 1) != 0 ? hw : -hw, (i & 2) != 0 ? 0.5f : -0.5f, (i & 4) != 0 ? hw : -hw);
    }
}
