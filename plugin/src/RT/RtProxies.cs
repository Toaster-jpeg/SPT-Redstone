// Characters as simple shapes (proxies) in the ray-traced scene:
//   * the two unit CPU meshes every proxy instance uses (capsule along +Y: radius 1 at the waist, height 1 tip to tip;
//     box: the unit cube centred at 0),
//   * the bone -> proxy table of one character: 12 shapes taken from the game's own PlayerBones.BodyPartColliders (centre,
//     radius, height, direction and size are read once, so bosses and unusual bodies get their own sizes), plus a neck
//     capsule and two foot boxes = 15 (near tier). Mid tier: upper torso, pelvis, thighs, calves (6). Far tier: one body
//     capsule on the pelvis bone (1). Hands and gear are not represented.
// A proxy's world matrix = bone.localToWorldMatrix x Local (Local = T(centre) x R(axis -> unit +Y) x S(size)).
using System;
using System.Collections.Generic;
using EFT;
using UnityEngine;

namespace ToastRT
{
    internal struct RtProxyDef
    {
        internal Transform Bone;
        internal Matrix4x4 Local;
        internal bool Box;          // unit box BLAS (else the unit capsule)
        internal string Name;       // for the bone dump only
    }

    internal sealed class RtProxySet
    {
        internal RtProxyDef[] Near;   // 15 (fewer when a collider is missing)
        internal int[] Mid;           // indices into Near
        internal RtProxyDef Far;
        internal int NearCaps, NearBoxes, MidCaps, MidBoxes;
        internal string Dump = "";
    }

    internal static class RtProxies
    {
        // ---- unit meshes ---------------------------------------------------------------------------------------------
        /// Octagonal capsule along +Y: rings at y = +-0.35 (radius 1) and +-0.46 (radius 0.6), tips at +-0.5. 34 vertices,
        /// 64 triangles. Scaled by (r, h, r) it is a capsule of radius r and total length h (caps about 0.15 h long).
        internal static void Capsule(out float[] pos, out uint[] idx)
        {
            const int S = 8;
            float[] ry = { -0.46f, -0.35f, 0.35f, 0.46f }, rr = { 0.6f, 1f, 1f, 0.6f };
            var p = new List<float>();
            var t = new List<uint>();
            for (int ring = 0; ring < 4; ring++)
                for (int k = 0; k < S; k++)
                {
                    float a = k * (Mathf.PI * 2f / S);
                    p.Add(Mathf.Cos(a) * rr[ring]); p.Add(ry[ring]); p.Add(Mathf.Sin(a) * rr[ring]);
                }
            uint bottom = (uint)(p.Count / 3); p.Add(0f); p.Add(-0.5f); p.Add(0f);
            uint top = (uint)(p.Count / 3); p.Add(0f); p.Add(0.5f); p.Add(0f);
            for (int ring = 0; ring < 3; ring++)
                for (int k = 0; k < S; k++)
                {
                    uint a = (uint)(ring * S + k), b = (uint)(ring * S + (k + 1) % S), c = a + S, d = b + S;
                    t.Add(a); t.Add(c); t.Add(b); t.Add(b); t.Add(c); t.Add(d);
                }
            for (int k = 0; k < S; k++)
            {
                t.Add(bottom); t.Add((uint)k); t.Add((uint)((k + 1) % S));
                t.Add(top); t.Add((uint)(3 * S + (k + 1) % S)); t.Add((uint)(3 * S + k));
            }
            pos = p.ToArray(); idx = t.ToArray();
        }

        internal static void Box(out float[] pos, out uint[] idx)
        {
            pos = new float[24];
            for (int i = 0; i < 8; i++) { pos[i * 3] = (i & 1) != 0 ? 0.5f : -0.5f; pos[i * 3 + 1] = (i & 2) != 0 ? 0.5f : -0.5f; pos[i * 3 + 2] = (i & 4) != 0 ? 0.5f : -0.5f; }
            idx = new uint[] { 0, 2, 1, 1, 2, 3, 4, 5, 6, 5, 7, 6, 0, 1, 4, 1, 5, 4, 2, 6, 3, 3, 6, 7, 0, 4, 2, 2, 4, 6, 1, 3, 5, 3, 7, 5 };
        }

        // ---- the per-character table ---------------------------------------------------------------------------------
        // The 12 game colliders we take (EBodyPartColliderType names); the other hit-zone colliders (eyes, ears, jaw, neck,
        // side chest, spine, back head ...) overlap these and are skipped.
        private static readonly string[] Taken =
        {
            "HeadCommon", "RibcageUp", "RibcageLow", "Pelvis", "LeftUpperArm", "RightUpperArm", "LeftForearm", "RightForearm",
            "LeftThigh", "RightThigh", "LeftCalf", "RightCalf",
        };
        private static readonly string[] MidNames = { "RibcageUp", "Pelvis", "LeftThigh", "RightThigh", "LeftCalf", "RightCalf" };
        private static readonly Quaternion AxisX = Quaternion.Euler(0f, 0f, 90f), AxisZ = Quaternion.Euler(90f, 0f, 0f);

        internal static Quaternion Axis(int direction) => direction == 0 ? AxisX : direction == 2 ? AxisZ : Quaternion.identity;

