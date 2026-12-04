// RtSkin.cs - real character, gear and view-model shapes in the rays (native "skinned characters"): ToastRT.dll skins the
// meshes on its own device and keeps one BLAS per slot; this file decides who gets a slot, composes the slots from the game's
// renderers, registers the meshes and sends the bone poses every frame. Contract: ToastRT.h "Skinned characters".
//
// Gate: everything here (the four exports, RT_INST_SKIN_SLOT rows, RT_LIGHTF_SKIP_LOCAL, RT_MASK_LOCAL in the ray masks) is used
// only when the RtInit line announces "skinned-characters" (RtHost.NativeSkin). Every native call goes through the gated wrappers
// below. An older DLL: capsule proxies exactly as before. A fault anywhere switches this feature off for the session (capsules).
//
// Slots (48 rows reserved at the scene hand-over, RtScene.Dynamic.cs):
//   0 first-person hands (mask LOCAL, root = the FPS camera), 1 first-person weapon (LOCAL, root = the weapon root), 2 own body
//   (LOCAL, root = pelvis; torso, legs, feet, vest, backpack: arm, hand, head and neck bones are RT_SKIN_PALETTE_DROP, rigid gear
//   on those bones and the head / hands skins are left out), 3..47 other characters: a body slot (CHARACTER, root = pelvis:
//   body / head / feet skins, worn dress skins, rigid gear such as helmets, headsets and weapons on the back) and, alive, a
//   weapon slot (the weapon in hands, root = the weapon root; CHARACTER, see WeaponMask). Corpses: a body slot, pose flag
//   RT_SKP_FREEZE_OK every frame (native freezes it while its matrices stay unchanged).
// Who (RtDynamic.Refresh every 0.5 s offers its character set): the nearest "how many" alive characters within "range" (enter at
//   R, leave at R + 2 m; a newcomer replaces a holder only when 1.5 m nearer), up to 8 corpses within 15 m (same hysteresis).
//   A character's capsules stay until its body slot reports SHOWN / SHOWN_OLD; EMPTY / FAILED / an error: capsules again, no new
//   try for 10 s.
// Composition (one character at a time, its renderers planned a few per frame under the budget; on selection, on an equipment /
//   LOD change found by a per-frame round-robin check of one unit's renderer set and LOD levels): renderers at the LOD the game
//   draws for the FPS camera (the LODGroup formula of
//   Koenigz.PerfectCulling.EFT.LODGroupCameraExtensions: relHeight = size x 0.5 / (d x tan(fov / 2)) x lodBias, 5 % hysteresis),
//   transparent submeshes (lenses, visors) left out, colour = mean albedo of the materials (_MainTex mean x _Color, read once per
//   texture by a small GPU readback; grey 0.25 when unknown), RT_SKPART_FLIP_WINDING for a mirrored renderer. RT_SKS_KEEP_OLD only
//   for a new composition of the same character in the same slot, never when a slot goes to someone else.
// Meshes: a queue with a 0.1 ms main-thread budget per frame (one step at least), one step = one Unity read: readable meshes on
//   the CPU path (positions, kept triangle indices, BoneWeight[], bind poses rows 0..2), non-readable rigid meshes (weapon parts)
//   as D3D11 buffers (RT_SKM_D3D11 | RT_SKM_RIGID) as RtScene hands static meshes over. Cached by (mesh, kept submeshes);
//   released 60 s after the last use and all at raid end.
// Pose (zero GC per frame): one IJobParallelForTransform over every unique transform in use plus one IJobParallelFor that writes
//   rows 0..2 of inverse(root) x bone per palette transform, scheduled in the FPS camera's onPreCull (RtDynamic's hook, after
//   UpdateAllSkinnedMeshes), completed in Submit (RtCamera.PreRender, next to RtSubmitFrame, same ring slot): one
//   RtSkinSubmitPose per frame.
// Pure functions (selection, LOD, palette, pose packing, flags, the slot life) are Unity-free: test/SkinTest.cs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Comfort.Common;
using EFT;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;
using UnityEngine.Jobs;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtSkin
    {
        internal const int Slots = RtNative.SkinMaxSlots;
        internal const int SlotFpHands = 0, SlotFpWeapon = 1, SlotOwnBody = 2, FirstShared = 3;
        internal const int MaxCorpses = 8;
        internal const float CorpseRangeM = 15f, LeaveExtraM = 2f, RankMarginM = 1.5f, LodHysteresis = 0.05f;
        internal const float RetryAfterFailS = 10f, MeshIdleS = 60f, ColourWaitS = 1.5f, EmptyGraceS = 2f;
        internal const double BudgetMs = 0.1;
        internal const int MaxEntries = 4096, MaxCandidates = 128;
        internal const float Grey = 0.25f;

        internal enum Kind { Body = 0, Weapon = 1, FpHands = 2, FpWeapon = 3, OwnBody = 4 }

        // ============================================================================================ pure functions (tests)

        /// <summary>Skin slot rows to append at the scene hand-over: all 48 when the DLL has the feature, else none.</summary>
        internal static int RowsToReserve(bool nativeSkin) => nativeSkin ? Slots : 0;

        /// <summary>Slot row s: RT_INST_SKIN_SLOT, meshIndex = slot number, mask 0, identity (native ignores mask / transform).</summary>
        internal static RtInstanceDesc SlotRow(int s, int material) => new RtInstanceDesc
        {
            t00 = 1f, t11 = 1f, t22 = 1f,
            meshIndex = s, firstMaterial = material, mask = 0u, flags = RtNative.InstSkinSlot,
        };

        /// <summary>A direct-shadow row of the player's own light ignores the player's own view model and body (as the game's
        /// GunShadowDisabler hides the gun from its own flashlight). Other rows and an older DLL: unchanged.</summary>
        internal static uint OwnRowFlags(uint typeFlags, bool own, bool nativeSkin) =>
            own && nativeSkin ? typeFlags | RtNative.LightfSkipLocal : typeFlags;

        /// <summary>Bone weights per vertex for RtSkinSetSlot bits 8..11: QualitySettings.skinWeights 1 / 2 / 4, anything else 4.</summary>
        internal static uint Weights(int skinWeights) => skinWeights == 1 || skinWeights == 2 || skinWeights == 4 ? (uint)skinWeights : 4u;

        internal static uint SlotFlags(uint mask, int skinWeights, bool keepOld) =>
            (mask & RtNative.SksMaskMask) | (Weights(skinWeights) << RtNative.SksWeightsShift) | (keepOld ? RtNative.SksKeepOld : 0u);

        internal static uint PoseFlags(bool corpse) => corpse ? RtNative.SkpFreezeOk : 0u;

        internal static uint PartFlags(float det) => det < 0f ? RtNative.SkpartFlipWinding : 0u;

        /// <summary>Determinant of the 3x3 part of m.</summary>
        internal static float Det3(Matrix4x4 m) =>
            m.m00 * (m.m11 * m.m22 - m.m12 * m.m21) - m.m01 * (m.m10 * m.m22 - m.m12 * m.m20) + m.m02 * (m.m10 * m.m21 - m.m11 * m.m20);

        /// <summary>The game's LODGroup screen height: size x 0.5 / (distance x tan(fov / 2)) (x lodBias by the caller).</summary>
        internal static float RelativeHeight(float fovDeg, float distance, float size)
        {
            float t = (float)Math.Tan(Math.PI / 180.0 * fovDeg * 0.5);
            float d = Math.Max(distance, 0.01f);
            return t > 1e-6f ? size * 0.5f / (d * t) : 1e6f;
        }

        /// <summary>The first level whose transition height relH reaches; beyond the last one: the last one (a shape is kept).</summary>
        internal static int LodRaw(float relH, float[] trans, int n)
        {
            for (int i = 0; i < n; i++) if (relH >= trans[i]) return i;
            return Math.Max(n - 1, 0);
        }

        /// <summary>LOD level with hysteresis h: a change from prev needs relH to be h past the boundary.</summary>
        internal static int LodLevel(float relH, float[] trans, int n, int prev, float h)
        {
            if (n <= 0) return 0;
            int raw = LodRaw(relH, trans, n);
            if (prev < 0 || prev >= n || raw == prev) return raw;
            int fine = LodRaw(relH * (1f + h), trans, n), coarse = LodRaw(relH * (1f - h), trans, n);
            if (prev < fine) return fine;      // even with the finer bias prev is too fine: coarser
            if (prev > coarse) return coarse;  // even with the coarser bias prev is too coarse: finer
            return prev;
        }

        /// <summary>Picks up to max of n candidates by distance with hysteresis: eligible within range (holders: range +
        /// leaveExtra); holders stay unless a newcomer is margin metres nearer than the farthest holder. cur[] = holders in,
        /// sel[] = the result. Returns the count. order[] is scratch (length >= n).</summary>
        internal static int SelectNearest(float[] dist, bool[] eligible, bool[] cur, int n, int max, float range, float leaveExtra,
                                          float margin, bool[] sel, int[] order)
        {
            int kept = 0;
            for (int i = 0; i < n; i++)
            {
                bool ok = eligible[i] && dist[i] <= range + (cur[i] ? leaveExtra : 0f);
                sel[i] = ok && cur[i];
                if (sel[i]) kept++;
            }
            // too many holders (max lowered): drop the farthest
            while (kept > max)
            {
                int far = -1;
                for (int i = 0; i < n; i++) if (sel[i] && (far < 0 || dist[i] > dist[far])) far = i;
                sel[far] = false; kept--;
            }
            // newcomers by distance
            int m = 0;
            for (int i = 0; i < n; i++) if (!sel[i] && eligible[i] && dist[i] <= range) order[m++] = i;
            for (int a = 1; a < m; a++) { int v = order[a], b = a - 1; while (b >= 0 && dist[order[b]] > dist[v]) { order[b + 1] = order[b]; b--; } order[b + 1] = v; }
            int k = 0;
            for (; k < m && kept < max; k++) { sel[order[k]] = true; kept++; }
            // swaps: the nearest remaining newcomer against the farthest holder
            for (; k < m; k++)
            {
                int c = order[k], far = -1;
                for (int i = 0; i < n; i++) if (sel[i] && (far < 0 || dist[i] > dist[far])) far = i;
                if (far < 0 || dist[far] <= dist[c] + margin) break;
                sel[far] = false; sel[c] = true;
            }
            return kept;
        }

        /// <summary>Own body: bones whose vertices are dropped (arms, hands, head, neck; their children too, checked by the caller).</summary>
        internal static bool IsDropBoneName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.IndexOf("UpperArm", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Forearm", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Palm", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Digit", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Neck", StringComparison.OrdinalIgnoreCase) >= 0 || name.EndsWith("Head", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Opaque submeshes only: transparent queues, glass, lens and non-solid shaders stay out.</summary>
        internal static bool KeepMaterial(int queue, string shader, string material)
        {
            if (!RtSceneFilter.QueueSolid(queue) || !RtSceneFilter.ShaderNameSolid(shader) || RtSceneFilter.MaterialNameIsGlass(material)) return false;
            if (material != null && material.IndexOf("lens", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (shader != null && (shader.IndexOf("Transparent", StringComparison.Ordinal) >= 0 || shader.IndexOf("Lens", StringComparison.Ordinal) >= 0
                                   || shader.IndexOf("Collimator", StringComparison.Ordinal) >= 0 || shader.IndexOf("Optic", StringComparison.Ordinal) >= 0)) return false;
            return true;
        }

        /// <summary>Rigid root of m: its axes made orthonormal (no scale), its position.</summary>
        internal static Matrix4x4 RigidRoot(Matrix4x4 m)
        {
            float xx = m.m00, xy = m.m10, xz = m.m20, yx = m.m01, yy = m.m11, yz = m.m21;
            float lx = (float)Math.Sqrt(xx * xx + xy * xy + xz * xz);
            var r = Matrix4x4.identity;
            if (!(lx > 1e-8f)) { r.m03 = m.m03; r.m13 = m.m13; r.m23 = m.m23; return r; }
            xx /= lx; xy /= lx; xz /= lx;
            float d = xx * yx + xy * yy + xz * yz;
            yx -= d * xx; yy -= d * xy; yz -= d * xz;
            float ly = (float)Math.Sqrt(yx * yx + yy * yy + yz * yz);
            if (!(ly > 1e-8f))
            {   // degenerate second axis: any axis perpendicular to x
                if (Math.Abs(xx) < 0.9f) { yx = 0f; yy = -xz; yz = xy; } else { yx = -xy; yy = xx; yz = 0f; }
                ly = (float)Math.Sqrt(yx * yx + yy * yy + yz * yz);
            }
            yx /= ly; yy /= ly; yz /= ly;
            float zx = xy * yz - xz * yy, zy = xz * yx - xx * yz, zz = xx * yy - xy * yx;
            r.m00 = xx; r.m10 = xy; r.m20 = xz;
            r.m01 = yx; r.m11 = yy; r.m21 = yz;
            r.m02 = zx; r.m12 = zy; r.m22 = zz;
            r.m03 = m.m03; r.m13 = m.m13; r.m23 = m.m23;
            return r;
        }

        /// <summary>Rows 0..2 of a 3x4 matrix (row-major, as the contract).</summary>
        internal struct M34 { public float a00, a01, a02, a03, a10, a11, a12, a13, a20, a21, a22, a23; }

        /// <summary>Rows 0..2 of inverse(root) x bone for a rigid root (inverse = transpose of the rotation, minus its position).</summary>
        internal static M34 RelRows(Matrix4x4 root, Matrix4x4 bone)
        {
            float tx = bone.m03 - root.m03, ty = bone.m13 - root.m13, tz = bone.m23 - root.m23;
            var o = new M34();
            // row i of the result = column i of the root's rotation, dotted with each column of the bone
            o.a00 = root.m00 * bone.m00 + root.m10 * bone.m10 + root.m20 * bone.m20;
            o.a01 = root.m00 * bone.m01 + root.m10 * bone.m11 + root.m20 * bone.m21;
            o.a02 = root.m00 * bone.m02 + root.m10 * bone.m12 + root.m20 * bone.m22;
            o.a03 = root.m00 * tx + root.m10 * ty + root.m20 * tz;
            o.a10 = root.m01 * bone.m00 + root.m11 * bone.m10 + root.m21 * bone.m20;
            o.a11 = root.m01 * bone.m01 + root.m11 * bone.m11 + root.m21 * bone.m21;
            o.a12 = root.m01 * bone.m02 + root.m11 * bone.m12 + root.m21 * bone.m22;
            o.a13 = root.m01 * tx + root.m11 * ty + root.m21 * tz;
            o.a20 = root.m02 * bone.m00 + root.m12 * bone.m10 + root.m22 * bone.m20;
            o.a21 = root.m02 * bone.m01 + root.m12 * bone.m11 + root.m22 * bone.m21;
            o.a22 = root.m02 * bone.m02 + root.m12 * bone.m12 + root.m22 * bone.m22;
            o.a23 = root.m02 * tx + root.m12 * ty + root.m22 * tz;
            return o;
        }

        internal static void Store(M34 m, float[] dst, int o)
        {
            dst[o] = m.a00; dst[o + 1] = m.a01; dst[o + 2] = m.a02; dst[o + 3] = m.a03;
            dst[o + 4] = m.a10; dst[o + 5] = m.a11; dst[o + 6] = m.a12; dst[o + 7] = m.a13;
            dst[o + 8] = m.a20; dst[o + 9] = m.a21; dst[o + 10] = m.a22; dst[o + 11] = m.a23;
        }

        /// <summary>The pose record of a slot: generation, its matrices in mats3x4, the rigid root as the row transform.</summary>
        internal static RtSkinPose Pose(int slot, int generation, int firstMatrix, int matrixCount, Matrix4x4 rigidRoot, bool corpse) => new RtSkinPose
        {
            slot = slot, generation = generation, firstMatrix = firstMatrix, matrixCount = matrixCount,
            t00 = rigidRoot.m00, t01 = rigidRoot.m01, t02 = rigidRoot.m02, t03 = rigidRoot.m03,
            t10 = rigidRoot.m10, t11 = rigidRoot.m11, t12 = rigidRoot.m12, t13 = rigidRoot.m13,
            t20 = rigidRoot.m20, t21 = rigidRoot.m21, t22 = rigidRoot.m22, t23 = rigidRoot.m23,
            flags = PoseFlags(corpse),
        };

        /// <summary>Runs step() while the frame's budget lasts (at least once): returns the steps run. step returns false when
        /// there is nothing left to do.</summary>
        internal static int Pump(Func<bool> step, double budgetMs, long startTicks)
        {
            int n = 0;
            long budget = (long)(budgetMs * Stopwatch.Frequency / 1000.0);
            do
            {
                if (!step()) break;
                n++;
            } while (Stopwatch.GetTimestamp() - startTicks < budget);
            return n;
        }

        /// <summary>One composition being put together: parts, palette (part bone -> index of a unique transform, or DROP) and the
        /// unique transforms by key (a transform's instance id; 0 = none).</summary>
        internal sealed class Comp
        {
            internal readonly RtSkinPart[] Parts = new RtSkinPart[RtNative.SkinMaxParts];
            internal readonly ushort[] Palette = new ushort[RtNative.SkinMaxPalette];
            internal readonly List<int> Keys = new List<int>(128);
            private readonly Dictionary<int, int> _index = new Dictionary<int, int>(128);
            internal int NParts, NPal, Tris, Refused;

            internal void Reset() { NParts = NPal = Tris = Refused = 0; Keys.Clear(); _index.Clear(); }

            private int Index(int key)
            {
                if (_index.TryGetValue(key, out int i)) return i;
                i = Keys.Count; Keys.Add(key); _index[key] = i;
                return i;
            }

            private int NewKeys(int[] keys, int n, bool[] drop)
            {
                int k = 0;
                for (int j = 0; j < n; j++) if (keys[j] != 0 && (drop == null || !drop[j]) && !_index.ContainsKey(keys[j])) k++;
                return k;
            }

            /// <summary>A part: rigid = one transform (keys[0]); skinned = one palette entry per bone (max(nBones, meshBones)
            /// entries; a missing or dropped bone is RT_SKIN_PALETTE_DROP). False (refused, counted) when a limit would be passed.</summary>
            internal bool Add(int mesh, int meshBones, int[] keys, int nBones, bool[] drop, bool rigid, uint flags, float r, float g, float b, int tris)
            {
                int entries = rigid ? 1 : Math.Max(Math.Max(nBones, meshBones), 1);
                if (NParts >= RtNative.SkinMaxParts || NPal + entries > RtNative.SkinMaxPalette || Tris + tris > RtNative.SkinMaxSlotTris
                    || Keys.Count + NewKeys(keys, rigid ? Math.Min(nBones, 1) : nBones, drop) > RtNative.SkinMaxPalette
                    || (rigid && (nBones < 1 || keys[0] == 0)))
                { Refused++; return false; }
                Parts[NParts++] = new RtSkinPart { mesh = mesh, paletteOffset = NPal, boneCount = entries, flags = flags,
                                                   r = Clamp01(r), g = Clamp01(g), b = Clamp01(b), reserved = 0f };
                if (rigid) Palette[NPal++] = (ushort)Index(keys[0]);
                else
                    for (int j = 0; j < entries; j++)
                    {
                        int key = j < nBones ? keys[j] : 0;
                        Palette[NPal++] = key == 0 || (drop != null && j < drop.Length && drop[j]) ? RtNative.SkinPaletteDrop : (ushort)Index(key);
                    }
                Tris += tris;
                return true;
            }
        }

        private static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : (float.IsNaN(v) ? Grey : v);

        /// <summary>The life of one slot on the C# side: who owns it, the newest generation, the last queried state.</summary>
        internal sealed class SlotLife
        {
            internal long Owner;          // 0 = free
            internal int Gen, State;      // newest generation (0 = none); last RtSkinSlotState
            internal bool Waiting, Failed;
            internal float SetAt, RetryAt = -1e9f;

            internal bool Real => !Failed && Gen > 0 && (State == RtNative.SkinSlotShown || State == RtNative.SkinSlotShownOld);
            internal bool MayCompose(float now) => now >= RetryAt;
            /// <summary>KEEP_OLD only for a new composition of the same owner over a live one.</summary>
            internal bool KeepOldFor(long owner) => owner != 0 && owner == Owner && Gen > 0 && !Failed;

            internal void OnSet(long owner, int gen, float now)
            {
                if (gen > 0) { Owner = owner; Gen = gen; State = RtNative.SkinSlotPending; Waiting = true; Failed = false; SetAt = now; }
                else Fail(now);
            }

            internal void Fail(float now) { Failed = true; Waiting = false; Gen = 0; State = RtNative.SkinSlotFailed; RetryAt = now + RetryAfterFailS; }

            /// <summary>A query result; true when Real changed.</summary>
            internal bool OnQuery(int st, float now)
            {
                bool was = Real;
                if (Gen <= 0) { State = st; return Real != was; }
                if (st < 0 || st == RtNative.SkinSlotFailed || (st == RtNative.SkinSlotEmpty && now - SetAt > EmptyGraceS)) Fail(now);
                else { State = st; if (st == RtNative.SkinSlotShown) Waiting = false; }
                return Real != was;
            }

            internal void Clear() { Owner = 0; Gen = 0; State = RtNative.SkinSlotEmpty; Waiting = false; Failed = false; RetryAt = -1e9f; }
        }

        // ============================================================================================ native seam (gated)
        internal delegate int AddMeshFn(ref RtSkinMeshDesc d);
        internal delegate int SetSlotFn(int slot, int row, RtSkinPart[] parts, int n, ushort[] palette, int nPal, uint flags);
        internal delegate int SubmitPoseFn(int ringSlot, RtSkinPose[] poses, int n, float[] mats3x4, int nMats);
        internal static AddMeshFn NAddMesh = NativeAddMesh;
        internal static Func<int, int> NRelease = NativeRelease;
        internal static SetSlotFn NSetSlot = NativeSetSlot;
        internal static SubmitPoseFn NSubmit = NativeSubmit;
        internal static int NativeCalls;   // every call that reached the DLL (tests)
        private static int NativeAddMesh(ref RtSkinMeshDesc d) => RtNative.RtSkinAddMesh(ref d);
        private static int NativeRelease(int m) => RtNative.RtSkinReleaseMesh(m);
        private static int NativeSetSlot(int s, int row, RtSkinPart[] p, int n, ushort[] pal, int nPal, uint f) => RtNative.RtSkinSetSlot(s, row, p, n, pal, nPal, f);
        private static int NativeSubmit(int ring, RtSkinPose[] p, int n, float[] m, int nm) => RtNative.RtSkinSubmitPose(ring, p, n, m, nm);

        internal static int AddMesh(ref RtSkinMeshDesc d) { if (!RtHost.NativeSkin) return -2; NativeCalls++; return NAddMesh(ref d); }
        internal static int ReleaseMesh(int m) { if (!RtHost.NativeSkin || m < 0) return -22; NativeCalls++; return NRelease(m); }
        internal static int SetSlot(int s, int row, RtSkinPart[] p, int n, ushort[] pal, int nPal, uint f)
        { if (!RtHost.NativeSkin || row < 0) return -22; NativeCalls++; return NSetSlot(s, row, p, n, pal, nPal, f); }
        internal static int QuerySlot(int s, int row) => SetSlot(s, row, null, -1, null, 0, 0u);
        internal static int SubmitPose(int ring, RtSkinPose[] p, int n, float[] m, int nm)
        { if (!RtHost.NativeSkin || n <= 0) return 0; NativeCalls++; return NSubmit(ring & 3, p, n, m, nm); }

        /// <summary>Sets a composition into a slot: KEEP_OLD only for the same owner. Returns the generation (> 0) or the error.</summary>
        internal static int SetComposition(SlotLife life, int slot, int row, long owner, Comp c, uint mask, int skinWeights, float now)
        {
            uint f = SlotFlags(mask, skinWeights, life.KeepOldFor(owner));
            int g = c.NParts > 0 ? SetSlot(slot, row, c.Parts, c.NParts, c.Palette, c.NPal, f) : -22;
            if (g > 0) { life.OnSet(owner, g, now); return g; }
            // refused: whatever the slot showed before must not stay (the character falls back to its capsules)
            if (life.Gen > 0 || life.Owner != 0) SetSlot(slot, row, null, 0, null, 0, 0u);
            life.Owner = owner;
            life.Fail(now);
            return g;
        }

        /// <summary>Clears a slot (hidden from the next FRAME_BEGIN) and frees it on our side.</summary>
        internal static void ClearSlot(SlotLife life, int slot, int row)
        {
            if (life.Gen > 0 || life.Owner != 0) SetSlot(slot, row, null, 0, null, 0, 0u);
            life.Clear();
        }

        /// <summary>Hook for shadowed lights of other characters: a character's weapon may use RT_MASK_LOCAL only while that
        /// character's own light casts ray-traced shadows (so its own gun does not black the light out). Not available yet:
        /// always RT_MASK_CHARACTER.</summary>
        internal static Func<Player, uint> WeaponMask = p => RtNative.MaskCharacter;

        // ============================================================================================ state
        private sealed class Chr
        {
            internal string Id;
            internal Player P;
            internal bool Alive, Active, Offered, Own, Selected;
            internal float Dist;
            internal readonly Unit[] Units = new Unit[5];
            // LOD cache (rebuilt when the renderer set changes)
            internal readonly List<LODGroup> Groups = new List<LODGroup>();
            internal readonly List<float[]> Trans = new List<float[]>();
            internal int[] Level = new int[0];
            internal readonly Dictionary<int, int> LodOf = new Dictionary<int, int>();   // renderer id -> group << 24 | bit per level
            internal bool LodValid;
            // body skin renderers by part (cached: LoddedSkin.GetRenderers allocates)
            internal LoddedSkinRef Hands, Head;
        }

        private sealed class LoddedSkinRef { internal EFT.Visual.LoddedSkin Skin; internal Renderer[] R = new Renderer[0]; }

        private static Renderer[] SkinRenderers(PlayerBody body, EBodyModelPart part, ref LoddedSkinRef cache)
        {
            if (cache == null) cache = new LoddedSkinRef();
            if (!body.BodySkins.TryGetValue(part, out var skin) || skin == null) { cache.Skin = null; cache.R = new Renderer[0]; return cache.R; }
            if (!ReferenceEquals(skin, cache.Skin)) { cache.Skin = skin; cache.R = new List<Renderer>(skin.GetRenderers()).ToArray(); }
            return cache.R;
        }

        private sealed class Unit
        {
            internal Kind K;
            internal Chr C;
            internal int Slot = -1;
            internal long Owner;
            internal bool Dirty = true;
            internal int Sig;
            internal Plan Plan;
            internal Transform Root;
            internal Transform[] T = new Transform[0];   // unique transforms of the newest composition (pose matrix order)
            internal uint Mask;
            internal MeshReg[] Uses = new MeshReg[0];
        }

        private sealed class PlanPart
        {
            internal Renderer R;
            internal MeshReg Reg;
            internal bool Rigid;
            internal Transform[] Bones;
            internal bool[] Drop;
            internal uint Flags;
            internal Material[] Mats;
            internal int[] MatTris;
            internal int Tris;
        }

        private sealed class Plan
        {
            internal readonly List<PlanPart> Parts = new List<PlanPart>();
            internal readonly List<Renderer> Todo = new List<Renderer>();   // gathered renderers, skinned first, planned a few per frame
            internal int Next;
            internal bool Built;
            internal float At;
            internal Transform Root;
            internal Transform Stop;
            internal bool Own;
        }

        private sealed class MeshReg
        {
            internal long Key;
            internal Mesh M;
            internal uint SubMask;
            internal bool Rigid;
            internal int Handle = -1, Phase, Refs, Tris, BoneCount;
            internal bool Ready, Failed;
            internal float LastUsed;
            internal string Why = "";
            // CPU staging
            internal Vector3[] V;
            internal int[] I;
            internal BoneWeight[] W;
            internal float[] BP;
        }

        private static int _row0 = -1;                   // global instance index of slot row 0, -1 = no rows this raid
        private static bool _broken;
        private static readonly SlotLife[] _life = new SlotLife[Slots];
        private static readonly Unit[] _slotUnit = new Unit[Slots];
        private static readonly Stack<int> _free = new Stack<int>(Slots);
        private static readonly Dictionary<string, Chr> _chars = new Dictionary<string, Chr>();
        private static readonly List<Chr> _list = new List<Chr>(64);
        private static readonly List<string> _drop = new List<string>(16);
        private static Chr _me;
        private static readonly Dictionary<long, MeshReg> _meshes = new Dictionary<long, MeshReg>();
        private static readonly List<MeshReg> _queue = new List<MeshReg>();
        private static readonly Comp _comp = new Comp();
        private static int _roundRobin;
        private static bool _realChanged;
        private static Camera _cam;
        // selection scratch
        private static readonly float[] _sd = new float[MaxCandidates];
        private static readonly bool[] _se = new bool[MaxCandidates], _sc = new bool[MaxCandidates], _ss = new bool[MaxCandidates];
        private static readonly int[] _so = new int[MaxCandidates];
        private static readonly Chr[] _sch = new Chr[MaxCandidates];
        // gather scratch
        private static readonly List<Renderer> _rl = new List<Renderer>(128);
        private static readonly List<LODGroup> _lg = new List<LODGroup>(32);
        private static readonly HashSet<int> _seen = new HashSet<int>();
        private static readonly HashSet<int> _skipIds = new HashSet<int>();
        private static readonly Dictionary<int, bool> _dropBone = new Dictionary<int, bool>();

        // pose job
        private static TransformAccessArray _taa;
        private static bool _taaOk, _haveArrays, _scheduled, _layoutDirty;
        private static NativeArray<Matrix4x4> _world;
        private static NativeArray<int> _entT, _entRoot;
        private static NativeArray<float> _rel;
        private static readonly int[] _entTM = new int[MaxEntries], _entRootM = new int[MaxEntries];
        private static readonly float[] _mats = new float[MaxEntries * 12];
        private static readonly RtSkinPose[] _poses = new RtSkinPose[Slots];
        private static readonly int[] _slotFirst = new int[Slots], _slotCount = new int[Slots], _slotRootG = new int[Slots], _slotGen = new int[Slots];
        private static readonly bool[] _slotCorpse = new bool[Slots];
        private static int _nT, _nE;
        private static JobHandle _h;
        private static readonly Dictionary<int, int> _tIndex = new Dictionary<int, int>(1024);
        private static readonly List<Transform> _tList = new List<Transform>(1024);

        // stats (10 s window)
        private static float _nextLog;
        private static long _ticks, _ticksMax;
        private static int _frames, _compositions, _compFails, _registered, _regFails, _poseFrames, _matsSum, _errors;

        static RtSkin() { for (int i = 0; i < Slots; i++) _life[i] = new SlotLife(); }

        private static bool Usable => _row0 >= 0 && RtHost.NativeSkin && !_broken;
        private static bool WantOthers => RtFrame.B(RtDynamicConfig.RealOthers, true) && RtFrame.I(RtDynamicConfig.RealCount, 4) > 0;
        /// <summary>Other characters are drawn into the rays with their real shapes (RtReflections: no character skip in mirrors).</summary>
        internal static bool RealOthersInUse => Usable && WantOthers;
        private static bool WantOwnWeapon => RtFrame.B(RtDynamicConfig.RealOwnWeapon, true);
        private static bool WantOwnBody => RtFrame.B(RtDynamicConfig.RealOwnBody, true);

        // ============================================================================================ raid
        /// <summary>After RtSceneAddInstances: the global index of slot row 0 (-1 = no rows: the feature stays off this raid).</summary>
        internal static void Setup(int row0)
        {
            EndRaid();
            _row0 = RtHost.NativeSkin ? row0 : -1;
            _free.Clear();
            for (int s = Slots - 1; s >= FirstShared; s--) _free.Push(s);
            for (int s = 0; s < Slots; s++) { _life[s].Clear(); _slotUnit[s] = null; }
            _nextLog = Time.realtimeSinceStartup + 10f;
            if (_row0 >= 0) RtModule.Log("[skin] " + Slots + " slot rows reserved (instances " + _row0 + ".." + (_row0 + Slots - 1) + "); real shapes: others "
                                         + (WantOthers ? RtFrame.I(RtDynamicConfig.RealCount, 4) + " within " + RtFrame.F(RtDynamicConfig.RealRange, 15f).ToString("0") + " m" : "off")
                                         + ", own weapon and arms " + (WantOwnWeapon ? "on" : "off") + ", own body " + (WantOwnBody ? "on" : "off"));
        }

        /// <summary>Raid end (RtDynamic.EndRaid): the pose job, every slot (native clears them with the scene) and every mesh.</summary>
        internal static void EndRaid()
        {
            try { _h.Complete(); } catch (Exception) { }
            _scheduled = false;
            DisposeArrays();
            foreach (var kv in _meshes) if (kv.Value.Handle >= 0) { try { ReleaseMesh(kv.Value.Handle); } catch (Exception) { } }
            _meshes.Clear(); _queue.Clear();
            _chars.Clear(); _list.Clear(); _me = null;
            for (int s = 0; s < Slots; s++) { _life[s].Clear(); _slotUnit[s] = null; }
            _row0 = -1; _nT = _nE = 0; _layoutDirty = false;
            _dropBone.Clear(); Col.Reset();
        }

        private static void DisposeArrays()
        {
            try
            {
                if (_taaOk && _taa.isCreated) _taa.Dispose();
                if (_haveArrays) { _world.Dispose(); _entT.Dispose(); _entRoot.Dispose(); _rel.Dispose(); }
            }
            catch (Exception e) { RtModule.Log("[skin] dispose: " + e.Message); }
            _taaOk = false; _haveArrays = false;
        }

        private static void Fault(string where, Exception e)
        {
            if (_broken) return;
            _broken = true;
            RtModule.Log("[skin] error in " + where + ": real character shapes off for this session (simple shapes stay): " + e);
            try { _h.Complete(); } catch (Exception) { }
            _scheduled = false;
            try { for (int s = 0; s < Slots; s++) if (_life[s].Gen > 0 || _life[s].Owner != 0) ClearSlot(_life[s], s, _row0 + s); } catch (Exception) { }
            foreach (var kv in _chars) for (int k = 0; k < 5; k++) kv.Value.Units[k] = null;
            for (int s = 0; s < Slots; s++) _slotUnit[s] = null;
            _nE = 0;
            RtDynamic.RequestRefresh();
        }

        // ============================================================================================ the character set (0.5 s)
        /// <summary>RtDynamic.Refresh, before its capsule tiers.</summary>
        internal static void BeginRefresh(Camera cam)
        {
            _cam = cam;
            foreach (var kv in _chars) kv.Value.Offered = false;
        }

        internal static void Offer(string id, Player p, bool alive, bool active, float dist)
        {
            if (!Usable || string.IsNullOrEmpty(id) || p == null) return;
            if (!_chars.TryGetValue(id, out Chr c) || !ReferenceEquals(c.P, p))
            {
                if (c != null) ReleaseChar(c);
                c = new Chr { Id = id, P = p };
                _chars[id] = c;
            }
            if (c.Alive != alive) _layoutDirty = true;   // alive <-> corpse: the pose flags change
            c.Alive = alive; c.Active = active; c.Dist = dist; c.Offered = true;
        }

        /// <summary>True while the character's real shape is in the rays (its body slot SHOWN or SHOWN_OLD): no capsules for it.</summary>
        internal static bool Real(string id)
        {
            if (!Usable || id == null || !_chars.TryGetValue(id, out Chr c)) return false;
            Unit u = c.Units[(int)Kind.Body];
            return u != null && u.Slot >= 0 && _life[u.Slot].Real;
        }

        internal static void EndRefresh(GameWorld w, Camera cam)
        {
            if (!Usable) return;
            try { EndRefreshInner(w, cam); }
            catch (Exception e) { Fault("refresh", e); }
        }

        private static void EndRefreshInner(GameWorld w, Camera cam)
        {
            float now = Time.realtimeSinceStartup;
            // gone characters
            _drop.Clear();
            foreach (var kv in _chars) { Chr c = kv.Value; if (!c.Offered || c.P == null) _drop.Add(kv.Key); }
            for (int i = 0; i < _drop.Count; i++) { ReleaseChar(_chars[_drop[i]]); _chars.Remove(_drop[i]); }

            // others: alive, then corpses (each with distance and rank hysteresis)
            bool others = WantOthers;
            int count = Mathf.Clamp(RtFrame.I(RtDynamicConfig.RealCount, 4), 0, 12);
            float range = Mathf.Clamp(RtFrame.F(RtDynamicConfig.RealRange, 15f), 5f, 60f);
            for (int pass = 0; pass < 2; pass++)
            {
                bool alive = pass == 0;
                int n = 0;
                foreach (var kv in _chars)
                {
                    Chr c = kv.Value;
                    if (c.Alive != alive || n >= MaxCandidates) continue;
                    _sch[n] = c; _sd[n] = c.Dist; _se[n] = others && c.Active; _sc[n] = c.Selected; n++;
                }
                SelectNearest(_sd, _se, _sc, n, alive ? count : MaxCorpses, alive ? range : CorpseRangeM, LeaveExtraM, RankMarginM, _ss, _so);
                for (int i = 0; i < n; i++)
                {
                    Chr c = _sch[i];
                    if (_ss[i]) { c.Selected = true; Want(c, Kind.Body, true); }
                    else if (c.Selected) ReleaseChar(c);
                }
                for (int i = 0; i < n; i++) { Chr c = _sch[i]; if (c.Selected) Want(c, Kind.Weapon, alive); _sch[i] = null; }
            }

            // the local player's own view model and body
            Player me = w != null ? w.MainPlayer : null;
            bool meAlive = me != null && w.AllAlivePlayersList != null && w.AllAlivePlayersList.Contains(me);
            if (_me != null && (!meAlive || !ReferenceEquals(_me.P, me))) { ReleaseChar(_me); _me = null; }
            if (meAlive && _me == null) _me = new Chr { Id = "(own)", P = me, Alive = true, Active = true, Own = true };
            if (_me != null)
            {
                Want(_me, Kind.FpHands, WantOwnWeapon);
                Want(_me, Kind.FpWeapon, WantOwnWeapon);
                Want(_me, Kind.OwnBody, WantOwnBody);
            }

            // states of every used slot (late failures), colours, idle meshes
            for (int s = 0; s < Slots; s++) if (_slotUnit[s] != null && _life[s].Gen > 0) QueryAndTrack(s, now);
            Col.Tick();
            ReleaseIdleMesh(now);
            if (_realChanged) { _realChanged = false; RtDynamic.RequestRefresh(); }
        }

        /// <summary>Queries a slot; a failure gives the character its capsules back and schedules a new try.</summary>
        private static void QueryAndTrack(int s, float now)
        {
            SlotLife l = _life[s];
            bool was = l.Failed;
            if (l.OnQuery(QuerySlot(s, _row0 + s), now)) _realChanged = true;
            if (l.Failed && !was)
            {
                _compFails++; _layoutDirty = true;
                Unit u = _slotUnit[s];
                if (u != null) u.Dirty = true;
                RtModule.Log("[skin] slot " + s + " (" + (u != null ? u.K.ToString() : "?") + ") state " + l.State + ": simple shapes for it, next try in " + RetryAfterFailS.ToString("0") + " s");
            }
        }

        private static long OwnerKey(Chr c, Kind k) => ((long)(c.P != null ? c.P.GetInstanceID() : 0) << 4) | (long)((int)k + 1);

        /// <summary>Gives the character a unit (and a slot) of kind k, or takes it away.</summary>
        private static void Want(Chr c, Kind k, bool on)
        {
            Unit u = c.Units[(int)k];
            if (!on) { if (u != null) ReleaseUnit(u); c.Units[(int)k] = null; return; }
            if (u != null) return;
            int slot = k == Kind.FpHands ? SlotFpHands : k == Kind.FpWeapon ? SlotFpWeapon : k == Kind.OwnBody ? SlotOwnBody : (_free.Count > 0 ? _free.Pop() : -1);
            if (slot < 0) return;   // no slot left: capsules
            if (_slotUnit[slot] != null) ReleaseUnit(_slotUnit[slot]);
            u = new Unit { K = k, C = c, Slot = slot, Owner = OwnerKey(c, k), Dirty = true,
                           Mask = k == Kind.Body ? RtNative.MaskCharacter : k == Kind.Weapon ? WeaponMask(c.P) : RtNative.MaskLocal };
            c.Units[(int)k] = u;
            _slotUnit[slot] = u;
        }

        private static void ReleaseUnit(Unit u)
        {
            if (u.Slot >= 0)
            {
                bool wasReal = _life[u.Slot].Real;
                ClearSlot(_life[u.Slot], u.Slot, _row0 + u.Slot);
                _slotUnit[u.Slot] = null;
                if (u.Slot >= FirstShared) _free.Push(u.Slot);
                if (wasReal && u.K == Kind.Body) _realChanged = true;
                u.Slot = -1;
                _layoutDirty = true;
            }
            Unuse(u.Uses); u.Uses = new MeshReg[0];
            u.Plan = null; u.T = new Transform[0];
            if (u.C != null && u.C.Units[(int)u.K] == u) u.C.Units[(int)u.K] = null;
        }

        private static void ReleaseChar(Chr c)
        {
            for (int k = 0; k < 5; k++) if (c.Units[k] != null) ReleaseUnit(c.Units[k]);
            c.Selected = false;
        }

        // ============================================================================================ LOD
        private static void BuildLod(Chr c)
        {
            c.Groups.Clear(); c.Trans.Clear(); c.LodOf.Clear(); c.LodValid = false;
            if (c.P == null) return;
            _lg.Clear();
            c.P.GetComponentsInChildren(true, _lg);
            for (int g = 0; g < _lg.Count && g < 4096; g++)
            {
                LODGroup grp = _lg[g];
                if (grp == null) continue;
                LOD[] lods = grp.GetLODs();
                if (lods == null || lods.Length == 0) continue;
                int gi = c.Groups.Count;
                var t = new float[lods.Length];
                for (int l = 0; l < lods.Length; l++)
                {
                    t[l] = lods[l].screenRelativeTransitionHeight;
                    Renderer[] rs = lods[l].renderers;
                    if (rs == null) continue;
                    // a renderer may sit in several levels of its group (a weapon part in LOD0 and LOD1): one bit per level
                    for (int k = 0; k < rs.Length && l < 24; k++)
                    {
                        if (rs[k] == null) continue;
                        int id = rs[k].GetInstanceID();
                        if (!c.LodOf.TryGetValue(id, out int v)) v = gi << 24;
                        else if ((v >> 24) != gi) continue;   // already claimed by another group
                        c.LodOf[id] = v | (1 << l);
                    }
                }
                c.Groups.Add(grp); c.Trans.Add(t);
            }
            c.Level = new int[c.Groups.Count];
            for (int i = 0; i < c.Level.Length; i++) c.Level[i] = -1;
            c.LodValid = true;
        }

        private static void UpdateLod(Chr c, Camera cam)
        {
            if (!c.LodValid || cam == null) return;
            Vector3 cp = cam.transform.position;
            float fov = cam.fieldOfView, bias = QualitySettings.lodBias;
            bool changed = false;
            for (int g = 0; g < c.Groups.Count; g++)
            {
                LODGroup grp = c.Groups[g];
                if (grp == null) continue;
                Transform gt = grp.transform;
                Vector3 s = gt.lossyScale;
                float size = Math.Max(Math.Max(Math.Abs(s.x), Math.Abs(s.y)), Math.Abs(s.z)) * grp.size;
                float d = Vector3.Distance(cp, gt.TransformPoint(grp.localReferencePoint));
                float[] t = c.Trans[g];
                int lv = LodLevel(RelativeHeight(fov, d, size) * bias, t, t.Length, c.Level[g], LodHysteresis);
                if (lv != c.Level[g]) { if (c.Level[g] >= 0) changed = true; c.Level[g] = lv; }
            }
            if (changed) for (int k = 0; k < 5; k++) if (c.Units[k] != null) c.Units[k].Dirty = true;
        }

        /// <summary>False when the renderer belongs to a LOD group at a level the game does not draw now.</summary>
        private static bool LodOk(Chr c, Renderer r)
        {
            if (!c.LodValid || !c.LodOf.TryGetValue(r.GetInstanceID(), out int gl)) return true;
            int g = gl >> 24;
            return g >= c.Level.Length || c.Level[g] < 0 || c.Level[g] >= 24 || (gl & (1 << c.Level[g])) != 0;
        }

        // ============================================================================================ gather + signature
        private static Transform RootOf(Unit u)
        {
            Player p = u.C.P;
            if (p == null) return null;
            PlayerBones pb = p.PlayerBones;
            switch (u.K)
            {
                case Kind.FpHands: return _cam != null ? _cam.transform : null;
                case Kind.Weapon:
                case Kind.FpWeapon: return pb != null && pb.WeaponRoot != null && pb.WeaponRoot.Original != null ? pb.WeaponRoot.Original : null;
                default: return pb != null && pb.Pelvis != null && pb.Pelvis.Original != null ? pb.Pelvis.Original : ((Component)p).transform;
            }
        }

        /// <summary>The unit's candidate renderers into _rl (drawn ones only; LOD filtering later). Returns a signature of the set.</summary>
        private static int Gather(Unit u)
        {
            _rl.Clear(); _seen.Clear(); _skipIds.Clear();
            Player p = u.C.P;
            if (p == null) return 0;
            PlayerBody body = p.PlayerBody;
            switch (u.K)
            {
                case Kind.Body:
                case Kind.OwnBody:
                    if (body == null) return 0;
                    body.GetRenderersNonAlloc(_rl);
                    if (u.K == Kind.OwnBody)
                    {
                        Skip(SkinRenderers(body, EBodyModelPart.Head, ref u.C.Head)); Skip(SkinRenderers(body, EBodyModelPart.Hands, ref u.C.Hands));
                    }
                    break;
                case Kind.FpHands:
                    {
                        if (body == null) return 0;
                        Renderer[] hr = SkinRenderers(body, EBodyModelPart.Hands, ref u.C.Hands);
                        for (int i = 0; i < hr.Length; i++) _rl.Add(hr[i]);
                        break;
                    }
                case Kind.Weapon:
                case Kind.FpWeapon:
                    {
                        GameObject go = p.HandsController != null ? p.HandsController.ControllerGameObject : null;
                        if (go == null) return 0;
                        go.GetComponentsInChildren(false, _rl);
                        break;
                    }
            }
            int h = 17;
            int o = 0;
            for (int i = 0; i < _rl.Count; i++)
            {
                Renderer r = _rl[i];
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                // first material in a transparent queue: muzzle flashes, light beams, lenses (switching them must not look like
                // an equipment change); a renderer with some opaque submeshes after a transparent first one is rare and skipped
                Material m0 = r.sharedMaterial;
                if (m0 == null || !RtSceneFilter.QueueSolid(m0.renderQueue)) continue;
                int id = r.GetInstanceID();
                if (_skipIds.Contains(id) || !_seen.Add(id)) continue;
                Mesh m = null;
                if (r is SkinnedMeshRenderer smr) m = smr.sharedMesh;
                else if (r is MeshRenderer) { var mf = r.GetComponent<MeshFilter>(); m = mf != null ? mf.sharedMesh : null; }
                if (m == null) continue;
                _rl[o++] = r;
                unchecked { h = h * 31 + id; h = h * 31 + m.GetInstanceID(); }
            }
            _rl.RemoveRange(o, _rl.Count - o);
            return h == 17 ? 1 : h;
        }

        private static void Skip(Renderer[] rs) { for (int i = 0; i < rs.Length; i++) if (rs[i] != null) _skipIds.Add(rs[i].GetInstanceID()); }

        private static bool DropBone(Transform t, Transform stop)
        {
            if (t == null) return true;
            int id = t.GetInstanceID();
            if (_dropBone.TryGetValue(id, out bool d)) return d;
            d = false;
            for (Transform x = t; x != null && x != stop; x = x.parent) if (IsDropBoneName(x.name)) { d = true; break; }
            _dropBone[id] = d;
            return d;
        }

        // ============================================================================================ plan + composition
        /// <summary>Starts a plan: the renderers the game draws now for this unit (at its LOD), skinned parts first (body, then
        /// dress), rigid gear after: the slot's triangle cap refuses the last ones first. Planned a few per frame (ContinuePlan).</summary>
        private static Plan StartPlan(Unit u, float now)
        {
            Chr c = u.C;
            if (!c.LodValid) BuildLod(c);
            UpdateLod(c, _cam);
            u.Sig = Gather(u);
            var plan = new Plan { At = now, Root = RootOf(u), Own = u.K == Kind.OwnBody, Stop = c.P != null ? ((Component)c.P).transform : null };
            if (plan.Root == null) { plan.Built = true; return plan; }
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < _rl.Count; i++)
                {
                    Renderer r = _rl[i];
                    if ((r is SkinnedMeshRenderer) == (pass == 0) && LodOk(c, r)) plan.Todo.Add(r);
                }
            return plan;
        }

        /// <summary>Plans renderers of the plan until the frame's budget is used (one at least). True when the plan is complete.</summary>
        private static bool ContinuePlan(Plan p, float now, long t0)
        {
            long budget = (long)(BudgetMs * Stopwatch.Frequency / 1000.0);
            do
            {
                if (p.Next >= p.Todo.Count) { p.Built = true; p.Todo.Clear(); return true; }
                Renderer r = p.Todo[p.Next++];
                if (r == null) continue;
                PlanPart pp = PlanFor(r, p.Own, p.Stop, now);
                if (pp != null) p.Parts.Add(pp);
            } while (Stopwatch.GetTimestamp() - t0 < budget);
            if (p.Next >= p.Todo.Count) { p.Built = true; p.Todo.Clear(); }
            return p.Built;
        }

        private static PlanPart PlanFor(Renderer r, bool own, Transform stop, float now)
        {
            Mesh mesh;
            Transform[] bones = null;
            bool rigid;
            if (r is SkinnedMeshRenderer smr)
            {
                mesh = smr.sharedMesh;
                bones = smr.bones;
                rigid = bones == null || bones.Length == 0;
            }
            else { var mf = r.GetComponent<MeshFilter>(); mesh = mf != null ? mf.sharedMesh : null; rigid = true; }
            if (mesh == null) return null;
            if (rigid) { if (own && DropBone(r.transform, stop)) return null; bones = new[] { r.transform }; }
            Material[] mats = r.sharedMaterials;
            int subs = Math.Min(mesh.subMeshCount, 32);
            uint mask = 0u; int tris = 0;
            var mt = new int[mats.Length];
            for (int k = 0; k < subs && k < mats.Length; k++)
            {
                Material m = mats[k];
                if (m == null) continue;
                Shader sh = m.shader;
                if (!KeepMaterial(m.renderQueue, sh != null ? sh.name : null, m.name)) continue;
                SubMeshDescriptor sd = mesh.GetSubMesh(k);
                if (sd.topology != MeshTopology.Triangles || sd.indexCount < 3) continue;
                mask |= 1u << k;
                mt[k] = sd.indexCount / 3;
                tris += mt[k];
            }
            if (mask == 0u) return null;
            var pp = new PlanPart { R = r, Rigid = rigid, Bones = bones, Mats = mats, MatTris = mt, Tris = tris,
                                    Flags = PartFlags(Det3(r.localToWorldMatrix)) };
            if (own && !rigid)
            {
                pp.Drop = new bool[bones.Length];
                for (int j = 0; j < bones.Length; j++) pp.Drop[j] = DropBone(bones[j], stop);
            }
            pp.Reg = Reg(mesh, mask, rigid, tris, now);
            for (int k = 0; k < mats.Length; k++) if (mt[k] > 0) Col.Material(mats[k], out _);   // queue the colour read now
            return pp;
        }

        /// <summary>True when every mesh of the plan is registered (or failed) and the colours are known or waited for long enough.</summary>
        private static bool PlanReady(Plan p, float now)
        {
            if (!p.Built) return false;
            bool coloursDue = now - p.At >= ColourWaitS;
            for (int i = 0; i < p.Parts.Count; i++)
            {
                PlanPart pp = p.Parts[i];
                if (!pp.Reg.Ready && !pp.Reg.Failed) return false;
                if (!coloursDue) for (int k = 0; k < pp.Mats.Length; k++) if (pp.MatTris[k] > 0 && !Col.Material(pp.Mats[k], out _)) return false;
            }
            return true;
        }

        private static readonly int[] _keys = new int[RtNative.SkinMaxPalette];

        /// <summary>The plan -> parts + palette -> RtSkinSetSlot. False when nothing could be shown (the slot is cleared).</summary>
        private static bool Finish(Unit u, Plan p, float now)
        {
            Comp c = _comp;
            c.Reset();
            _tIndexU.Clear(); _tListU.Clear();
            var uses = new List<MeshReg>(p.Parts.Count);
            for (int i = 0; i < p.Parts.Count; i++)
            {
                PlanPart pp = p.Parts[i];
                if (!pp.Reg.Ready || pp.R == null) continue;
                int nb = Math.Min(pp.Bones.Length, _keys.Length);
                for (int j = 0; j < nb; j++) _keys[j] = KeyOf(pp.Bones[j]);
                Color col = PartColour(pp);
                if (c.Add(pp.Reg.Handle, pp.Reg.BoneCount, _keys, nb, pp.Drop, pp.Rigid, pp.Flags, col.r, col.g, col.b, pp.Reg.Tris)) uses.Add(pp.Reg);
            }
            int slot = u.Slot;
            if (c.NParts == 0 || p.Root == null)
            {
                bool was = _life[slot].Real;
                ClearSlot(_life[slot], slot, _row0 + slot);
                _life[slot].Fail(now);
                if (was) _realChanged = true;
                _layoutDirty = true;
                _compFails++;
                return false;
            }
            int g = SetComposition(_life[slot], slot, _row0 + slot, u.Owner, c, u.Mask, (int)QualitySettings.skinWeights, now);
            _compositions++;
            if (g <= 0)
            {
                _compFails++; _realChanged = true; _layoutDirty = true;
                RtModule.Log("[skin] slot " + slot + " (" + u.K + "): RtSkinSetSlot returned " + g + ": simple shapes for it, next try in " + RetryAfterFailS.ToString("0") + " s");
                return false;
            }
            var t = new Transform[c.Keys.Count];
            for (int k = 0; k < t.Length; k++) t[k] = _tListU[_tIndexU[c.Keys[k]]];
            u.T = t; u.Root = p.Root;
            Use(uses); Unuse(u.Uses); u.Uses = uses.ToArray();
            _layoutDirty = true;
            if (c.Refused > 0 && _errors++ < 20) RtModule.Log("[skin] slot " + slot + " (" + u.K + "): " + c.Refused + " part(s) over the slot limits left out (" + c.NParts + " parts, " + c.Tris + " triangles)");
            return true;
        }

        private static readonly Dictionary<int, int> _tIndexU = new Dictionary<int, int>(256);
        private static readonly List<Transform> _tListU = new List<Transform>(256);
        private static int KeyOf(Transform t)
        {
            if (t == null) return 0;
            int id = t.GetInstanceID();
            if (id == 0) return 0;
            if (!_tIndexU.ContainsKey(id)) { _tIndexU[id] = _tListU.Count; _tListU.Add(t); }
            return id;
        }

        private static Color PartColour(PlanPart pp)
        {
            float r = 0f, g = 0f, b = 0f; int w = 0;
            for (int k = 0; k < pp.Mats.Length; k++)
            {
                if (pp.MatTris[k] <= 0) continue;
                Col.Material(pp.Mats[k], out Color c);
                r += c.r * pp.MatTris[k]; g += c.g * pp.MatTris[k]; b += c.b * pp.MatTris[k]; w += pp.MatTris[k];
            }
            return w > 0 ? new Color(r / w, g / w, b / w, 1f) : new Color(Grey, Grey, Grey, 1f);
        }

        // ============================================================================================ meshes
        private static MeshReg Reg(Mesh m, uint subMask, bool rigid, int tris, float now)
        {
            long key = ((long)m.GetInstanceID() << 32) | subMask;
            if (_meshes.TryGetValue(key, out MeshReg r)) { r.LastUsed = now; return r; }
            r = new MeshReg { Key = key, M = m, SubMask = subMask, Rigid = rigid, Tris = tris, LastUsed = now };
            _meshes[key] = r;
            _queue.Add(r);
            return r;
        }

        private static void Use(List<MeshReg> l) { float now = Time.realtimeSinceStartup; for (int i = 0; i < l.Count; i++) { l[i].Refs++; l[i].LastUsed = now; } }
        private static void Unuse(MeshReg[] l) { float now = Time.realtimeSinceStartup; for (int i = 0; i < l.Length; i++) { l[i].Refs--; l[i].LastUsed = now; } }

        private static void ReleaseIdleMesh(float now)
        {
            long found = 0; bool any = false;
            foreach (var kv in _meshes)
            {
                MeshReg r = kv.Value;
                if (r.Refs <= 0 && (r.Ready || r.Failed) && now - r.LastUsed > MeshIdleS) { found = kv.Key; any = true; break; }
            }
            if (!any) return;
            MeshReg x = _meshes[found];
            if (x.Handle >= 0) ReleaseMesh(x.Handle);
            _meshes.Remove(found);
        }

        /// <summary>One registration step of the first queued mesh (one Unity read or the native hand-over). False = queue empty.</summary>
        private static bool RegisterStep()
        {
            if (_queue.Count == 0) return false;
            MeshReg r = _queue[0];
            bool done;
            try { done = Step(r); }
            catch (Exception e) { r.Failed = true; r.Why = e.GetType().Name + ": " + e.Message; done = true; }
            if (done)
            {
                _queue.RemoveAt(0);
                r.V = null; r.I = null; r.W = null; r.BP = null;
                if (r.Failed) { _regFails++; if (_errors++ < 20) RtModule.Log("[skin] mesh '" + (r.M != null ? r.M.name : "?") + "' not used: " + r.Why); }
                else _registered++;
            }
            return true;
        }

        private static bool Step(MeshReg r)
        {
            Mesh m = r.M;
            if (m == null) { r.Failed = true; r.Why = "mesh destroyed"; return true; }
            if (m.vertexCount <= 0 || m.vertexCount > RtNative.SkinMaxMeshVerts) { r.Failed = true; r.Why = m.vertexCount + " vertices"; return true; }
            if (!m.isReadable) return r.Rigid ? StepD3D11(r, m) : FailWith(r, "not readable and skinned");
            switch (r.Phase++)
            {
                case 0: r.V = m.vertices; return false;
                case 1:
                    {
                        int n = 0;
                        for (int k = 0; k < 32 && k < m.subMeshCount; k++) if ((r.SubMask & (1u << k)) != 0) n += (int)m.GetIndexCount(k);
                        var idx = new int[n]; int o = 0;
                        for (int k = 0; k < 32 && k < m.subMeshCount; k++)
                        {
                            if ((r.SubMask & (1u << k)) == 0) continue;
                            int[] s = m.GetIndices(k);
                            Array.Copy(s, 0, idx, o, Math.Min(s.Length, n - o)); o += s.Length;
                        }
                        r.I = idx; r.Tris = n / 3;
                        return false;
                    }
                case 2:
                    if (!r.Rigid)
                    {
                        r.W = m.boneWeights;
                        Matrix4x4[] bp = m.bindposes;
                        r.BoneCount = bp.Length;
                        r.BP = new float[bp.Length * 12];
                        for (int i = 0; i < bp.Length; i++)
                        {
                            Matrix4x4 b = bp[i]; int o = i * 12;
                            r.BP[o] = b.m00; r.BP[o + 1] = b.m01; r.BP[o + 2] = b.m02; r.BP[o + 3] = b.m03;
                            r.BP[o + 4] = b.m10; r.BP[o + 5] = b.m11; r.BP[o + 6] = b.m12; r.BP[o + 7] = b.m13;
                            r.BP[o + 8] = b.m20; r.BP[o + 9] = b.m21; r.BP[o + 10] = b.m22; r.BP[o + 11] = b.m23;
                        }
                        if (r.W == null || r.W.Length != r.V.Length || r.BoneCount == 0) return FailWith(r, "no bone weights");
                    }
                    return false;
                default:
                    return AddCpu(r);
            }
        }

        private static bool FailWith(MeshReg r, string why) { r.Failed = true; r.Why = why; return true; }

        private static bool AddCpu(MeshReg r)
        {
            if (r.V == null || r.I == null || r.I.Length < 3) return FailWith(r, "no triangles");
            GCHandle hv = default(GCHandle), hi = default(GCHandle), hw = default(GCHandle), hb = default(GCHandle);
            try
            {
                hv = GCHandle.Alloc(r.V, GCHandleType.Pinned);
                hi = GCHandle.Alloc(r.I, GCHandleType.Pinned);
                var d = new RtSkinMeshDesc
                {
                    structSize = 112, flags = r.Rigid ? RtNative.SkmRigid : 0u, vertexCount = r.V.Length, indexCount = r.I.Length,
                    positions = hv.AddrOfPinnedObject(), indices = hi.AddrOfPinnedObject(),
                };
                if (!r.Rigid)
                {
                    hw = GCHandle.Alloc(r.W, GCHandleType.Pinned);
                    hb = GCHandle.Alloc(r.BP, GCHandleType.Pinned);
                    d.boneWeights = hw.AddrOfPinnedObject(); d.bindposes = hb.AddrOfPinnedObject(); d.boneCount = r.BoneCount;
                }
                else { d.boneCount = 0; r.BoneCount = 1; }
                return Added(r, AddMesh(ref d));
            }
            finally
            {
                if (hv.IsAllocated) hv.Free();
                if (hi.IsAllocated) hi.Free();
                if (hw.IsAllocated) hw.Free();
                if (hb.IsAllocated) hb.Free();
            }
        }

        private static bool StepD3D11(MeshReg r, Mesh m)
        {
            int stream = m.GetVertexAttributeStream(VertexAttribute.Position);
            if (stream < 0) return FailWith(r, "no positions");
            int pf = RtSceneFilter.PositionFormat((int)m.GetVertexAttributeFormat(VertexAttribute.Position), m.GetVertexAttributeDimension(VertexAttribute.Position));
            if (pf < 0) return FailWith(r, "position format");
            int n = 0;
            for (int k = 0; k < 32 && k < m.subMeshCount; k++) if ((r.SubMask & (1u << k)) != 0) n++;
            var subs = new RtSubmeshDesc[n]; int o = 0, tris = 0;
            for (int k = 0; k < 32 && k < m.subMeshCount; k++)
            {
                if ((r.SubMask & (1u << k)) == 0) continue;
                SubMeshDescriptor sd = m.GetSubMesh(k);
                subs[o++] = new RtSubmeshDesc { indexStart = sd.indexStart, indexCount = sd.indexCount, baseVertex = sd.baseVertex, flags = 0u };
                tris += sd.indexCount / 3;
            }
            // GetNative*BufferPtr syncs with the render thread; the buffers are AddRef'd by native in this same call
            IntPtr vb = m.GetNativeVertexBufferPtr(stream), ib = m.GetNativeIndexBufferPtr();
            if (vb == IntPtr.Zero || ib == IntPtr.Zero) return FailWith(r, "no native buffers");
            GCHandle hs = GCHandle.Alloc(subs, GCHandleType.Pinned);
            try
            {
                var d = new RtSkinMeshDesc
                {
                    structSize = 112, flags = RtNative.SkmD3D11 | RtNative.SkmRigid, vertexCount = m.vertexCount, indexCount = 0,
                    boneCount = 0, submeshCount = n, submeshes = hs.AddrOfPinnedObject(),
                    d3d11 = new RtMeshDesc
                    {
                        vertexBuffer = vb, indexBuffer = ib, vertexCount = m.vertexCount, vertexStride = m.GetVertexBufferStride(stream),
                        positionOffset = m.GetVertexAttributeOffset(VertexAttribute.Position), positionFormat = pf,
                        indexFormat = m.indexFormat == IndexFormat.UInt32 ? 1 : 0,
                    },
                };
                r.Tris = tris; r.BoneCount = 1;
                return Added(r, AddMesh(ref d));
            }
            finally { hs.Free(); }
        }

        private static bool Added(MeshReg r, int h)
        {
            if (h >= 0) { r.Handle = h; r.Ready = true; return true; }
            r.Failed = true; r.Why = "RtSkinAddMesh returned " + h;
            if (h == -2) Fault("RtSkinAddMesh", new InvalidOperationException("the DLL reports the feature as unavailable (-2)"));
            return true;
        }

        // ============================================================================================ per frame
        /// <summary>FPS camera onPreCull (RtDynamic's hook): the pose jobs for this frame.</summary>
        internal static void Schedule()
        {
            if (!Usable || !_scheduledOk) return;
            try
            {
                long t0 = Stopwatch.GetTimestamp();
                ScheduleInner();
                _ticks += Stopwatch.GetTimestamp() - t0;
            }
            catch (Exception e) { Fault("onPreCull", e); }
        }
        private static bool _scheduledOk => _taaOk && _haveArrays && _nE > 0;

        private struct WorldJob : IJobParallelForTransform
        {
            public NativeArray<Matrix4x4> World;
            public void Execute(int i, TransformAccess t) { if (t.isValid) World[i] = t.localToWorldMatrix; }
        }

        private struct RelJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Matrix4x4> World;
            [ReadOnly] public NativeArray<int> EntT, EntRoot;
            [NativeDisableParallelForRestriction] public NativeArray<float> Out;
            public void Execute(int e)
            {
                M34 m = RelRows(RigidRoot(World[EntRoot[e]]), World[EntT[e]]);
                int o = e * 12;
                Out[o] = m.a00; Out[o + 1] = m.a01; Out[o + 2] = m.a02; Out[o + 3] = m.a03;
                Out[o + 4] = m.a10; Out[o + 5] = m.a11; Out[o + 6] = m.a12; Out[o + 7] = m.a13;
                Out[o + 8] = m.a20; Out[o + 9] = m.a21; Out[o + 10] = m.a22; Out[o + 11] = m.a23;
            }
        }

        private static void ScheduleInner()
        {
            _h.Complete();
            var wj = new WorldJob { World = _world };
            JobHandle h = wj.ScheduleReadOnly(_taa, 16);   // read-only (it only reads localToWorldMatrix): all transforms in parallel, not one worker per hierarchy root
            var rj = new RelJob { World = _world, EntT = _entT, EntRoot = _entRoot, Out = _rel };
            _h = rj.Schedule(_nE, 64, h);
            JobHandle.ScheduleBatchedJobs();
            _scheduled = true;
        }

        /// <summary>RtCamera.PreRender, after RtSubmitFrame(ring) and RtDynamic.Submit: this frame's poses, then budgeted work.</summary>
        internal static void Submit(int ring, Camera cam)
        {
            if (!Usable || RtScene.State != RtNative.SceneReady) return;
            long t0 = Stopwatch.GetTimestamp();
            try { SubmitInner(ring, cam, t0); }
            catch (Exception e) { Fault("Submit", e); }
            long dt = Stopwatch.GetTimestamp() - t0;
            _ticks += dt; _frames++;
            if (dt > _ticksMax) _ticksMax = dt;
            float now = Time.realtimeSinceStartup;
            if (now >= _nextLog) { _nextLog = now + 10f; LogWindow(); }
        }

        private static void SubmitInner(int ring, Camera cam, long t0)
        {
            _cam = cam;
            float now = Time.realtimeSinceStartup;
            // 1.4: part times of this frame (the slowest frame of the window is logged with them). A Customs raid of
            // an earlier 1.4 build had one 18.7 ms "skin" prerender with no composition and no mesh in that window: the main thread waited in
            // _h.Complete() (a busy job system runs other jobs on the waiting thread). The pose job is read-only now, and a job that
            // is not done when the poses are wanted is not waited for: native keeps the last poses for this frame (at most one frame
            // in a row, then it waits as before).
            long tp = t0;
            bool posesSkipped = false;
            // 1. poses
            if (_scheduledOk && _scheduled && !_h.IsCompleted && !_poseSkippedLast)
            {
                posesSkipped = true; _poseSkippedLast = true; _poseSkips++;
            }
            else if (_scheduledOk)
            {
                _poseSkippedLast = false;
                if (!_scheduled) ScheduleInner();
                _h.Complete();
                _scheduled = false;
                NativeArray<float>.Copy(_rel, _mats, _nE * 12);
                int n = 0;
                for (int s = 0; s < Slots; s++)
                {
                    if (_slotCount[s] <= 0 || _slotGen[s] <= 0 || _slotUnit[s] == null || _life[s].Gen != _slotGen[s]) continue;
                    _poses[n++] = Pose(s, _slotGen[s], _slotFirst[s], _slotCount[s], RigidRoot(_world[_slotRootG[s]]), _slotCorpse[s]);
                }
                if (n > 0) { SubmitPose(ring, _poses, n, _mats, _nE); _poseFrames++; _matsSum += _nE; }
            }
            long t1 = Stopwatch.GetTimestamp();
            // 2. slots waiting for their build
            for (int s = 0; s < Slots; s++) if (_slotUnit[s] != null && _life[s].Waiting) QueryAndTrack(s, now);
            if (_realChanged) { _realChanged = false; RtDynamic.RequestRefresh(); }
            Col.Tick();
            long t2 = Stopwatch.GetTimestamp();
            // 3. at most one composition step per frame (planning itself is budgeted)
            WorkStep(now, t0);
            long t3 = Stopwatch.GetTimestamp();
            // 4. mesh registration with what is left of the budget (one step when the budget is not spent yet)
            if (Stopwatch.GetTimestamp() - t0 < (long)(BudgetMs * Stopwatch.Frequency / 1000.0)) Pump(_registerStep, BudgetMs, t0);
            long t4 = Stopwatch.GetTimestamp();
            // 5. the pose layout for the next frame (never while the pose job still runs: it reads the layout's arrays)
            if (_layoutDirty && !posesSkipped) Layout();
            long t5 = Stopwatch.GetTimestamp();
            if (t5 - tp > _partMax[5]) { _partMax[0] = t1 - tp; _partMax[1] = t2 - t1; _partMax[2] = t3 - t2; _partMax[3] = t4 - t3; _partMax[4] = t5 - t4; _partMax[5] = t5 - tp; }
        }
        private static bool _poseSkippedLast;
        private static int _poseSkips;
        private static readonly long[] _partMax = new long[6];   // poses, slots, work, register, layout, total of the window's slowest frame
        private static readonly Func<bool> _registerStep = RegisterStep;

        private static bool WorkStep(float now, long t0)
        {
            // a plan still being planned -> a few more renderers
            for (int s = 0; s < Slots; s++)
            {
                Unit u = _slotUnit[s];
                if (u == null || u.Plan == null || u.Plan.Built) continue;
                if (ContinuePlan(u.Plan, now, t0)) AfterPlanned(u, s);
                return true;
            }
            // a plan whose meshes are ready -> composition
            for (int s = 0; s < Slots; s++)
            {
                Unit u = _slotUnit[s];
                if (u == null || u.Plan == null || !PlanReady(u.Plan, now)) continue;
                Plan p = u.Plan; u.Plan = null;
                if (!Finish(u, p, now)) u.Dirty = true;   // a new try after RetryAfterFailS
                return true;
            }
            // a dirty unit -> a new plan
            for (int k = 0; k < Slots; k++)
            {
                int s = (_roundRobin + k) % Slots;
                Unit u = _slotUnit[s];
                if (u == null || !u.Dirty || u.Plan != null || !_life[s].MayCompose(now) || u.C.P == null) continue;
                _roundRobin = (s + 1) % Slots;
                u.Plan = StartPlan(u, now);
                u.Dirty = false;   // after StartPlan: a LOD change found there is part of this plan
                if (ContinuePlan(u.Plan, now, t0)) AfterPlanned(u, s);
                return true;
            }
            // otherwise: one equipment and LOD check round-robin (renderer set signature; LOD levels of the character)
            for (int k = 0; k < Slots; k++)
            {
                int s = (_roundRobin + k) % Slots;
                Unit u = _slotUnit[s];
                if (u == null || u.Dirty || u.Plan != null || u.C.P == null) continue;
                _roundRobin = (s + 1) % Slots;
                int sig = Gather(u);
                if (sig != u.Sig) { u.Dirty = true; u.C.LodValid = false; }
                else UpdateLod(u.C, _cam);
                return false;
            }
            return false;
        }

        /// <summary>A plan with nothing to show (e.g. empty hands): no slot content until the renderer set changes.</summary>
        private static void AfterPlanned(Unit u, int s)
        {
            if (u.Plan == null || u.Plan.Parts.Count > 0) return;
            u.Plan = null;
            if (_life[s].Gen > 0 || _life[s].Owner != 0) { bool was = _life[s].Real; ClearSlot(_life[s], s, _row0 + s); if (was) _realChanged = true; _layoutDirty = true; }
        }

        /// <summary>Unique transforms of every composed slot -> the transform job; entries per slot -> the relative-matrix job.</summary>
        private static void Layout()
        {
            _layoutDirty = false;
            try { _h.Complete(); } catch (Exception) { }
            _scheduled = false;
            _tIndex.Clear(); _tList.Clear();
            int e = 0;
            for (int s = 0; s < Slots; s++)
            {
                _slotCount[s] = 0; _slotGen[s] = 0;
                Unit u = _slotUnit[s];
                if (u == null || _life[s].Gen <= 0 || u.Root == null || u.T.Length == 0) continue;
                if (e + u.T.Length > MaxEntries) { if (_errors++ < 20) RtModule.Log("[skin] slot " + s + ": over " + MaxEntries + " pose matrices this frame, left frozen"); continue; }
                int root = TIndex(u.Root);
                _slotFirst[s] = e; _slotCount[s] = u.T.Length; _slotRootG[s] = root; _slotGen[s] = _life[s].Gen;
                _slotCorpse[s] = !u.C.Alive && !u.C.Own;
                for (int k = 0; k < u.T.Length; k++)
                {
                    Transform x = u.T[k];
                    _entTM[e] = TIndex(x != null ? x : u.Root);   // a destroyed bone follows the root until the next composition
                    _entRootM[e] = root; e++;
                }
            }
            _nE = e; _nT = _tList.Count;
            if (_taaOk && _taa.isCreated) _taa.Dispose();
            _taaOk = false;
            if (_nE == 0) return;
            if (!_haveArrays)
            {
                _world = new NativeArray<Matrix4x4>(MaxEntries + Slots, Allocator.Persistent);
                _entT = new NativeArray<int>(MaxEntries, Allocator.Persistent);
                _entRoot = new NativeArray<int>(MaxEntries, Allocator.Persistent);
                _rel = new NativeArray<float>(MaxEntries * 12, Allocator.Persistent);
                _haveArrays = true;
            }
            NativeArray<int>.Copy(_entTM, _entT, _nE);
            NativeArray<int>.Copy(_entRootM, _entRoot, _nE);
            _taa = new TransformAccessArray(_tList.ToArray(), 8);
            _taaOk = true;
        }

        private static int TIndex(Transform t)
        {
            int id = t.GetInstanceID();
            if (_tIndex.TryGetValue(id, out int i)) return i;
            i = _tList.Count; _tList.Add(t); _tIndex[id] = i;
            return i;
        }

        // ============================================================================================ log
        private static void LogWindow()
        {
            int[] kinds = new int[5]; int real = 0, offered = 0, pending = 0;
            for (int s = 0; s < Slots; s++) { Unit u = _slotUnit[s]; if (u != null && _life[s].Gen > 0) kinds[(int)u.K]++; if (u != null && _life[s].Waiting) pending++; }
            foreach (var kv in _chars) { if (!kv.Value.Offered) continue; offered++; if (Real(kv.Key)) real++; }
            int ready = 0, failed = 0;
            foreach (var kv in _meshes) { if (kv.Value.Ready) ready++; else if (kv.Value.Failed) failed++; }
            double ms = _frames > 0 ? _ticks * 1000.0 / Stopwatch.Frequency / _frames : 0, mx = _ticksMax * 1000.0 / Stopwatch.Frequency;
            if (_frames > 0 || offered > 0)
                RtModule.Log("[skin] slots: " + kinds[0] + " bodies, " + kinds[1] + " weapons, " + (kinds[2] + kinds[3]) + " own view model, " + kinds[4] + " own body ("
                             + pending + " waiting for their build); characters: " + real + " real shape, " + (offered - real) + " simple shapes; compositions " + _compositions
                             + " (" + _compFails + " failed); meshes " + ready + " registered, " + _queue.Count + " queued, " + failed + " not usable (+" + _registered + " / "
                             + _regFails + " in 10 s); pose matrices " + (_poseFrames > 0 ? (_matsSum / _poseFrames).ToString() : "0") + " per frame; main thread "
                             + ms.ToString("F4") + " ms/frame (max " + mx.ToString("F3") + PartText() + ") over " + _frames + " frames"
                             + (_poseSkips > 0 ? "; pose job not done when wanted " + _poseSkips + " time(s): last poses kept for that frame" : ""));
            _ticks = 0; _ticksMax = 0; _poseSkips = 0; Array.Clear(_partMax, 0, _partMax.Length); _frames = 0; _compositions = 0; _compFails = 0; _registered = 0; _regFails = 0; _poseFrames = 0; _matsSum = 0;
        }

        /// The slowest frame's parts (only when it took 1 ms or more).
        private static string PartText()
        {
            double f = 1000.0 / Stopwatch.Frequency;
            if (_partMax[5] * f < 1.0) return "";
            return ": poses " + (_partMax[0] * f).ToString("F1") + ", slots " + (_partMax[1] * f).ToString("F1") + ", composition " + (_partMax[2] * f).ToString("F1")
                   + ", meshes " + (_partMax[3] * f).ToString("F1") + ", layout " + (_partMax[4] * f).ToString("F1");
        }

        // ============================================================================================ colours
        /// <summary>Mean albedo of character materials: _MainTex mean (one GPU readback per batch of up to 64 textures) x _Color,
        /// linear, as RtAlbedo does for the map. Grey 0.25 when unknown.</summary>
        private static class Col
        {
            private const int Batch = 64;
            private static readonly Dictionary<int, Color> _tex = new Dictionary<int, Color>();   // texture id -> linear mean (NaN r = pending)
            private static readonly Dictionary<int, Texture> _pending = new Dictionary<int, Texture>();
            private static readonly List<int> _inFlight = new List<int>(Batch);
            private static RenderTexture _one, _table;
            private static readonly ushort[] _rb = new ushort[Batch * 4];
            private static bool _busy, _done, _err;
            private static float _issuedAt;
            private static int _gen;

            internal static void Reset()
            {
                _tex.Clear(); _pending.Clear(); _inFlight.Clear(); _mat.Clear(); _busy = _done = _err = false; _gen++;
                if (_one != null) { _one.Release(); UnityEngine.Object.Destroy(_one); _one = null; }
                if (_table != null) { _table.Release(); UnityEngine.Object.Destroy(_table); _table = null; }
            }

            /// <summary>The material's linear mean albedo; false while its texture mean is still being read (c = grey then).</summary>
            private static readonly Dictionary<int, Color> _mat = new Dictionary<int, Color>();   // material id -> resolved colour

            internal static bool Material(Material m, out Color c)
            {
                c = new Color(Grey, Grey, Grey, 1f);
                if (m == null) return true;
                int mid = m.GetInstanceID();
                if (_mat.TryGetValue(mid, out c)) return true;
                bool ok = Resolve(m, out c);
                if (ok) _mat[mid] = c;
                return ok;
            }

            private static bool Resolve(Material m, out Color c)
            {
                c = new Color(Grey, Grey, Grey, 1f);
                Color tint = Color.white; bool hasTint = false;
                if (m.HasProperty("_Color")) { Color t = m.GetColor("_Color"); if (!RtSceneFilter.TintIsIgnored(t.r, t.g, t.b, true)) { tint = t.linear; hasTint = true; } }
                Texture tex = m.HasProperty("_MainTex") ? m.GetTexture("_MainTex") : null;
                if (tex == null || tex.dimension != TextureDimension.Tex2D) { if (hasTint) c = tint; return true; }
                int id = tex.GetInstanceID();
                if (_tex.TryGetValue(id, out Color mean))
                {
                    if (float.IsNaN(mean.r)) return false;
                    c = new Color(mean.r * tint.r, mean.g * tint.g, mean.b * tint.b, 1f);
                    return true;
                }
                _tex[id] = new Color(float.NaN, 0f, 0f, 0f);
                _pending[id] = tex;
                return false;
            }

            /// <summary>Every 0.5 s: finish a batch that came back, else issue the next one.</summary>
            internal static void Tick()
            {
                float now = Time.realtimeSinceStartup;
                if (_busy)
                {
                    if (_done) Collect();
                    else if (now - _issuedAt > 3f) { _busy = false; foreach (int id in _inFlight) _tex[id] = new Color(Grey, Grey, Grey, 1f); _inFlight.Clear(); }
                    return;
                }
                if (_pending.Count == 0) return;
                if (!SystemInfo.supportsAsyncGPUReadback) { foreach (var kv in _pending) _tex[kv.Key] = new Color(Grey, Grey, Grey, 1f); _pending.Clear(); return; }
                if (_one == null) { _one = new RenderTexture(1, 1, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "SPT-Redstone RT skin albedo 1x1" }; _one.Create(); }
                if (_table == null) { _table = new RenderTexture(Batch, 1, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "SPT-Redstone RT skin albedo" }; _table.Create(); }
                _inFlight.Clear();
                var cb = new CommandBuffer { name = "SPT-Redstone RT skin albedo" };
                cb.SetRenderTarget(_table);
                cb.ClearRenderTarget(false, true, new Color(Grey, Grey, Grey, 1f));
                foreach (var kv in _pending)
                {
                    if (_inFlight.Count >= Batch) break;
                    int i = _inFlight.Count;
                    _inFlight.Add(kv.Key);
                    if (kv.Value == null) continue;
                    cb.Blit(kv.Value, _one);
                    cb.CopyTexture(_one, 0, 0, 0, 0, 1, 1, _table, 0, 0, i, 0);
                }
                for (int i = 0; i < _inFlight.Count; i++) _pending.Remove(_inFlight[i]);
                Graphics.ExecuteCommandBuffer(cb);
                cb.Release();
                _busy = true; _done = false; _err = false; _issuedAt = now;
                int gen = _gen;
                AsyncGPUReadback.Request(_table, 0, r =>
                {
                    if (gen != _gen) return;
                    _err = r.hasError;
                    if (!_err) { try { r.GetData<ushort>().CopyTo(_rb); } catch (Exception) { _err = true; } }
                    _done = true;
                });
            }

            private static void Collect()
            {
                bool gamma = RtConfig.GammaFrame;
                for (int i = 0; i < _inFlight.Count; i++)
                {
                    Color c = new Color(Grey, Grey, Grey, 1f);
                    if (!_err)
                    {
                        int o = i * 4;
                        float r = Mathf.HalfToFloat(_rb[o]), g = Mathf.HalfToFloat(_rb[o + 1]), b = Mathf.HalfToFloat(_rb[o + 2]);
                        if (!float.IsNaN(r + g + b) && !float.IsInfinity(r + g + b))
                        {
                            c = new Color(Mathf.Clamp01(r), Mathf.Clamp01(g), Mathf.Clamp01(b), 1f);
                            if (gamma) c = c.linear;
                        }
                    }
                    _tex[_inFlight[i]] = c;
                }
                _inFlight.Clear();
                _busy = false; _done = false;
            }
        }
    }
}
