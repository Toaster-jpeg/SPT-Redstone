// RtFoliage.cs - the opacity of every alpha-tested material (leaves, bushes, cutout props), written as the RT_MAT_OPACITY
// byte of its material rows (RtAlbedo.Desc calls OpacityFlags(slot)). Rays.hlsli uses it as the chance that a ray meeting one
// of its triangles stops there.
//
// Opacity is coverage, not mean alpha: the share of the texels the game's alpha test keeps inside the UV area the leaf
// triangles actually use, weighted by triangle area and by how many renderers use each mesh. The test is the game's own per
// shader family (RtMatFacts in RtAlbedo.cs, from the disassembly of the DEFERRED passes):
//   - common rule:           keep where _MainTex.a >= _Cutoff (0.33 when the shader declares no _Cutoff);
//   - SMap Baked (e0162):    keep where _SpecMap.a >= _CutoutValue (its _MainTex.a is a gloss mask);
//   - Cloth (e0101):         keep where _MainTex.a x _Color.a >= (1 - _CutoutMask.r) x _CutOff, both at uv x _CutoutMaskUVScale.
// For the two family rules the pre-1.3 measurement (_MainTex.a vs _Cutoff) is taken too, for the before/after census line.
// It is measured at load, behind the loading screen (Measure()):
//   1. per alpha-tested material: each texture channel its rule reads blitted to a 512 x 512 RGBA32 target, one AsyncGPUReadback;
//   2. per mesh using it (up to 3, by renderer count): the vertex stream(s) with Position and TexCoord0 and the index buffer,
//      through Mesh.GetVertexBuffer / GetIndexBuffer and AsyncGPUReadback (game meshes are not CPU-readable);
//   3. on the CPU: 16 stratified points per leaf triangle, _MainTex scale/offset applied, texels with alpha >= cutoff counted.
//      Both V orientations are computed and one global vote over all materials picks the orientation. Artists map leaves onto
//      opaque texels, so the right orientation gives the clearly higher coverage (pine: about 0.43 against 0.02-0.08 flipped).
// Fallbacks per material (logged): the built-in table (per material|texture name, gathered over all maps), then the texture's
// mean alpha (the 1x1-mip readback done by RtAlbedo), then 0.5. Camera-facing leaves (GEOM_TYPE_FACING_LEAF) and coverages
// outside 0.02..0.99 (grass cards whose UVs or positions the vertex shader expands) skip step 3.
// No Unity object stays referenced after FinishLoad (only names and numbers until the next map read).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtFoliage
    {
        internal const float DefaultCutoff = 0.33f, DefaultOpacity = 0.5f;
        private const int TexSize = 512, MeshesPerMaterial = 3, SamplesPerTri = 16;
        private const float WaitSeconds = 4f, SliceMs = 4f;

        internal sealed class Entry
        {
            internal string Name, Tex, Shader;
            internal float Cutoff;
            internal bool Facing, Veg;
            internal int Slot, Cell, Renderers;
            internal float Coverage = -1f, CoverageFlip = -1f, Table = -1f, Mean = -1f, Opacity;
            internal int CovTris;
            internal string Source = "";
            internal uint Byte;
            // the game's cut-out rule (RtMatFacts.Cut*) and what it reads; Tex stays the _MainTex name (table and decal-name keys)
            internal int Rule, MaskCell = -1;
            internal string CutTex = "";
            internal float ColorA = 1f;
            // the pre-1.3 rule (_MainTex.a vs _Cutoff) for the census: only for entries whose family rule differs
            internal float LegacyCutoff = DefaultCutoff, LCoverage = -1f, LCoverageFlip = -1f, LMean = -1f, LOpacity = -1f;
            internal int LCell = -1;
            // load-time only (FinishLoad drops them)
            internal Texture Texture, Mask, LegacyTex;
            internal Vector2 Scale, Offset, LScale, LOffset;
            internal Dictionary<long, int> Uses = new Dictionary<long, int>();   // (mesh id << 8 | submesh) -> renderers
        }

        private static readonly List<Entry> _entries = new List<Entry>();
        private static readonly Dictionary<int, int> _byMaterial = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> _bySlot = new Dictionary<int, int>();
        private static readonly Dictionary<int, Mesh> _meshes = new Dictionary<int, Mesh>();
        private static float[] _cellAlpha, _cellRed;
        private static bool _resolved;
        internal static int Measured, VoteFlip;
        internal static double MeasureMs;
        internal static string MeasureNote = "", MeshNote = "";
        private static string _rejects = "";
        private static int _rjSub, _rjFmt, _rjEmpty;
        internal static int Count => _entries.Count;

        internal static void Reset()
        {
            _entries.Clear(); _byMaterial.Clear(); _bySlot.Clear(); _meshes.Clear();
            _cellAlpha = null; _cellRed = null; _resolved = false; _rjSub = _rjFmt = _rjEmpty = 0; _rejects = ""; MeshNote = ""; Measured = 0; VoteFlip = 0; MeasureMs = 0; MeasureNote = "";
        }

        internal static string StripInstance(string n) => n != null && n.EndsWith(" (Instance)", StringComparison.Ordinal) ? n.Substring(0, n.Length - 11) : (n ?? "");

        internal static bool IsVegetationShader(string s) => s != null && (s.Contains("SpeedTree") || s.StartsWith("Nature/", StringComparison.Ordinal));

        /// One kept alpha-tested submesh of a renderer (RtScene.FoliageClassify). Returns true when its material is vegetation.
        internal static bool Register(Material m, Mesh mesh, int sub)
        {
            int id = m.GetInstanceID();
            Entry e;
            if (_byMaterial.TryGetValue(id, out int ei)) e = _entries[ei];
            else
            {
                Shader sh = m.shader;
                bool hasMain = m.HasProperty("_MainTex");
                Texture tex = hasMain ? m.GetTexture("_MainTex") : null;
                // Only properties the current shader declares count (HasProperty asks the shader; a material also keeps saved
                // values of shaders it used before, e.g. _Cutoff 0.5 on every SMap Baked material).
                int rule = RtMatFacts.CutRule(RtMatFacts.RowOf(m.HasProperty));
                e = new Entry
                {
                    Name = StripInstance(m.name), Tex = tex != null ? tex.name : "", Shader = sh != null ? sh.name : "",
                    Rule = rule,
                    Facing = m.IsKeywordEnabled("GEOM_TYPE_FACING_LEAF"),
                    Slot = RtAlbedo.MaterialSlot(m, RtSceneFilter.Material(m).Kind),   // the cached slot Consider already made
                    Scale = hasMain ? m.GetTextureScale("_MainTex") : Vector2.one,
                    Offset = hasMain ? m.GetTextureOffset("_MainTex") : Vector2.zero,
                };
                float legacyCut = m.HasProperty("_Cutoff") ? m.GetFloat("_Cutoff") : DefaultCutoff;
                if (!(legacyCut > 0f && legacyCut < 1f)) legacyCut = DefaultCutoff;
                if (rule == RtMatFacts.CutSpecAlpha)
                {
                    // e0162: discard if _SpecMap.a < _CutoutValue; _SpecMap is sampled at _MainTex's UV (the
                    // program binds no other _ST), so Scale / Offset stay _MainTex's
                    e.Texture = m.HasProperty("_SpecMap") ? m.GetTexture("_SpecMap") : null;
                    e.Cutoff = FamilyCutoff(m.HasProperty("_CutoutValue") ? m.GetFloat("_CutoutValue") : SpecCutoffDefault, SpecCutoffDefault);
                }
                else if (rule == RtMatFacts.CutClothMask)
                {
                    // e0101: discard if _MainTex.a x _Color.a < (1 - _CutoutMask.r) x _CutOff, both sampled at
                    // uv x _CutoutMaskUVScale (the backface variant declares no scale: 1)
                    e.Texture = tex;
                    e.Mask = m.HasProperty("_CutoutMask") ? m.GetTexture("_CutoutMask") : null;
                    e.Cutoff = FamilyCutoff(m.HasProperty("_CutOff") ? m.GetFloat("_CutOff") : 0f, 0f);
                    e.ColorA = m.HasProperty("_Color") ? Mathf.Clamp01(m.GetColor("_Color").a) : 1f;
                    float s = m.HasProperty("_CutoutMaskUVScale") ? m.GetFloat("_CutoutMaskUVScale") : 1f;
                    if (!(Math.Abs(s) > 1e-6f) || float.IsInfinity(s)) s = 1f;
                    e.Scale *= s; e.Offset *= s;
                }
                else { e.Texture = tex; e.Cutoff = legacyCut; }
                e.CutTex = e.Texture != null ? e.Texture.name : "";
                e.Cell = RtAlbedo.Cell(e.Texture);
                e.MaskCell = RtAlbedo.Cell(e.Mask);
                if (rule != RtMatFacts.CutMainAlpha)
                {
                    e.LegacyTex = tex; e.LCell = RtAlbedo.Cell(tex); e.LegacyCutoff = legacyCut;
                    e.LScale = hasMain ? m.GetTextureScale("_MainTex") : Vector2.one;
                    e.LOffset = hasMain ? m.GetTextureOffset("_MainTex") : Vector2.zero;
                }
                e.Table = TableOpacity(e.Name, e.Tex);
                e.Veg = IsVegetationShader(e.Shader) || e.Table >= 0f;
                ei = _entries.Count;
                _entries.Add(e);
                _byMaterial[id] = ei;
                _bySlot[e.Slot] = ei;
            }
            e.Renderers++;
            if (mesh != null)
            {
                int mid = mesh.GetInstanceID();
                long key = ((long)mid << 8) | (uint)(sub & 0xFF);
                e.Uses.TryGetValue(key, out int c);
                e.Uses[key] = c + 1;
                _meshes[mid] = mesh;
            }
            return e.Veg;
        }

        /// Called from RtAlbedo.Poll: the whole-texture mean (stored values, 1x1 mip) of texture cell i, n = cell count. Alpha is
        /// the fallback opacity of the alpha rules; red is the cloth mask's.
        internal static void NoteCell(int i, int n, Color c)
        {
            if (_cellAlpha == null || _cellAlpha.Length < n)
            {
                _cellAlpha = new float[n]; _cellRed = new float[n];
                for (int k = 0; k < n; k++) _cellAlpha[k] = _cellRed[k] = -1f;
            }
            if (i < 0 || i >= _cellAlpha.Length) return;
            bool bad = float.IsNaN(c.r) || float.IsNaN(c.a);
            _cellAlpha[i] = bad ? -1f : Mathf.Clamp01(c.a);
            _cellRed[i] = bad ? -1f : Mathf.Clamp01(c.r);
        }

        private static float CellMean(float[] t, int cell) => t != null && cell >= 0 && cell < t.Length ? t[cell] : -1f;

        // ------------------------------------------------------------------ the game's cut-out rules (pure; test/MatSourceTest.cs)

        /// Shader property defaults (shaders-index: _CutoutValue 0.5, _CutOff 0.0). An unset _CutoutMask samples the shader's
        /// default texture "cutoutmask", which is not one of Unity's named defaults: taken as Unity's grey (0.5) [inferred].
        internal const float SpecCutoffDefault = 0.5f, MaskDefault = 0.5f;

        internal static float FamilyCutoff(float v, float dflt) => float.IsNaN(v) || float.IsInfinity(v) ? dflt : Mathf.Clamp01(v);

        /// The byte threshold of a single-channel rule: a texel is kept when its stored byte >= this (the game discards v < cutoff).
        internal static int CutByteOf(float cutoff) => Mathf.Clamp(Mathf.CeilToInt(cutoff * 255f - 1e-3f), 0, 255);

        /// Cloth (e0101): the texel stays unless _MainTex.a x _Color.a < (1 - _CutoutMask.r) x _CutOff.
        internal static bool ClothKeeps(float a, float colorA, float mask, float cutOff) => !(a * colorA < (1f - mask) * cutOff);

        /// Whether the rule can discard any texel at this cutoff (Cloth with _CutOff 0 never does; that is most cloth).
        /// RtSceneFilter can use GameAlphaTest(Material) to mark such materials alpha-tested whatever their queue.
        internal static bool CanCut(int rule, float cutoff, float colorA) =>
            rule == RtMatFacts.CutClothMask ? !ClothKeeps(0f, colorA, 0f, cutoff) : cutoff > 0f;

        /// The game discards texels of this material in its G-buffer pass whatever its queue or keywords (SMap Baked, Cloth):
        /// true when its family rule is not the common one and can cut at the material's values.
        internal static bool GameAlphaTest(Material m)
        {
            if (m == null) return false;
            int rule = RtMatFacts.CutRule(RtMatFacts.RowOf(m.HasProperty));
            if (rule == RtMatFacts.CutSpecAlpha) return CanCut(rule, FamilyCutoff(m.HasProperty("_CutoutValue") ? m.GetFloat("_CutoutValue") : SpecCutoffDefault, SpecCutoffDefault), 1f);
            if (rule == RtMatFacts.CutClothMask)
                return CanCut(rule, FamilyCutoff(m.HasProperty("_CutOff") ? m.GetFloat("_CutOff") : 0f, 0f), m.HasProperty("_Color") ? Mathf.Clamp01(m.GetColor("_Color").a) : 1f);
            return false;
        }

        /// The keep plane of one rule over the 512 x 512 readback: single-channel rules return the channel itself with its byte
        /// threshold; the cloth rule combines both channels into 255 / 0 (threshold 128). A missing texture reads its shader
        /// default: _MainTex white (1), _CutoutMask MaskDefault.
        internal static byte[] KeepPlane(int rule, byte[] a, byte[] mask, float colorA, float cutoff, int n, out int cut)
        {
            if (rule != RtMatFacts.CutClothMask) { cut = CutByteOf(cutoff); return a; }
            cut = 128;
            var p = new byte[n];
            for (int k = 0; k < n; k++)
            {
                float av = a != null && k < a.Length ? a[k] / 255f : 1f, mv = mask != null && k < mask.Length ? mask[k] / 255f : MaskDefault;
                p[k] = ClothKeeps(av, colorA, mv, cutoff) ? (byte)255 : (byte)0;
            }
            return p;
        }

        /// The whole-texture fallback (no UV measurement) of an entry's rule from the cell means: common / Baked = the mean alpha
        /// of the cut-out texture; Cloth = 1 when it cannot cut, else the mask's mean red (the kept share for a binary mask under
        /// an opaque _MainTex), else the mean alpha of _MainTex.
        internal static float RuleMean(int rule, float cutAlphaMean, float maskRedMean, float cutoff, float colorA)
        {
            if (rule != RtMatFacts.CutClothMask) return cutAlphaMean;
            if (!CanCut(rule, cutoff, colorA)) return 1f;
            return maskRedMean >= 0f ? maskRedMean : cutAlphaMean;
        }

        // ------------------------------------------------------------------ the measurement (iterator, behind the loading screen)

        // Readback helpers. Every readback copies its data in its completion callback: a request's result lives only for the
        // frame it completes in and is disposed the frame after (a disposed request reports hasError), so reading them all after
        // the wait loop would lose every request that finished before the last one.
        // A buffer whose async readback really errors is read once synchronously (GraphicsBuffer.GetData).
        private sealed class Rb
        {
            internal bool Done, Err; internal byte[] Data;
            // chan 0..3: keep that channel of an RGBA32 texture readback; -1: the raw bytes (mesh buffers)
            internal Action<AsyncGPUReadbackRequest> Cb(int chan) => r =>
            {
                Err = r.hasError;
                if (!Err)
                {
                    try
                    {
                        var d = r.GetData<byte>();
                        if (chan >= 0)
                        {
                            if (d.Length >= TexSize * TexSize * 4) { Data = new byte[TexSize * TexSize]; for (int k = 0; k < Data.Length; k++) Data[k] = d[k * 4 + chan]; }
                            else Err = true;
                        }
                        else Data = d.ToArray();
                    }
                    catch (Exception) { Err = true; }
                }
                Done = true;
            };
        }
        private sealed class MeshData { internal Rb Vb, Uvb, Ib; internal GraphicsBuffer VbBuf, UvBuf, IbBuf; internal bool Ok; internal string Why = ""; }
        private const double SyncBudgetMs = 400;
        internal static int MeshAsyncOk, MeshSyncOk, MeshFailed, TexOk, TexErr;
        internal static string BufTarget = "";
        private static bool SyncRead(GraphicsBuffer b, Rb rb)
        {
            if (b == null) return false;
            try { var a = new byte[b.count * b.stride]; b.GetData(a); rb.Data = a; rb.Err = false; return true; }
            catch (Exception) { return false; }
        }

        internal static IEnumerable Measure(int source)
        {
            var sw = Stopwatch.StartNew();
            if (source != 0 || _entries.Count == 0) { MeasureNote = source != 0 ? "not measured (Leaf opacity source " + source + ")" : "no alpha-tested materials"; yield break; }
            if (!SystemInfo.supportsAsyncGPUReadback) { MeasureNote = "not measured (no async GPU readback)"; yield break; }
            // which meshes per material (top MeshesPerMaterial by renderers), which textures
            var want = new List<KeyValuePair<long, int>>[_entries.Count];
            var meshIds = new HashSet<int>();
            var texReq = new Dictionary<long, Rb>();   // (texture id << 2 | channel) -> readback of that channel
            MeshAsyncOk = MeshSyncOk = MeshFailed = TexOk = TexErr = 0; BufTarget = "";
            var texOf = new Dictionary<long, Texture>();
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry e = _entries[i];
                if (e.Facing) continue;
                bool any = Want2D(e.Texture, 3, texOf);
                if (e.Rule == RtMatFacts.CutClothMask) any |= Want2D(e.Mask, 0, texOf) | e.Texture == null;   // missing textures read their defaults
                if (e.Rule != RtMatFacts.CutMainAlpha) Want2D(e.LegacyTex, 3, texOf);
                if (!any)
                {
                    // SMap Baked without a _SpecMap: the shader samples white (alpha 1), so the rule keeps every texel or none
                    if (e.Rule == RtMatFacts.CutSpecAlpha && e.Texture == null) { e.Coverage = e.CoverageFlip = 255 >= CutByteOf(e.Cutoff) ? 1f : 0f; Measured++; }
                    continue;
                }
                var l = new List<KeyValuePair<long, int>>(e.Uses);
                l.Sort((a, b) => b.Value.CompareTo(a.Value));
                if (l.Count > MeshesPerMaterial) l.RemoveRange(MeshesPerMaterial, l.Count - MeshesPerMaterial);
                want[i] = l;
                foreach (var kv in l) meshIds.Add((int)(kv.Key >> 8));
            }
            // textures: Blit to one 512 x 512 RGBA32 target, a readback after each (the request copies at its place in the stream)
            RenderTexture rt = null;
            var meshData = new Dictionary<int, MeshData>();
            try
            {
                rt = new RenderTexture(TexSize, TexSize, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "SPT-Redstone RT leaf alpha", useMipMap = false };
                rt.Create();
                foreach (var kv in texOf)
                {
                    if (kv.Value == null) continue;
                    Graphics.Blit(kv.Value, rt);
                    var rb = new Rb();
                    texReq[kv.Key] = rb;
                    AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32, rb.Cb((int)(kv.Key & 3)));
                }
                foreach (int mid in meshIds)
                {
                    var md = new MeshData();
                    meshData[mid] = md;
                    if (!_meshes.TryGetValue(mid, out Mesh mesh) || mesh == null) { md.Why = "gone"; continue; }
                    int ps = mesh.GetVertexAttributeStream(VertexAttribute.Position), us = mesh.GetVertexAttributeStream(VertexAttribute.TexCoord0);
                    if (ps < 0 || us < 0) { md.Why = "no position or uv0"; continue; }
                    try
                    {
                        md.VbBuf = mesh.GetVertexBuffer(ps);
                        md.IbBuf = mesh.GetIndexBuffer();
                        if (md.VbBuf == null || md.IbBuf == null) { md.Why = "no GPU buffer"; continue; }
                        if (BufTarget.Length == 0) BufTarget = "vertex " + md.VbBuf.target + ", index " + md.IbBuf.target;
                        md.Vb = new Rb(); AsyncGPUReadback.Request(md.VbBuf, md.Vb.Cb(-1));
                        if (us != ps) { md.UvBuf = mesh.GetVertexBuffer(us); md.Uvb = new Rb(); AsyncGPUReadback.Request(md.UvBuf, md.Uvb.Cb(-1)); }
                        md.Ib = new Rb(); AsyncGPUReadback.Request(md.IbBuf, md.Ib.Cb(-1));
                        md.Ok = true;
                    }
                    catch (Exception ex) { md.Why = ex.GetType().Name; md.Ok = false; }
                }
            }
            catch (Exception ex) { MeasureNote = "readback set-up failed: " + ex.GetType().Name; }
            // wait (bounded)
            float t0 = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - t0 < WaitSeconds)
            {
                bool pending = false;
                foreach (var r in texReq.Values) if (!r.Done) { pending = true; break; }
                if (!pending) foreach (var md in meshData.Values) if (md.Ok && (!md.Vb.Done || !md.Ib.Done || (md.UvBuf != null && !md.Uvb.Done))) { pending = true; break; }
                if (!pending) break;
                yield return null;
            }
            if (rt != null) { rt.Release(); UnityEngine.Object.Destroy(rt); rt = null; }
            // texture channels (bytes, both orientations read from the same array)
            var alphaOf = new Dictionary<long, byte[]>();
            foreach (var kv in texReq)
            {
                Rb r = kv.Value;
                if (!r.Done || r.Err || r.Data == null) { TexErr++; continue; }
                TexOk++;
                alphaOf[kv.Key] = r.Data;
            }
            // Buffers whose async readback errored (or never came back): one synchronous read each, within a time budget
            var syncSw = Stopwatch.StartNew();
            foreach (var md in meshData.Values)
            {
                if (!md.Ok) continue;
                bool okA = Good(md.Vb) && Good(md.Ib) && (md.UvBuf == null || Good(md.Uvb));
                if (okA) { MeshAsyncOk++; continue; }
                bool okS = syncSw.Elapsed.TotalMilliseconds < SyncBudgetMs
                           && (Good(md.Vb) || SyncRead(md.VbBuf, md.Vb)) && (Good(md.Ib) || SyncRead(md.IbBuf, md.Ib))
                           && (md.UvBuf == null || Good(md.Uvb) || SyncRead(md.UvBuf, md.Uvb));
                if (okS) MeshSyncOk++; else MeshFailed++;
            }
            double syncMs = syncSw.Elapsed.TotalMilliseconds;
            // per material, per wanted mesh: the coverage in both V orientations
            var slice = Stopwatch.StartNew();
            var bytesOf = new Dictionary<int, byte[][]>();
            double voteLog = 0;   // sum over materials of renderers x log(covFlip / cov): > 0 = flipped is right
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry e = _entries[i];
                if (want[i] == null) continue;
                // the rule's keep plane; a texture whose readback failed leaves the entry to the fallbacks (never its default)
                byte[] a = Chan(e.Texture, 3, alphaOf, out bool aOk), mk = Chan(e.Mask, 0, alphaOf, out bool mOk);
                if (!aOk || !mOk || (a == null && e.Rule != RtMatFacts.CutClothMask)) continue;
                byte[] alpha = KeepPlane(e.Rule, a, mk, e.ColorA, e.Cutoff, TexSize * TexSize, out int cutB);
                byte[] lAlpha = e.Rule != RtMatFacts.CutMainAlpha ? Chan(e.LegacyTex, 3, alphaOf, out bool lOk) : null;
                int lCut = CutByteOf(e.LegacyCutoff);
                double wA = 0, cA = 0, cB = 0, lW = 0, lA = 0, lB = 0; int tris = 0;
                foreach (var kv in want[i])
                {
                    int mid = (int)(kv.Key >> 8), sub = (int)(kv.Key & 0xFF);
                    if (!meshData.TryGetValue(mid, out MeshData md) || !md.Ok || !_meshes.TryGetValue(mid, out Mesh mesh) || mesh == null) continue;
                    if (!bytesOf.TryGetValue(mid, out byte[][] raw))
                    {
                        raw = new byte[3][];
                        raw[0] = md.Vb.Data;
                        raw[1] = md.UvBuf == null ? raw[0] : md.Uvb.Data;
                        raw[2] = md.Ib.Data;
                        bytesOf[mid] = raw;
                    }
                    if (raw[0] == null || raw[1] == null || raw[2] == null) continue;
                    if (!Coverage(mesh, sub, raw, alpha, cutB, e.Scale, e.Offset, out double w, out double ca, out double cb, out int nt)) continue;
                    wA += w * kv.Value; cA += ca * kv.Value; cB += cb * kv.Value; tris += nt;
                    if (lAlpha != null && Coverage(mesh, sub, raw, lAlpha, lCut, e.LScale, e.LOffset, out double lw, out double la, out double lb, out int _))
                    { lW += lw * kv.Value; lA += la * kv.Value; lB += lb * kv.Value; }
                    if (slice.Elapsed.TotalMilliseconds > SliceMs) { yield return null; slice.Restart(); }
                }
                if (lW > 0) { e.LCoverage = (float)(lA / lW); e.LCoverageFlip = (float)(lB / lW); }
                if (wA <= 0) continue;
                e.Coverage = (float)(cA / wA); e.CoverageFlip = (float)(cB / wA); e.CovTris = tris;
                voteLog += e.Renderers * Math.Log((e.CoverageFlip + 0.01) / (e.Coverage + 0.01));
                Measured++;
            }
            VoteFlip = voteLog > 0 ? 1 : 0;
            if (VoteFlip == 1)
                foreach (Entry e in _entries)
                {
                    float t = e.Coverage; e.Coverage = e.CoverageFlip; e.CoverageFlip = t;
                    t = e.LCoverage; e.LCoverage = e.LCoverageFlip; e.LCoverageFlip = t;
                }
            int mSetup = 0;
            foreach (var md in meshData.Values) if (!md.Ok) mSetup++;
            MeshNote = "mesh buffers: async readback " + MeshAsyncOk + ", synchronous read " + MeshSyncOk + " (" + syncMs.ToString("F0")
                       + " ms), failed " + MeshFailed + ", not issued " + mSetup + " (" + BufTarget + "); textures: async " + TexOk + ", error " + TexErr
                       + "; coverage rejects " + _rejects;
            foreach (var md in meshData.Values) { md.VbBuf?.Dispose(); md.UvBuf?.Dispose(); md.IbBuf?.Dispose(); }
            MeasureMs = sw.Elapsed.TotalMilliseconds;
            MeasureNote = Measured + " of " + _entries.Count + " measured (" + texReq.Count + " textures, " + meshData.Count + " meshes, "
                          + alphaOf.Count + " alpha readbacks; " + MeshNote + "), V orientation " + (VoteFlip == 1 ? "flipped" : "as stored") + " (vote " + voteLog.ToString("F1") + ")";
        }

        private static bool Good(Rb r) => r != null && r.Done && !r.Err && r.Data != null;

        private static long ChanKey(Texture t, int chan) => ((long)t.GetInstanceID() << 2) | (uint)(chan & 3);

        /// Ask for one channel of a 2D texture; false when there is nothing to read.
        private static bool Want2D(Texture t, int chan, Dictionary<long, Texture> texOf)
        {
            if (t == null || t.dimension != TextureDimension.Tex2D) return false;
            texOf[ChanKey(t, chan)] = t;
            return true;
        }

        /// The read channel of a texture: null with ok = true when there is no texture (the rule uses the shader default),
        /// ok = false when a texture was there but could not be read.
        private static byte[] Chan(Texture t, int chan, Dictionary<long, byte[]> data, out bool ok)
        {
            ok = true;
            if (t == null) return null;
            ok = t.dimension == TextureDimension.Tex2D && data.TryGetValue(ChanKey(t, chan), out byte[] d) && d != null;
            return ok ? data[ChanKey(t, chan)] : null;
        }

        private static readonly float[] _b1 = new float[SamplesPerTri], _b2 = new float[SamplesPerTri];
        static RtFoliage()
        {
            // 16 points uniform over a triangle: 4 x 4 sub-triangles, the centroid of each
            int n = 4, k = 0;
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n - i; j++)
                {
                    _b1[k] = (i + 1f / 3f) / n; _b2[k] = (j + 1f / 3f) / n; k++;
                    if (j < n - i - 1) { _b1[k] = (i + 2f / 3f) / n; _b2[k] = (j + 2f / 3f) / n; k++; }
                }
        }

        private static float ReadComp(byte[] d, int off, VertexAttributeFormat f)
        {
            if (f == VertexAttributeFormat.Float32) return BitConverter.ToSingle(d, off);
            return Mathf.HalfToFloat(BitConverter.ToUInt16(d, off));
        }

        /// Area-weighted coverage of one submesh: w = total area, ca / cb = covered area (V as stored / flipped).
        private static bool Coverage(Mesh mesh, int sub, byte[][] raw, byte[] alpha, int cut, Vector2 scale, Vector2 offset, out double w, out double ca, out double cb, out int tris)
        {
            w = ca = cb = 0; tris = 0;
            if (sub >= mesh.subMeshCount) { _rjSub++; return false; }
            SubMeshDescriptor sd = mesh.GetSubMesh(sub);
            if (sd.topology != MeshTopology.Triangles) { _rjSub++; return false; }
            VertexAttributeFormat pf = mesh.GetVertexAttributeFormat(VertexAttribute.Position), uf = mesh.GetVertexAttributeFormat(VertexAttribute.TexCoord0);
            if ((pf != VertexAttributeFormat.Float32 && pf != VertexAttributeFormat.Float16) || (uf != VertexAttributeFormat.Float32 && uf != VertexAttributeFormat.Float16)) { _rjFmt++; return false; }
            if (mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord0) < 2) { _rjFmt++; return false; }
            int ps = mesh.GetVertexAttributeStream(VertexAttribute.Position), us = mesh.GetVertexAttributeStream(VertexAttribute.TexCoord0);
            int pStride = mesh.GetVertexBufferStride(ps), uStride = mesh.GetVertexBufferStride(us);
            int pOff = mesh.GetVertexAttributeOffset(VertexAttribute.Position), uOff = mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord0);
            int pSz = pf == VertexAttributeFormat.Float32 ? 4 : 2, uSz = uf == VertexAttributeFormat.Float32 ? 4 : 2;
            bool i32 = mesh.indexFormat == IndexFormat.UInt32;
            int isz = i32 ? 4 : 2, vcount = mesh.vertexCount;
            byte[] vb = raw[0], ub = raw[1], ib = raw[2];
            float sx = scale.x, sy = scale.y, ox = offset.x, oy = offset.y;
            for (int t = 0; t + 2 < sd.indexCount; t += 3)
            {
                int ia = (sd.indexStart + t) * isz;
                if (ia + 3 * isz > ib.Length) break;
                int v0 = (int)(i32 ? BitConverter.ToUInt32(ib, ia) : BitConverter.ToUInt16(ib, ia)) + sd.baseVertex;
                int v1 = (int)(i32 ? BitConverter.ToUInt32(ib, ia + isz) : BitConverter.ToUInt16(ib, ia + isz)) + sd.baseVertex;
                int v2 = (int)(i32 ? BitConverter.ToUInt32(ib, ia + 2 * isz) : BitConverter.ToUInt16(ib, ia + 2 * isz)) + sd.baseVertex;
                if (v0 < 0 || v1 < 0 || v2 < 0 || v0 >= vcount || v1 >= vcount || v2 >= vcount) continue;
                int p0 = v0 * pStride + pOff, p1 = v1 * pStride + pOff, p2 = v2 * pStride + pOff;
                int q0 = v0 * uStride + uOff, q1 = v1 * uStride + uOff, q2 = v2 * uStride + uOff;
                if (p0 + 3 * pSz > vb.Length || p1 + 3 * pSz > vb.Length || p2 + 3 * pSz > vb.Length) continue;
                if (q0 + 2 * uSz > ub.Length || q1 + 2 * uSz > ub.Length || q2 + 2 * uSz > ub.Length) continue;
                var a0 = new Vector3(ReadComp(vb, p0, pf), ReadComp(vb, p0 + pSz, pf), ReadComp(vb, p0 + 2 * pSz, pf));
                var a1 = new Vector3(ReadComp(vb, p1, pf), ReadComp(vb, p1 + pSz, pf), ReadComp(vb, p1 + 2 * pSz, pf));
                var a2 = new Vector3(ReadComp(vb, p2, pf), ReadComp(vb, p2 + pSz, pf), ReadComp(vb, p2 + 2 * pSz, pf));
                float area = 0.5f * Vector3.Cross(a1 - a0, a2 - a0).magnitude;
                if (!(area > 0f) || float.IsInfinity(area)) continue;
                float u0 = ReadComp(ub, q0, uf), w0 = ReadComp(ub, q0 + uSz, uf);
                float u1 = ReadComp(ub, q1, uf), w1 = ReadComp(ub, q1 + uSz, uf);
                float u2 = ReadComp(ub, q2, uf), w2 = ReadComp(ub, q2 + uSz, uf);
                int hitA = 0, hitB = 0;
                for (int s = 0; s < SamplesPerTri; s++)
                {
                    float b1 = _b1[s], b2 = _b2[s], b0 = 1f - b1 - b2;
                    float u = (b0 * u0 + b1 * u1 + b2 * u2) * sx + ox, v = (b0 * w0 + b1 * w1 + b2 * w2) * sy + oy;
                    if (float.IsNaN(u) || float.IsNaN(v) || Math.Abs(u) > 1e4f || Math.Abs(v) > 1e4f) continue;
                    u -= Mathf.Floor(u); v -= Mathf.Floor(v);
                    int col = Math.Min(TexSize - 1, (int)(u * TexSize));
                    int rowA = Math.Min(TexSize - 1, (int)(v * TexSize)), rowB = TexSize - 1 - rowA;
                    if (alpha[rowA * TexSize + col] >= cut) hitA++;
                    if (alpha[rowB * TexSize + col] >= cut) hitB++;
                }
                w += area; ca += area * hitA / (double)SamplesPerTri; cb += area * hitB / (double)SamplesPerTri;
                tris++;
            }
            if (!(w > 0)) _rjEmpty++;
            _rejects = "submesh " + _rjSub + ", format " + _rjFmt + ", no area/ranges " + _rjEmpty;
            return w > 0;
        }

        /// After Measure: drop every Unity object reference (the map's textures / meshes must not stay reachable).
        internal static void FinishLoad()
        {
            foreach (Entry e in _entries) { e.Texture = null; e.Mask = null; e.LegacyTex = null; e.Uses = null; }
            _meshes.Clear();
        }

        // ------------------------------------------------------------------ the opacity per material row

        /// RT_MAT_OPACITY byte for the albedo slot's material row (RtAlbedo.Desc ORs it in); 0 for opaque materials.
        internal static uint OpacityFlags(int slot)
        {
            if (_entries.Count == 0) return 0u;
            if (!_resolved) ResolveAll();
            return _bySlot.TryGetValue(slot, out int ei) ? _entries[ei].Byte << RtNative.MatOpacityShift : 0u;
        }

        internal static float Pick(int source, float coverage, float table, float mean, bool facing, out string src, float coverageFlip = -1f)
        {
            // >= 0.99 in both V orientations means the used UV area is solid whichever way up (e.g. the fallen-pine stumps, whose
            // Fronds_2 pieces are wood mapped on the atlas' opaque part), so it is accepted. The 0.99 guard (grass cards whose UVs
            // the vertex shader expands) still rejects a 1.0 that the other orientation contradicts.
            bool covOk = !facing && coverage > 0.02f && (coverage < 0.99f || coverageFlip >= 0.99f);
            if (source == 0 && covOk) { src = "coverage"; return coverage; }
            if (source <= 1 && table >= 0f) { src = "table"; return table; }
            if (mean >= 0f) { src = "mean alpha"; return mean; }
            src = "default"; return DefaultOpacity;
        }

        /// Cutout decal sheets (cracks, sand, dirt, moss on walls and floors: a sheet a few cm over a surface) must not occlude
        /// the rays that start on that surface: opacity ~0 (byte 1). RtSceneFilter.Material also leaves these out of the scene
        /// (SubCutoutDecal). "footstep" covers sheets such as paper_garbage2_footsteps; "stainless" is not a stain.
        internal static bool IsDecalName(string material, string texture)
        {
            string n = (material + " " + texture).ToLowerInvariant();
            return n.Contains("decal") || n.Contains("crack") || n.Contains("leak") || (n.Contains("stain") && !n.Contains("stainless")) || n.Contains("dirt")
                   || n.Contains("_mask") || n.Contains("puddle") || n.Contains("footstep");
        }

        /// Opacity of one entry: vegetation clamped to [0.05, 0.95] (a leaf layer is never fully open or solid), decals ~0.
        internal static float Resolve(Entry e, int source)
        {
            float o = Pick(source, e.Coverage, e.Table, e.Mean, e.Facing, out e.Source, e.CoverageFlip);
            if (!e.Veg && IsDecalName(e.Name, e.Tex)) { o = 0f; e.Source = "decal (0)"; }   // whatever the source (RtSceneFilter keeps them out anyway)
            else if (e.Source == "default" || e.Source == "mean alpha")
            {
                float byName = NameOpacity(e.Name);
                if (source <= 1 && byName >= 0f && e.Veg) { o = byName; e.Source = "table (material name)"; }
                else if (!e.Veg && e.Source == "default") { o = NonVegDefault; e.Source = "default (non-vegetation)"; }
            }
            if (e.Veg) o = Mathf.Clamp(o, RtRays.VegOpacityMin, RtRays.VegOpacityMax);
            return Mathf.Clamp01(o);
        }
        internal const float NonVegDefault = 0.3f;

        /// Leaf materials by name alone. Season variants swap the atlas (e.g. pine01_Atlas_autumn_late is not in the table), so
        /// the value is the table entry with the most renderers for that material name.
        internal static float NameOpacity(string material) => _byName.TryGetValue(material ?? "", out float o) ? o : -1f;
        private static readonly Dictionary<string, float> _byName = new Dictionary<string, float>
        {
            { "Fronds_0", 0.394f }, { "Fronds_1", 0.427f }, { "Fronds_2", 0.635f }, { "Fronds_Snow", 0.602f },
            { "Leaves_0_leaf", 0.117f }, { "Leaves_0_front", 0.087f }, { "Leaves_1", 0.155f }, { "Leaves_lod", 0.087f },
            { "FacingLeaves_2", 0.181f }, { "FacingLeaves_3", 0.115f }, { "plant_wolf01", 0.228f }, { "plant_wolf02", 0.228f },
            { "brush_dry", 0.102f }, { "brush_dry_lod", 0.05f }, { "grass_dry1", 0.064f },
        };

        internal static uint ToByte(float o) => (uint)Mathf.Clamp(Mathf.RoundToInt(o * 255f), 1, 254);

        private static void ResolveAll()
        {
            _resolved = true;
            int source = RtFoliageConfig.OpacitySource != null ? RtFoliageConfig.OpacitySource.Value : 0;
            int nCov = 0, nTab = 0, nMean = 0, nDef = 0, nVeg = 0;
            foreach (Entry e in _entries)
            {
                e.Mean = RuleMean(e.Rule, CellMean(_cellAlpha, e.Cell), CellMean(_cellRed, e.MaskCell), e.Cutoff, e.ColorA);
                e.Opacity = Resolve(e, source);
                e.Byte = ToByte(e.Opacity);
                if (e.Rule != RtMatFacts.CutMainAlpha)
                {
                    // what the pre-1.3 rule (_MainTex.a vs _Cutoff) gives the same material, for the census line
                    var l = new Entry { Name = e.Name, Tex = e.Tex, Veg = e.Veg, Facing = e.Facing, Table = e.Table, Coverage = e.LCoverage,
                                        CoverageFlip = e.LCoverageFlip, Mean = CellMean(_cellAlpha, e.LCell), Uses = null };
                    e.LMean = l.Mean;
                    e.LOpacity = Resolve(l, source);
                }
                if (e.Source == "coverage") nCov++; else if (e.Source.StartsWith("table")) nTab++; else if (e.Source == "mean alpha") nMean++; else nDef++;
                if (e.Veg) nVeg++;
            }
            try
            {
                RtModule.Log("[foliage] opacity: " + _entries.Count + " alpha-tested materials (" + nVeg + " vegetation): " + nCov + " from coverage, "
                             + nTab + " from the built-in table, " + nMean + " from mean alpha, " + nDef + " decal 0 / defaults (source setting " + source + "); "
                             + MeasureNote + ", " + MeasureMs.ToString("F0") + " ms");
                var top = new List<Entry>(_entries);
                top.Sort((a, b) => b.Renderers.CompareTo(a.Renderers));
                var sb = new StringBuilder();
                for (int i = 0; i < top.Count; i++)
                {
                    Entry e = top[i];
                    if (i >= 16 && !e.Veg && e.Rule == RtMatFacts.CutMainAlpha) continue;   // every vegetation and family-rule material gets its line
                    sb.Length = 0;
                    sb.Append("[foliage]   ").Append(e.Name).Append('|').Append(e.Tex).Append(": ").Append(e.Opacity.ToString("F3")).Append(" (").Append(e.Source)
                      .Append("; coverage ").Append(e.Coverage >= 0 ? e.Coverage.ToString("F3") : "-").Append(" / other V ").Append(e.CoverageFlip >= 0 ? e.CoverageFlip.ToString("F3") : "-")
                      .Append(" over ").Append(e.CovTris).Append(" tris, table ").Append(e.Table >= 0 ? e.Table.ToString("F3") : "-")
                      .Append(", mean alpha ").Append(e.Mean >= 0 ? e.Mean.ToString("F3") : "-").Append(", cutoff ").Append(e.Cutoff.ToString("F2"))
                      .Append(e.Facing ? ", facing" : "").Append(", ").Append(e.Renderers).Append(" renderers, ").Append(e.Shader);
                    if (e.Rule != RtMatFacts.CutMainAlpha)
                        sb.Append("; game cut-out ").Append(RtMatFacts.CutLabel(e.Rule)).Append(" on ").Append(e.CutTex.Length > 0 ? e.CutTex : "(default)")
                          .Append(e.Rule == RtMatFacts.CutClothMask ? ", mask " + (e.MaskCell >= 0 ? "set" : "default") + ", colour a " + e.ColorA.ToString("F2") : "")
                          .Append("; before (_MainTex.a vs _Cutoff ").Append(e.LegacyCutoff.ToString("F2")).Append(") ").Append(e.LOpacity >= 0 ? e.LOpacity.ToString("F3") : "-")
                          .Append(", coverage ").Append(e.LCoverage >= 0 ? e.LCoverage.ToString("F3") : "-");
                    sb.Append(')');
                    RtModule.Log(sb.ToString());
                }
            }
            catch (Exception) { }
        }

        /// For RtAlbedo's census line: the alpha-tested materials of one family rule, their renderers and their opacity under the
        /// pre-1.3 rule (before) and the game's rule (after). Resolves first when nothing asked for an opacity yet.
        internal static string CutCensus(int rule)
        {
            if (_entries.Count > 0 && !_resolved) ResolveAll();
            int n = 0, rend = 0, nb = 0; double sb = 0, sa = 0; float mn = 1f, mx = 0f;
            foreach (Entry e in _entries)
            {
                if (e.Rule != rule) continue;
                n++; rend += e.Renderers; sa += e.Opacity; mn = Math.Min(mn, e.Opacity); mx = Math.Max(mx, e.Opacity);
                if (e.LOpacity >= 0f) { nb++; sb += e.LOpacity; }
            }
            if (n == 0) return "0 alpha-tested";
            return n + " alpha-tested (" + rend + " renderers), opacity before " + (nb > 0 ? (sb / nb).ToString("F3") : "-") + " -> after " + (sa / n).ToString("F3")
                   + " (after min " + mn.ToString("F3") + ", max " + mx.ToString("F3") + ")";
        }

        // ------------------------------------------------------------------ opacity table (measured offline over the game's maps)

        internal static float TableOpacity(string material, string texture)
        {
            return _table.TryGetValue(material + "|" + texture, out float o) ? o : -1f;
        }

        // Used-area coverage at the material's _Cutoff; for camera-facing leaves and grass cards (where the UV method does not
        // apply) the whole-texture mean alpha. Each comment gives the shader, cutoff and renderer count of the entry.
        private static readonly Dictionary<string, float> _table = new Dictionary<string, float>
        {
            { "City_Moss_Decal_01|Moss_Decal_01_d", 0.652f },   // p0/Cutout/Bumped Diffuse, cutoff 0.94, 2 renderers
            { "City_plaster_damaged_edge_decal|plaster_damaged_edge_d", 0.886f },   // Standard, cutoff 0.40, 2 renderers
            { "FacingLeaves_2|ash01_Atlas", 0.181f },   // Nature/SpeedTreeEFT, cutoff 0.70, 2246 renderers, whole-texture mean (UV method n/a)
            { "FacingLeaves_3|ash_bush01_Atlas", 0.115f },   // Nature/SpeedTreeEFT, cutoff 0.70, 2136 renderers, whole-texture mean (UV method n/a)
            { "Factory_floor_metal_grate_rust_01|Floor_metal_grate_rust_01_DA", 0.646f },   // p0/Cutout/Bumped Diffuse, cutoff 0.80, 4 renderers
            { "Fronds_0|fern01_Atlas", 0.394f },   // Nature/SpeedTreeEFT, cutoff 0.33, 1595 renderers
            { "Fronds_1|ash01_Atlas", 0.550f },   // Nature/SpeedTreeEFT, cutoff 0.33, 1123 renderers
            { "Fronds_1|pine_Atlas_new", 0.427f },   // Nature/SpeedTreeEFT, cutoff 0.33, 41291 renderers
            { "Fronds_2|ash_bush01_Atlas", 0.550f },   // Nature/SpeedTreeEFT, cutoff 0.33, 1068 renderers
            { "Fronds_2|pine_Atlas_new", 0.635f },   // Nature/SpeedTreeEFT, cutoff 0.33, 41336 renderers
            { "Fronds_2|stump05_Atlas", 0.950f },   // Nature/SpeedTreeEFT, cutoff 0.33, 1016 renderers, opaque texture
            { "Fronds_Snow|pine_Atlas_SNOW", 0.602f },   // Nature/SpeedTreeEFT, cutoff 0.33, 12 renderers
            { "Leaves_0_front|tree01_Atlas", 0.087f },   // Nature/SpeedTreeEFT, cutoff 0.33, 751 renderers
            { "Leaves_0_leaf|tree01_Atlas", 0.117f },   // Nature/SpeedTreeEFT, cutoff 0.33, 31053 renderers
            { "Leaves_1|birch01", 0.084f },   // Nature/SpeedTreeEFT, cutoff 0.33, 2152 renderers
            { "Leaves_1|grass01_Atlas", 0.050f },   // Nature/SpeedTreeEFT, cutoff 0.69, 43 renderers, whole-texture mean (UV method n/a)
            { "Leaves_1|tree01_Atlas", 0.155f },   // Nature/SpeedTreeEFT, cutoff 0.33, 31052 renderers
            { "Leaves_2|grass_last_d", 0.054f },   // Nature/SpeedTreeEFT, cutoff 0.46, 233 renderers, whole-texture mean (UV method n/a)
            { "Leaves_3|grass03_Atlas", 0.050f },   // Nature/SpeedTreeEFT, cutoff 0.45, 30 renderers, whole-texture mean (UV method n/a)
            { "Leaves_lod|grass_last_d", 0.054f },   // Legacy Shaders/Transparent/Cutout/Bumped Diffuse 2 side, cutoff 0.40, 233 renderers, whole-texture mean (UV method n/a)
            { "Leaves_lod|tree01_Atlas", 0.087f },   // Nature/SpeedTreeEFT, cutoff 0.33, 751 renderers
            { "brush_dry|brush_dry02_Atlas", 0.102f },   // Nature/SpeedTreeEFT, cutoff 0.33, 936 renderers
            { "brush_dry_lod|brush_dry02_Atlas", 0.050f },   // Nature/SpeedTreeEFT, cutoff 0.33, 936 renderers
            { "camomile01|camomile01_Atlas", 0.374f },   // Nature/SpeedTreeEFT, cutoff 0.29, 248 renderers
            { "camomile01_lod|camomile01_Atlas", 0.374f },   // Nature/SpeedTreeEFT, cutoff 0.29, 248 renderers
            { "chamaenerion|chamaenerion01_Atlas", 0.280f },   // Nature/SpeedTreeEFT, cutoff 0.30, 261 renderers
            { "chamaenerion_lod|chamaenerion01_Atlas", 0.054f },   // Legacy Shaders/Transparent/Cutout/Bumped Diffuse 2 side, cutoff 0.30, 261 renderers
            { "grass_dry1|grass_dry1_Atlas", 0.064f },   // Nature/SpeedTreeEFT, cutoff 0.33, 1222 renderers, whole-texture mean (UV method n/a)
            { "metal_construction_dif|metal_construction_dif", 0.205f },   // Legacy Shaders/Transparent/Cutout/Bumped Diffuse 2 side, cutoff 0.14, 19 renderers
            { "metal_construction_dif Blue|metal_construction_dif", 0.175f },   // Legacy Shaders/Transparent/Cutout/Bumped Diffuse 2 side, cutoff 0.14, 4 renderers
            { "metal_grate_rust2|metal_grate_rust2", 0.922f },   // p0/Cutout/Bumped Diffuse, cutoff 0.50, 4 renderers
            { "oduvanchik|oduvanchik01_Atlas", 0.582f },   // Nature/SpeedTreeEFT, cutoff 0.33, 235 renderers
            { "oduvanchik_lod|oduvanchik01_Atlas", 0.582f },   // Legacy Shaders/Transparent/Cutout/Bumped Diffuse 2 side, cutoff 0.33, 235 renderers
            { "olive_tree_Billboard_LOD3|olive_tree_Billboard_Color", 0.352f },   // Nature/SpeedTree8, cutoff 0.33, 2 renderers
            { "olive_tree_LOD0|olive_tree_Color", 0.266f },   // Nature/SpeedTree8, cutoff 0.33, 249 renderers
            { "olive_tree_LOD1|olive_tree_Color", 0.251f },   // Nature/SpeedTree8, cutoff 0.33, 249 renderers
            { "olive_tree_LOD2|olive_tree_Color", 0.542f },   // Nature/SpeedTree8, cutoff 0.33, 1 renderers
            { "perila_alfa|perila_alfa", 0.050f },   // Legacy Shaders/Transparent/Cutout/Bumped Diffuse 2 side, cutoff 0.26, 2 renderers
            { "plant_wolf01|plant_wolf01_Atlas", 0.228f },   // Nature/SpeedTreeEFT, cutoff 0.33, 5727 renderers
            { "privet_hedge_2_Billboard_LOD3|privet_hedge_2_Billboard_Color", 0.465f },   // Nature/SpeedTree8, cutoff 0.33, 78 renderers
            { "privet_hedge_2_LOD0|privet_hedge_2_Color", 0.459f },   // Nature/SpeedTree8, cutoff 0.33, 78 renderers
            { "privet_hedge_2_LOD1|privet_hedge_2_Color", 0.458f },   // Nature/SpeedTree8, cutoff 0.33, 78 renderers
            { "privet_hedge_Billboard_LOD3|privet_hedge_Billboard_Color", 0.564f },   // Nature/SpeedTree8, cutoff 0.33, 621 renderers
            { "privet_hedge_LOD0|privet_hedge_Color", 0.460f },   // Nature/SpeedTree8, cutoff 0.33, 621 renderers
            { "privet_hedge_LOD1|privet_hedge_Color", 0.453f },   // Nature/SpeedTree8, cutoff 0.33, 621 renderers
            { "reed_fin01|reed_fin01_Atlas", 0.141f },   // Nature/SpeedTreeEFT, cutoff 0.52, 5 renderers, whole-texture mean (UV method n/a)
            { "salvia|salvia01_Atlas", 0.319f },   // Nature/SpeedTreeEFT, cutoff 0.27, 157 renderers
            { "salvia_lod|salvia01_Atlas", 0.793f },   // Legacy Shaders/Transparent/Cutout/Bumped Diffuse 2 side, cutoff 0.27, 157 renderers
        };
    }
}