        /// null when the character has no usable bones (no PlayerBones / no colliders).
        internal static RtProxySet Build(PlayerBones pb, bool dump)
        {
            if (pb == null || pb.BodyPartColliders == null) return null;
            var near = new List<RtProxyDef>(16);
            var names = new List<string>(16);
            var sb = dump ? new System.Text.StringBuilder(1024) : null;
            var skipped = dump ? new System.Text.StringBuilder(256) : null;
            Transform lCalf = null, rCalf = null;
            foreach (BodyPartCollider bpc in pb.BodyPartColliders)
            {
                if (bpc == null) continue;
                Collider c = bpc.Collider;
                string type = bpc.BodyPartColliderType.ToString();
                if (c == null || Array.IndexOf(Taken, type) < 0 || names.Contains(type))
                {
                    if (skipped != null) skipped.Append(skipped.Length > 0 ? " " : "").Append(type).Append(c == null ? "(no collider)" : "");
                    continue;
                }
                Transform t = c.transform;
                RtProxyDef d = new RtProxyDef { Bone = t, Name = type };
                if (c is CapsuleCollider cc)
                {
                    float r = cc.radius, h = Mathf.Max(cc.height, 2f * cc.radius);
                    d.Local = Matrix4x4.TRS(cc.center, Axis(cc.direction), new Vector3(r, h, r));
                    if (sb != null) sb.Append(type).Append("=capsule r").Append(r.ToString("F3")).Append(" h").Append(h.ToString("F3")).Append(" dir").Append(cc.direction);
                }
                else if (c is SphereCollider sc)
                {
                    float r = sc.radius;
                    d.Local = Matrix4x4.TRS(sc.center, Quaternion.identity, new Vector3(r, 2f * r, r));
                    if (sb != null) sb.Append(type).Append("=sphere r").Append(r.ToString("F3"));
                }
                else if (c is BoxCollider bc)
                {
                    d.Box = true;
                    d.Local = Matrix4x4.TRS(bc.center, Quaternion.identity, bc.size);
                    if (sb != null) sb.Append(type).Append("=box ").Append(bc.size.x.ToString("F2")).Append("x").Append(bc.size.y.ToString("F2")).Append("x").Append(bc.size.z.ToString("F2"));
                }
                else
                {
                    if (skipped != null) skipped.Append(skipped.Length > 0 ? " " : "").Append(type).Append("(").Append(c.GetType().Name).Append(")");
                    continue;
                }
                if (sb != null) sb.Append(" on '").Append(t.name).Append("'; ");
                near.Add(d); names.Add(type);
                if (type == "LeftCalf") lCalf = t; else if (type == "RightCalf") rCalf = t;
            }
            if (near.Count < 4) return null;
            // neck: PlayerBones.Neck, the head 0.114 m along its local -X (skeleton.bundle rest pose)
            Transform neck = pb.Neck;
            if (neck != null)
            {
                near.Add(new RtProxyDef { Bone = neck, Name = "Neck", Local = Matrix4x4.TRS(new Vector3(-0.057f, 0f, 0f), AxisX, new Vector3(0.07f, 0.25f, 0.07f)) });
                if (sb != null) sb.Append("Neck=ours on '").Append(neck.name).Append("'; ");
            }
            // feet: the Foot child of each calf bone; box from the ankle towards the toe (local -X), 0.26 x 0.11 x 0.12
            for (int side = 0; side < 2; side++)
            {
                Transform calf = side == 0 ? lCalf : rCalf;
                Transform foot = calf != null ? FindChild(calf, "Foot") : null;
                if (sb != null) sb.Append(side == 0 ? "LFoot=" : "RFoot=").Append(foot != null ? "'" + foot.name + "'" : "not found (calf children: " + Children(calf) + ")").Append("; ");
                if (foot == null) continue;
                near.Add(new RtProxyDef { Bone = foot, Box = true, Name = side == 0 ? "LeftFoot" : "RightFoot",
                                          Local = Matrix4x4.TRS(new Vector3(-0.07f, 0f, 0f), Quaternion.identity, new Vector3(0.26f, 0.11f, 0.12f)) });
            }
            var set = new RtProxySet { Near = near.ToArray() };
            var mid = new List<int>(6);
            foreach (string m in MidNames) { int i = names.IndexOf(m); if (i >= 0) mid.Add(i); }
            set.Mid = mid.ToArray();
            foreach (RtProxyDef d in set.Near) { if (d.Box) set.NearBoxes++; else set.NearCaps++; }
            foreach (int i in set.Mid) { if (set.Near[i].Box) set.MidBoxes++; else set.MidCaps++; }
            // far: one body capsule on the pelvis bone: standing, the spine is local -X and the legs +X (body ~1.8 m)
            Transform pelvis = pb.Pelvis != null ? pb.Pelvis.Original : null;
            if (pelvis == null) pelvis = set.Near[0].Bone;
            set.Far = new RtProxyDef { Bone = pelvis, Name = "Body", Local = Matrix4x4.TRS(new Vector3(0.04f, 0f, 0f), AxisX, new Vector3(0.25f, 1.8f, 0.25f)) };
            if (sb != null)
                set.Dump = sb.ToString() + "far=body capsule on '" + pelvis.name + "'; skipped collider types: " + (skipped.Length > 0 ? skipped.ToString() : "none")
                           + "; near " + set.Near.Length + " (" + set.NearCaps + " capsules, " + set.NearBoxes + " boxes), mid " + set.Mid.Length;
            return set;
        }

        private static Transform FindChild(Transform t, string part)
        {
            for (int i = 0; i < t.childCount; i++)
            {
                Transform c = t.GetChild(i);
                if (c.name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0) return c;
            }
            for (int i = 0; i < t.childCount; i++)
            {
                Transform c = t.GetChild(i);
                for (int k = 0; k < c.childCount; k++)
                    if (c.GetChild(k).name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0) return c.GetChild(k);
            }
            return null;
        }

        private static string Children(Transform t)
        {
            if (t == null) return "no calf";
            var s = new System.Text.StringBuilder();
            for (int i = 0; i < t.childCount && i < 8; i++) s.Append(i > 0 ? ", " : "").Append(t.GetChild(i).name);
            return s.Length > 0 ? s.ToString() : "none";
        }
    }
}
