// The per-material mean albedo table. No atlas, no UVs: a ray hit's colour is its submesh material's mean albedo.
//   1. Every distinct colour texture (_MainTex, _MainTex0..2, _TintMask, terrain layer diffuse) gets one table cell.
//   2. One CommandBuffer: per texture, Blit(tex -> 1x1 RGBAHalf render texture). The fullscreen sample's derivatives span the
//      whole texture, so the GPU picks the 1x1 mip = the box-filtered mean (in a linear project sRGB textures come back
//      linear; in a gamma project such as EFT they are the stored values, linearised in Finish). Then CopyTexture copies the
//      1x1 into cell i of an N x 1 (rows of 4096) RGBAHalf table. (CopyTexture of a compressed lowest mip would give a 4x4 BC
//      block, not a mean.)
//   3. One AsyncGPUReadback of the table (about 10 KB) with a completion callback that copies the data at once: a request's
//      result lives only for the frame it completes in and is disposed the frame after, and disposed requests report
//      hasError, so polling it many frames later would always fail.
//   4. On the CPU: x tint (linear), black tints ignored (RtSceneFilter.TintIsIgnored), painted = mean of 3 layers,
//      TINTMASK = lerp(tex x col, _BaseTintColor, mean mask). Untextured = the tint itself. Terrain tiles = their layers' means
//      weighted by the alphamap. Fallback when the readback fails: ReadPixels once (behind the loading screen), else 0.5 grey.
//   5. Glowing surfaces (RtGlow): each slot knows its emissive material (RtGlow's registry index, -1 = none). Emission maps get
//      an 8x8 cell each in a table of their own (same CommandBuffer, a second readback): the 8x8 mip of the map, from which
//      RtGlow.CellStats takes the mean colour and the lit fraction (texels above 0.25 x the brightest). No emission map, or the
//      readback failed: mean white, lit fraction 1.
//   6. The colour texture is the one the game's G-buffer pass reads for the shader's family (RtMatFacts below): _MainTex, except
//      SMap Transparent Cutoff, whose albedo is _SpecMap.rgb x _Color. The first Desc of a scene read logs one "[materials]" line:
//      per family the kept materials and, where our source changed, the opacity / albedo before and after.
//   7. 1.4 (RtSpec.cs): per slot the game's diffuse factor fd (linear; RtSpec.DiffuseFactorOf: p0 _DefVals, SpeedTree 0.7791,
//      MicroSplat terrain 0.779, all applied in gamma, so linear = fd^2.2), blended into Desc by "Game diffuse factor at hits"
//      (0 = off: rows unchanged); the inputs of the spec table (RtSpec.SpecRow: the mean of the smoothness map's r and of the F0
//      mask's alpha, from the same 1x1 table, as stored) and of the glass coverage (RtGlass.MaterialOpacity: the mean _MainTex.a).
//      The stored (not linearised) 1x1 means are kept in _raw for these.
//   8. 1.5: "Bounce albedo from linear texture means" (on by default, gamma project only). In a gamma
//      project the 1x1 mip is the mean of GAMMA values, and linearising a mean gives less than the mean of the linearised texels
//      (Jensen: mean(x)^2.2 <= mean(x^2.2)), so textured bounce came out too dark. With the setting on, step 2 blits each texture
//      into a LinK x LinK target instead (the GPU picks the LinK x LinK mip: box-filtered gamma texels), the table holds one
//      LinK x LinK cell per texture, and the CPU linearises every texel before averaging (half-float lookup tables, sliced over
//      frames: at most LinSliceMs per Poll). The stored mean (_raw: spec, glass, foliage inputs) is the plain mean of the same
//      texels, as the 1x1 mip gave it. Measured offline on 153 game textures (sharedassets5 + 25): the 1x1 way gives
//      0.824 of the true linear mean (median 0.895), 32x32 gives 0.913 (median 0.958), never above the truth (Jensen), so bounce
//      light can only move toward the physical value. Off = the 1x1 path exactly as before. Applies from the next scene read.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtAlbedo
    {
        private const int Row = 4096;
        private static readonly Color Grey = new Color(0.5f, 0.5f, 0.5f, 1f);

        private sealed class Slot
        {
            internal int Kind;                    // 0 tint only, 1 _MainTex, 2 painted 3 layers, 4 weighted mix (terrain)
            internal int[] Tex;                   // texture cells (-1 = none)
            internal Color[] Tint;                // linear tints, one per Tex (white when ignored)
            internal float[] Weight;              // kind 4
            internal int Mask = -1;               // TINTMASK: _TintMask cell
            internal Color MaskTint;              // TINTMASK: _BaseTintColor (linear)
            internal int Emis = -1;               // RtGlow registry index of an emissive material (-1 = none)
            internal int Row = -1;                // RtMatFacts row of the material's shader (-1 = common p0 roles)
            internal int Legacy = -1;             // _MainTex cell when the family's albedo texture is another one (census only)
            internal float Fd = 1f;               // 1.4: the game's diffuse factor, linear (1 = none known)
            internal RtSpec.Inputs Spec;          // 1.4: spec table inputs (null = no spec row)
            internal RtGlass.Coverage Glass;      // 1.4: the material's glass coverage inputs (null = not that shader)
        }

        private static readonly List<Slot> _slots = new List<Slot>();
        private static readonly Dictionary<int, int> _slotOfMaterial = new Dictionary<int, int>();
        private static readonly List<Texture> _textures = new List<Texture>();
        private static readonly Dictionary<int, int> _cellOfTexture = new Dictionary<int, int>();
        private static Color[] _means;            // per texture cell, after the readback
        private static Color[] _raw;              // 1.4: per texture cell, the stored 1x1 mean (rgba, not linearised)
        private static RenderTexture _one, _table;
        // Readback result: the callback keeps the data; _gen drops a callback for a table already released by Reset
        private static ushort[] _rb;
        private static bool _rbDone, _rbErr;
        private static int _gen;
        private static bool _issued, _done;
        internal static int BlackTints, Fallbacks;
        internal static int Textures => _textures.Count;
        internal static int Slots => _slots.Count;
        internal static string How = "";
        private static readonly int[] _rowKept = new int[RtMatFacts.Rows.Length];
        private static bool _censusDone;

        // ---- linear texture means (header step 8)
        internal const int LinK = 32;                          // texels per side of a texture's cell (32 x 32 = its 32 x 32 mip)
        internal const int LinCellsPerRow = 16384 / LinK;      // 512 cells per table row (16384 = the largest texture side)
        private const double LinSliceMs = 2.0;                 // CPU work per Poll for the per-texel linearising
        internal static ConfigEntry<bool> LinearMeans;
        private static bool _lin;                              // this read uses the LinK x LinK path (fixed at Issue)
        private static int _linAt;                             // next cell to process
        private static Color[] _linRaw, _linMean;              // per cell: stored mean (rgba) and linear mean (rgb)
        private static float[] _lutLin, _lutHalf;              // half-float bits -> linearised clamped value / plain value (built once)
        /// The last read's linear-means census (log line in Finish): cells, mean linear luminance of the new and of the 1x1 way.
        internal static string LinInfo = "";

        /// <summary>Section "RT: 10. Camera and light" (from RtConfig.Bind).</summary>
        internal static void Bind(ConfigFile c)
        {
            LinearMeans = c.Bind(WeatherLook.Section, "Bounce albedo from linear texture means", true, new ConfigDescription(
                "On: the colour that ray-traced bounce light takes from a textured surface is the true average of the texture (each texel " +
                "converted to linear light before averaging). Off: the average of the stored texture values, converted after (about 10 % " +
                "darker on typical textures). Applies from the next map load. No cost in the raid.", null,
                new Redstone.ConfigurationManagerAttributes { Order = 80 }));
        }

        internal static void Reset()
        {
            Array.Clear(_rowKept, 0, _rowKept.Length); _censusDone = false;
            ReleaseTargets();
            _slots.Clear(); _slotOfMaterial.Clear(); _textures.Clear(); _cellOfTexture.Clear();
            _means = null; _raw = null; _issued = _done = false; _rb = null; _rbDone = _rbErr = false; _gen++; BlackTints = Fallbacks = 0; How = "";
            _lin = false; _linAt = 0; _linRaw = null; _linMean = null; LinInfo = ""; _meansLinear = false;
            ReleaseEmission(); _emTex.Clear(); _cellOfEm.Clear(); _emMean = null; _emLit = null; _emRb = null; _emRbDone = _emRbErr = _emDone = false; EmissionFallbacks = 0;
        }

        /// The albedo slot of a kept material (one per material, shared by every submesh and instance that uses it, so
        /// material variants - a red dumpster beside a blue one - get their own colour).
        internal static int MaterialSlot(Material m, int kind)
        {
            int id = m.GetInstanceID();
            if (_slotOfMaterial.TryGetValue(id, out int s)) return s;
            int row = RtMatFacts.RowOf(m.HasProperty);
            if (row >= 0) _rowKept[row]++;
            string albedo = RtMatFacts.AlbedoTex(row);
            // the caller's kind says "_MainTex present"; a family whose colour is another texture is textured when that one is set
            if (kind <= 1 && albedo != RtMatFacts.MainTex) kind = m.HasProperty(albedo) && m.GetTexture(albedo) != null ? 1 : 0;
            var slot = new Slot { Kind = kind, Emis = RtGlow.MaterialIndexOf(m), Row = row };
            // 1.4: the game's diffuse factor, spec table inputs and glass coverage inputs (RtSpec.cs / RtGlass.cs)
            slot.Fd = RtSpec.DiffuseFactorOf(m);
            slot.Spec = RtSpec.InputsOf(m, row, Cell);
            slot.Glass = RtGlass.CoverageOf(m, Cell);
            string[] many = RtMatFacts.AlbedoTexs(row);
            if (many != null && kind <= 1)   // 1.4: a family whose albedo is the mean of several maps (terrain LOD base: _Splat0..3)
            {
                slot.Kind = kind = 2;
                slot.Tex = new int[many.Length]; slot.Tint = new Color[many.Length];
                for (int i = 0; i < many.Length; i++) { slot.Tex[i] = Cell(m, many[i]); slot.Tint[i] = Color.white; }
            }
            else if (kind == 2)
            {
                slot.Tex = new[] { Cell(m, "_MainTex0"), Cell(m, "_MainTex1"), Cell(m, "_MainTex2") };
                slot.Tint = new[] { Tint(m, "_Color0", true), Tint(m, "_Color1", true), Tint(m, "_Color2", true) };
            }
            else if (kind == 1)
            {
                slot.Tex = new[] { Cell(m, albedo) };
                slot.Tint = new[] { Tint(m, "_Color", true) };
                if (albedo != RtMatFacts.MainTex) slot.Legacy = Cell(m, RtMatFacts.MainTex);
                // The game's TINTMASK keyword: lerp(_MainTex x _Color, _BaseTintColor, _TintMask.rgb)
                if (m.IsKeywordEnabled("TINTMASK") && m.HasProperty("_TintMask") && m.HasProperty("_BaseTintColor") && m.GetTexture("_TintMask") != null)
                {
                    slot.Mask = Cell(m, "_TintMask");
                    slot.MaskTint = m.GetColor("_BaseTintColor").linear;
                }
            }
            else
            {
                slot.Tex = new[] { -1 };
                slot.Tint = new[] { m.HasProperty("_Color") ? m.GetColor("_Color").linear : Grey };
            }
            s = _slots.Count;
            _slots.Add(slot);
            _slotOfMaterial[id] = s;
            return s;
        }

        /// RtGlow's registry index of the slot's emissive material, -1 = none.
        internal static int EmissiveOf(int slot) => slot >= 0 && slot < _slots.Count ? _slots[slot].Emis : -1;

        // ---- emission maps (glowing surfaces): one 8x8 cell per map
        internal const int EmN = 8, EmRow = 512;
        private static readonly List<Texture> _emTex = new List<Texture>();
        private static readonly Dictionary<int, int> _cellOfEm = new Dictionary<int, int>();
        private static Color[] _emMean;
        private static float[] _emLit;
        private static RenderTexture _em8, _emTable;
        private static ushort[] _emRb;
        private static bool _emRbDone, _emRbErr, _emDone;
        internal static int EmissionFallbacks;
        internal static int EmissionCells => _emTex.Count;

        /// The emission-map cell of a texture (Texture2D or a 2D RenderTexture), -1 for none / unsupported.
        internal static int EmissionCell(Texture t)
        {
            if (t == null || t.dimension != TextureDimension.Tex2D) return -1;
            int id = t.GetInstanceID();
            if (_cellOfEm.TryGetValue(id, out int c)) return c;
            c = _emTex.Count;
            _emTex.Add(t);
            _cellOfEm[id] = c;
            return c;
        }

        /// Mean colour (stored values) and lit fraction of an emission-map cell; false (white, 1) when unknown.
        internal static bool EmissionStats(int cell, out Color mean, out float lit)
        {
            mean = Color.white; lit = 1f;
            if (_emMean == null || cell < 0 || cell >= _emMean.Length) return false;
            mean = _emMean[cell]; lit = _emLit[cell];
            return true;
        }

        private static void IssueEmission()
        {
            int n = _emTex.Count;
            if (n == 0) { _emDone = true; return; }
            int w = Math.Min(n, EmRow) * EmN, h = ((n + EmRow - 1) / EmRow) * EmN;
            _em8 = new RenderTexture(EmN, EmN, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "SPT-Redstone RT emission 8x8", useMipMap = false };
            _emTable = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "SPT-Redstone RT emission table", useMipMap = false };
            _em8.Create();
            _emTable.Create();
            var cb = new CommandBuffer { name = "SPT-Redstone RT emission maps" };
            cb.SetRenderTarget(_emTable);
            cb.ClearRenderTarget(false, true, Color.white);   // a map that is gone reads white (whole surface lit)
            for (int i = 0; i < n; i++)
            {
                Texture t = _emTex[i];
                if (t == null) continue;
                cb.Blit(t, _em8);   // the 8x8 render target picks the map's 8x8 mip: box-filtered
                cb.CopyTexture(_em8, 0, 0, 0, 0, EmN, EmN, _emTable, 0, 0, (i % EmRow) * EmN, (i / EmRow) * EmN);
            }
            Graphics.ExecuteCommandBuffer(cb);
            cb.Release();
            if (!SystemInfo.supportsAsyncGPUReadback) { EmissionFallback(); return; }
            int gen = _gen;
            AsyncGPUReadback.Request(_emTable, 0, r =>
            {
                if (gen != _gen) return;
                _emRbErr = r.hasError;
                if (!_emRbErr) { try { _emRb = r.GetData<ushort>().ToArray(); } catch (Exception) { _emRbErr = true; } }
                _emRbDone = true;
            });
        }

        private static bool PollEmission()
        {
            if (_emDone) return true;
            if (!_emRbDone) return false;
            if (_emRbErr || _emRb == null) { EmissionFallback(); return true; }
            int n = _emTex.Count, w = Math.Min(n, EmRow) * EmN;
            _emMean = new Color[n]; _emLit = new float[n];
            var rgb = new float[3 * EmN * EmN];
            for (int i = 0; i < n; i++)
            {
                int x0 = (i % EmRow) * EmN, y0 = (i / EmRow) * EmN, k = 0;
                bool ok = true;
                for (int y = 0; y < EmN && ok; y++)
                    for (int x = 0; x < EmN; x++)
                    {
                        int o = ((y0 + y) * w + x0 + x) * 4;
                        if (o + 2 >= _emRb.Length) { ok = false; break; }
                        rgb[k++] = Mathf.HalfToFloat(_emRb[o]); rgb[k++] = Mathf.HalfToFloat(_emRb[o + 1]); rgb[k++] = Mathf.HalfToFloat(_emRb[o + 2]);
                    }
                if (!ok) { _emMean[i] = Color.white; _emLit[i] = 1f; EmissionFallbacks++; continue; }
                RtGlow.CellStats(rgb, EmN * EmN, out _emMean[i], out _emLit[i]);
                if (float.IsNaN(_emMean[i].r + _emMean[i].g + _emMean[i].b) || float.IsInfinity(_emMean[i].r + _emMean[i].g + _emMean[i].b)) { _emMean[i] = Color.white; _emLit[i] = 1f; EmissionFallbacks++; }
            }
            _emDone = true;
            ReleaseEmission();
            return true;
        }

        private static void EmissionFallback()
        {
            int n = _emTex.Count;
            _emMean = new Color[n]; _emLit = new float[n];
            for (int i = 0; i < n; i++) { _emMean[i] = Color.white; _emLit[i] = 1f; }
            EmissionFallbacks += n;
            _emDone = true;
            ReleaseEmission();
        }

        private static void ReleaseEmission()
        {
            if (_em8 != null) { _em8.Release(); UnityEngine.Object.Destroy(_em8); _em8 = null; }
            if (_emTable != null) { _emTable.Release(); UnityEngine.Object.Destroy(_emTable); _emTable = null; }
        }

        /// A slot mixing texture cells by weight (a terrain tile: its layers by the alphamap around it).
        internal static int MixSlot(int[] cells, float[] weights, float fd = 1f)
        {
            var slot = new Slot { Kind = 4, Tex = cells, Weight = weights, Tint = null, Fd = fd };   // fd: the game's diffuse factor (linear)
            _slots.Add(slot);
            return _slots.Count - 1;
        }

        /// The table cell of a texture (Texture2D, or a 2D RenderTexture), -1 for none / unsupported.
        internal static int Cell(Texture t)
        {
            if (t == null) return -1;
            if (t.dimension != TextureDimension.Tex2D) return -1;
            int id = t.GetInstanceID();
            if (_cellOfTexture.TryGetValue(id, out int c)) return c;
            c = _textures.Count;
            _textures.Add(t);
            _cellOfTexture[id] = c;
            return c;
        }

        internal static int Cell(Material m, string prop) => m.HasProperty(prop) ? Cell(m.GetTexture(prop)) : -1;

        private static Color Tint(Material m, string prop, bool textured)
        {
            if (!m.HasProperty(prop)) return Color.white;
            Color c = m.GetColor(prop);
            if (RtSceneFilter.TintIsIgnored(c.r, c.g, c.b, textured)) { BlackTints++; return Color.white; }
            return c.linear;
        }

        /// Step 2-3: one CommandBuffer and one readback request (main thread, behind the loading screen).
        internal static void Issue()
        {
            IssueEmission();   // glowing surfaces' emission maps (nothing when RtGlow found none)
            _issued = true;
            int n = _textures.Count;
            if (n == 0) { _done = true; How = "no textures"; return; }
            // A LinK x LinK cell per texture in a gamma project with the setting on (header step 8)
            _lin = RtConfig.GammaFrame && RtFrame.B(LinearMeans, true);
            int k = _lin ? LinK : 1, perRow = _lin ? LinCellsPerRow : Row;
            int w = Math.Min(n, perRow) * k, h = ((n + perRow - 1) / perRow) * k;
            _one = new RenderTexture(k, k, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = _lin ? "SPT-Redstone RT albedo 32x32" : "SPT-Redstone RT albedo 1x1", useMipMap = false };
            _table = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "SPT-Redstone RT albedo table", useMipMap = false };
            _one.Create();
            _table.Create();
            var cb = new CommandBuffer { name = "SPT-Redstone RT albedo" };
            cb.SetRenderTarget(_table);
            cb.ClearRenderTarget(false, true, Grey);   // a cell whose texture is gone reads grey
            for (int i = 0; i < n; i++)
            {
                Texture t = _textures[i];
                if (t == null) continue;   // destroyed since: its cell keeps the grey clear colour
                cb.Blit(t, _one);          // k x k target: the GPU samples the texture's k x k mip (k = 1: its mean)
                cb.CopyTexture(_one, 0, 0, 0, 0, k, k, _table, 0, 0, (i % perRow) * k, (i / perRow) * k);
            }
            Graphics.ExecuteCommandBuffer(cb);
            cb.Release();
            if (SystemInfo.supportsAsyncGPUReadback)
            {
                // the callback runs on the main thread when Unity updates the requests (each frame)
                int gen = _gen;
                AsyncGPUReadback.Request(_table, 0, r =>
                {
                    if (gen != _gen) return;
                    _rbErr = r.hasError;
                    if (!_rbErr) { try { _rb = r.GetData<ushort>().ToArray(); } catch (Exception) { _rbErr = true; } }
                    _rbDone = true;
                });
                How = _lin ? "async readback, linear 32x32 means" : "async readback";
            }
            else
            {
                ReadSync();
                How = "ReadPixels (no async readback)";
            }
        }

        /// Polled from Tick. True when the means are known (or given up on).
        internal static bool Poll()
        {
            bool em = PollEmission();
            return PollAlbedo() && em;
        }

        private static bool PollAlbedo()
        {
            if (_done) return true;
            if (!_issued || !_rbDone) return false;
            if (_rbErr || _rb == null)
            {
                ReadSync();
                How = "ReadPixels (readback error)";
                return true;
            }
            ushort[] data = _rb;
            int n = _textures.Count;
            if (_lin) return PollLinear(data, n);   // sliced over frames
            var raw = new Color[n];
            for (int i = 0; i < n; i++)
            {
                int o = i * 4;   // row-major, w = min(n, Row): cell i at (i % Row, i / Row) = linear index i
                if (o + 3 >= data.Length) { raw[i] = new Color(float.NaN, 0f, 0f, 0f); continue; }   // -> grey fallback in Store
                raw[i] = new Color(Mathf.HalfToFloat(data[o]), Mathf.HalfToFloat(data[o + 1]), Mathf.HalfToFloat(data[o + 2]), Mathf.HalfToFloat(data[o + 3]));
            }
            // verbose: read the same table through ReadPixels too and log both means (they must match)
            if (RtConfig.Verbose != null && RtConfig.Verbose.Value)
            {
                string cmp = ReadPixelsCells(out Color[] rp, out _) ? TableMean(rp) : "failed";
                RtModule.Log("[scene] albedo table (stored values, before linearising), " + n + " cells: async readback mean " + TableMean(raw)
                             + ", ReadPixels mean " + cmp + ", largest cell difference " + (rp != null ? MaxDiff(raw, rp).ToString("F4") : "-"));
            }
            Store(raw);
            Finish();
            return true;
        }

        // One store for both paths, so the readback and the ReadPixels fallback give the same numbers. The colour keeps a = 1;
        // the whole-texture mean alpha goes to RtFoliage as a fallback opacity only (the coverage measured from the leaf UVs is
        // the primary source).
        private static void Store(Color[] raw)
        {
            int n = _textures.Count;
            _means = new Color[n];
            _raw = new Color[n];
            for (int i = 0; i < n; i++)
            {
                Color c = i < raw.Length ? raw[i] : new Color(float.NaN, 0f, 0f, 0f);
                _raw[i] = c;
                _means[i] = new Color(c.r, c.g, c.b, 1f);   // NaN -> grey fallback in Finish
                RtFoliage.NoteCell(i, n, c);
            }
        }

        // ---- the LinK x LinK path (header step 8)
        private static bool _meansLinear;   // _means already hold linear values (Finish does not linearise again)
        private static double _linMs;
        private static int _linFrames;

        // Sliced per-texel linearising of the readback (at most LinSliceMs per call); true when the means are stored.
        private static bool PollLinear(ushort[] data, int n)
        {
            if (_linRaw == null) { _linRaw = new Color[n]; _linMean = new Color[n]; _linAt = 0; _linMs = 0; _linFrames = 0; BuildLuts(); }
            int w = Math.Min(n, LinCellsPerRow) * LinK;
            var sw = Stopwatch.StartNew();
            _linFrames++;
            while (_linAt < n)
            {
                int i = _linAt++;
                if (!CellMeans(data, w, (i % LinCellsPerRow) * LinK, (i / LinCellsPerRow) * LinK, LinK, _lutHalf, _lutLin, out _linRaw[i], out _linMean[i]))
                    _linRaw[i] = _linMean[i] = new Color(float.NaN, 0f, 0f, 0f);   // -> grey fallback in Finish
                if ((i & 31) == 31 && sw.Elapsed.TotalMilliseconds > LinSliceMs) break;
            }
            _linMs += sw.Elapsed.TotalMilliseconds;
            if (_linAt < n) return false;
            if (RtConfig.Verbose != null && RtConfig.Verbose.Value)
            {
                string cmp = ReadPixelsCells(out Color[] rp, out _) ? TableMean(rp) : "failed";
                RtModule.Log("[scene] albedo table (stored values, " + LinK + "x" + LinK + " texels per cell), " + n + " cells: async readback mean " + TableMean(_linRaw)
                             + ", ReadPixels mean " + cmp + ", largest cell difference " + (rp != null ? MaxDiff(_linRaw, rp).ToString("F4") : "-"));
            }
            StoreLinear(_linRaw, _linMean);
            _linRaw = _linMean = null;
            Finish();
            return true;
        }

        private static void StoreLinear(Color[] raw, Color[] lin)
        {
            Store(raw);
            for (int i = 0; i < _means.Length; i++)
            {
                Color c = i < lin.Length ? lin[i] : new Color(float.NaN, 0f, 0f, 0f);
                _means[i] = new Color(c.r, c.g, c.b, 1f);   // NaN -> grey fallback in Finish
            }
            _meansLinear = true;
        }

        /// <summary>Pure (offline test): the means of one k x k cell at (x0, y0) of a row-major RGBA half-float table of width w
        /// texels: raw = mean of the stored values (rgba), lin = mean of the linearised, clamped rgb texels (a = 1). halfF / linF:
        /// lookup tables over the 65536 half-float bit patterns (BuildLuts). False when the cell is outside the data or holds a
        /// NaN / infinity.</summary>
        internal static bool CellMeans(ushort[] data, int w, int x0, int y0, int k, float[] halfF, float[] linF, out Color raw, out Color lin)
        {
            raw = lin = default(Color);
            if (data == null || halfF == null || linF == null || k <= 0 || x0 < 0 || y0 < 0 || x0 + k > w) return false;
            double r = 0, g = 0, b = 0, a = 0, lr = 0, lg = 0, lb = 0;
            for (int y = 0; y < k; y++)
            {
                int o = ((y0 + y) * w + x0) * 4;
                if (o + k * 4 > data.Length) return false;
                for (int x = 0; x < k; x++, o += 4)
                {
                    ushort hr = data[o], hg = data[o + 1], hb = data[o + 2];
                    r += halfF[hr]; g += halfF[hg]; b += halfF[hb]; a += halfF[data[o + 3]];
                    lr += linF[hr]; lg += linF[hg]; lb += linF[hb];
                }
            }
            double inv = 1.0 / (k * k);
            raw = new Color((float)(r * inv), (float)(g * inv), (float)(b * inv), (float)(a * inv));
            lin = new Color((float)(lr * inv), (float)(lg * inv), (float)(lb * inv), 1f);
            return Finite(raw) && Finite(lin);
        }

        private static bool Finite(Color c) => !(float.IsNaN(c.r) || float.IsNaN(c.g) || float.IsNaN(c.b) || float.IsNaN(c.a) || float.IsInfinity(c.r + c.g + c.b + c.a));

        /// <summary>Pure: IEEE 754 half-float bits -> float (subnormals, infinities and NaN included).</summary>
        internal static float HalfBitsToFloat(int h)
        {
            int sign = (h >> 15) & 1, exp = (h >> 10) & 0x1F, man = h & 0x3FF;
            float v;
            if (exp == 0) v = man * (1f / 16777216f);                                   // subnormal: man x 2^-24
            else if (exp == 31) v = man == 0 ? float.PositiveInfinity : float.NaN;
            else v = (float)((1.0 + man / 1024.0) * Math.Pow(2.0, exp - 15));
            return sign == 1 ? -v : v;
        }

        /// <summary>Pure: the exact sRGB decode Unity's Color.linear uses (Mathf.GammaToLinearSpace) on a value in 0..1.</summary>
        internal static float SrgbToLinear(float c) => c <= 0.04045f ? c / 12.92f : (float)Math.Pow((c + 0.055) / 1.055, 2.4);

        /// <summary>Pure: the two lookup tables over the 65536 half-float bit patterns: plain value, and linearised clamped value (NaN
        /// for NaN / infinity, so a bad texel spoils its cell as on the 1x1 path).</summary>
        internal static void MakeLuts(out float[] halfF, out float[] linF)
        {
            halfF = new float[65536]; linF = new float[65536];
            for (int b = 0; b < 65536; b++)
            {
                float f = HalfBitsToFloat(b);
                halfF[b] = f;
                linF[b] = float.IsNaN(f) || float.IsInfinity(f) ? float.NaN : SrgbToLinear(Mathf.Clamp01(f));
            }
        }

        private static void BuildLuts() { if (_lutLin == null) MakeLuts(out _lutHalf, out _lutLin); }   // once per session (512 KB)

        /// The table's stored values through ReadPixels (a synchronous GPU wait), alpha kept, one mean per cell; on the linear path
        /// also the cells' linear means (lin; null on the 1x1 path). False on failure.
        private static bool ReadPixelsCells(out Color[] raw, out Color[] lin)
        {
            int n = _textures.Count;
            raw = null; lin = null;
            if (_table == null || !_table.IsCreated()) return false;
            Texture2D tex = null;
            RenderTexture prev = RenderTexture.active;
            try
            {
                tex = new Texture2D(_table.width, _table.height, TextureFormat.RGBAHalf, false, true);
                RenderTexture.active = _table;
                tex.ReadPixels(new Rect(0, 0, _table.width, _table.height), 0, 0, false);
                Color[] px = tex.GetPixels();   // row-major from the bottom row: index = y * width + x = cell index
                raw = new Color[n];
                if (!_lin)
                {
                    for (int i = 0; i < n; i++)
                    {
                        int at = (i / Row) * _table.width + (i % Row);
                        raw[i] = at < px.Length ? px[at] : new Color(float.NaN, 0f, 0f, 0f);
                    }
                    return true;
                }
                lin = new Color[n];   // k x k texels per cell
                int k = LinK, w = _table.width;
                for (int i = 0; i < n; i++)
                {
                    int x0 = (i % LinCellsPerRow) * k, y0 = (i / LinCellsPerRow) * k;
                    double r = 0, g = 0, b = 0, a = 0, lr = 0, lg = 0, lb = 0; bool ok = true;
                    for (int y = 0; y < k && ok; y++)
                        for (int x = 0; x < k; x++)
                        {
                            int at = (y0 + y) * w + x0 + x;
                            if (at >= px.Length) { ok = false; break; }
                            Color c = px[at];
                            r += c.r; g += c.g; b += c.b; a += c.a;
                            lr += SrgbToLinear(Mathf.Clamp01(c.r)); lg += SrgbToLinear(Mathf.Clamp01(c.g)); lb += SrgbToLinear(Mathf.Clamp01(c.b));
                        }
                    double inv = 1.0 / (k * k);
                    raw[i] = ok ? new Color((float)(r * inv), (float)(g * inv), (float)(b * inv), (float)(a * inv)) : new Color(float.NaN, 0f, 0f, 0f);
                    lin[i] = ok ? new Color((float)(lr * inv), (float)(lg * inv), (float)(lb * inv), 1f) : new Color(float.NaN, 0f, 0f, 0f);
                }
                return true;
            }
            catch (Exception) { raw = null; lin = null; return false; }
            finally
            {
                RenderTexture.active = prev;
                if (tex != null) UnityEngine.Object.Destroy(tex);
            }
        }

        private static string TableMean(Color[] a)
        {
            double r = 0, g = 0, b = 0, al = 0; int k = 0;
            foreach (Color c in a) { if (float.IsNaN(c.r)) continue; r += c.r; g += c.g; b += c.b; al += c.a; k++; }
            if (k == 0) return "(none)";
            return "(" + (r / k).ToString("F4") + " " + (g / k).ToString("F4") + " " + (b / k).ToString("F4") + ", a " + (al / k).ToString("F4") + ")";
        }

        private static float MaxDiff(Color[] a, Color[] b)
        {
            float m = 0f;
            for (int i = 0; i < a.Length && i < b.Length; i++)
            {
                if (float.IsNaN(a[i].r) || float.IsNaN(b[i].r)) continue;
                m = Math.Max(m, Math.Max(Math.Max(Math.Abs(a[i].r - b[i].r), Math.Abs(a[i].g - b[i].g)), Math.Max(Math.Abs(a[i].b - b[i].b), Math.Abs(a[i].a - b[i].a))));
            }
            return m;
        }

        /// The readback did not come back in time: every texture reads grey (logged as fallbacks).
        internal static void Abandon()
        {
            if (!_emDone) EmissionFallback();
            if (_done) return;
            int n = _textures.Count;
            _means = new Color[n];
            for (int i = 0; i < n; i++) _means[i] = Grey;
            Fallbacks += n;
            How = "readback timed out";
            Finish();
        }

        private static void ReadSync()
        {
            int n = _textures.Count;
            if (ReadPixelsCells(out Color[] raw, out Color[] lin))
            {
                if (RtConfig.Verbose != null && RtConfig.Verbose.Value)
                    RtModule.Log("[scene] albedo table (stored values, before linearising), " + n + " cells: ReadPixels mean " + TableMean(raw));
                if (lin != null) StoreLinear(raw, lin);
                else Store(raw);
            }
            else
            {
                _means = new Color[n];
                for (int i = 0; i < n; i++) _means[i] = Grey;
                Fallbacks += n;
            }
            Finish();
        }

        private static void Finish()
        {
            _done = true;
            // A gamma-space project (EFT) samples textures without sRGB decoding, so the 1x1 means are the stored (gamma)
            // values: linearise them, as the tints already are (the GI kernel works in linear space).
            bool gamma = RtConfig.GammaFrame && !_meansLinear;   // the linear path stored linear means already
            for (int i = 0; i < _means.Length; i++)
            {
                Color c = _means[i];
                if (float.IsNaN(c.r) || float.IsNaN(c.g) || float.IsNaN(c.b) || float.IsInfinity(c.r + c.g + c.b)) { _means[i] = Grey; Fallbacks++; }
                else if (gamma) _means[i] = new Color(Mathf.Clamp01(c.r), Mathf.Clamp01(c.g), Mathf.Clamp01(c.b), 1f).linear;
            }
            if (_meansLinear) LinCensus();
            _meansLinear = false;
            ReleaseTargets();
        }

        // One log line per scene read: the mean linear luminance of the texture cells, the new way and the
        // 1x1 way (the cells' plain mean, linearised after), so a raid log shows how much brighter textured bounce became.
        private static void LinCensus()
        {
            try
            {
                double nw = 0, old = 0; int k = 0, darker = 0;
                for (int i = 0; i < _means.Length && i < _raw.Length; i++)
                {
                    Color r = _raw[i];
                    if (!Finite(r) || (_textures.Count > i && _textures[i] == null)) continue;
                    double a = Lum(_means[i]);
                    double b = Lum(new Color(SrgbToLinear(Mathf.Clamp01(r.r)), SrgbToLinear(Mathf.Clamp01(r.g)), SrgbToLinear(Mathf.Clamp01(r.b)), 1f));
                    nw += a; old += b; k++;
                    if (a < b - 1e-4) darker++;
                }
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                LinInfo = k + " textures, mean linear luminance " + (k > 0 ? (nw / k).ToString("0.0000", inv) : "-") + " (1x1 way " + (k > 0 ? (old / k).ToString("0.0000", inv) : "-")
                          + ", " + (old > 0 ? ((nw / old - 1.0) * 100.0).ToString("+0.0;-0.0", inv) : "-") + " %), " + darker + " darker than the 1x1 way";
                RtModule.Log("[materials] bounce albedo from linear texture means (" + LinK + "x" + LinK + " texels per texture): " + LinInfo
                             + "; table " + (_table != null ? _table.width + "x" + _table.height : "-") + ", CPU " + _linMs.ToString("0.0", inv) + " ms over " + _linFrames + " frame(s)");
            }
            catch (Exception) { }
        }

        private static double Lum(Color c) => 0.2126 * c.r + 0.7152 * c.g + 0.0722 * c.b;

        private static void ReleaseTargets()
        {
            if (_one != null) { _one.Release(); UnityEngine.Object.Destroy(_one); _one = null; }
            if (_table != null) { _table.Release(); UnityEngine.Object.Destroy(_table); _table = null; }
        }

        private static Color Mean(int cell) => cell >= 0 && _means != null && cell < _means.Length ? _means[cell] : Color.white;

        /// 1.4: the stored 1x1 mean of a texture cell (rgba as the texture holds it), or false (no cell, no readback).
        internal static bool RawMean(int cell, out Color c)
        {
            c = default(Color);
            if (cell < 0 || _raw == null || cell >= _raw.Length) return false;
            c = _raw[cell];
            return !(float.IsNaN(c.r) || float.IsNaN(c.a) || float.IsInfinity(c.r + c.g + c.b + c.a));
        }
        internal static RtSpec.Inputs SpecOf(int slot) => slot >= 0 && slot < _slots.Count ? _slots[slot].Spec : null;
        internal static RtGlass.Coverage GlassOf(int slot) => slot >= 0 && slot < _slots.Count ? _slots[slot].Glass : null;
        internal static float FdOf(int slot) => slot >= 0 && slot < _slots.Count ? _slots[slot].Fd : 1f;

        /// Step 4: the slot's linear mean albedo, clamped to 0..1 (x the game's diffuse factor blended by "Game diffuse factor at
        /// hits", 1.4).
        internal static RtMaterialDesc Desc(int slot)
        {
            if (!_censusDone) Census();
            Color c = slot >= 0 && slot < _slots.Count ? Colour(_slots[slot]) : Grey;
            if (slot >= 0 && slot < _slots.Count) c = RtSpec.ApplyDiffuse(c, _slots[slot].Fd);   // 1.4 (0 = unchanged)
            RtMaterialDesc d = new RtMaterialDesc { r = Mathf.Clamp01(c.r), g = Mathf.Clamp01(c.g), b = Mathf.Clamp01(c.b), flags = 0 };
            d.flags |= RtFoliage.OpacityFlags(slot);   // RT_MAT_OPACITY of alpha-tested materials (0 otherwise)
            return d;
        }

        private static Color Colour(Slot s)
        {
            Color c = Grey;
            switch (s.Kind)
            {
                case 0: c = s.Tint[0]; break;
                case 1:
                    c = Mean(s.Tex[0]) * s.Tint[0];
                    if (s.Mask >= 0)
                    {
                        Color k = Mean(s.Mask);
                        c = new Color(Mathf.Lerp(c.r, s.MaskTint.r, k.r), Mathf.Lerp(c.g, s.MaskTint.g, k.g), Mathf.Lerp(c.b, s.MaskTint.b, k.b), 1f);
                    }
                    break;
                case 2:
                    {
                        Color sum = Color.clear; int n = 0;
                        for (int i = 0; i < s.Tex.Length; i++) if (s.Tex[i] >= 0) { sum += Mean(s.Tex[i]) * s.Tint[i]; n++; }
                        c = n > 0 ? sum / n : Grey;
                        break;
                    }
                case 4:
                    {
                        Color sum = Color.clear; float wsum = 0f;
                        for (int i = 0; i < s.Tex.Length; i++) if (s.Tex[i] >= 0 && s.Weight[i] > 0f) { sum += Mean(s.Tex[i]) * s.Weight[i]; wsum += s.Weight[i]; }
                        c = wsum > 1e-6f ? sum / wsum : RtTerrain.DefaultAlbedo;
                        break;
                    }
            }
            return c;
        }

        /// One line per scene read (first Desc, after the means are in): per game family the kept materials, and where our
        /// source follows the game's now, before (pre-1.3: _MainTex) and after. Opacity numbers come from RtFoliage.
        private static void Census()
        {
            _censusDone = true;
            try
            {
                var sb = new StringBuilder("[materials] game texture roles per shader family: ");
                for (int r = 0; r < RtMatFacts.Rows.Length; r++)
                {
                    RtMatFacts.Row row = RtMatFacts.Rows[r];
                    sb.Append(r > 0 ? "; " : "").Append(row.Label).Append(" [").Append(row.Rule).Append("]: ").Append(_rowKept[r]).Append(" kept");
                    if (row.Cut != RtMatFacts.CutMainAlpha) sb.Append(", ").Append(RtFoliage.CutCensus(row.Cut));
                    if (row.Albedo != RtMatFacts.MainTex) sb.Append(", ").Append(AlbedoCensus(r));
                }
                RtModule.Log(sb.ToString());
                RtModule.Log(RtSpec.DiffuseCensus(_slots.Count, i => Colour(_slots[i]), i => _slots[i].Fd));
            }
            catch (Exception) { }
        }

        private static string AlbedoCensus(int row)
        {
            int n = 0; Color before = Color.clear, after = Color.clear;
            foreach (Slot s in _slots)
            {
                if (s.Row != row || s.Kind != 1) continue;
                n++;
                after += Colour(s);
                before += (s.Legacy >= 0 ? Mean(s.Legacy) : Color.white) * s.Tint[0];
            }
            if (n == 0) return "albedo 0 textured";
            before /= n; after /= n;
            return "albedo of " + n + " textured: before (_MainTex) " + Rgb(before) + " -> after (" + RtMatFacts.Rows[row].Albedo + ") " + Rgb(after) + " linear mean";
        }

        private static string Rgb(Color c) => "(" + c.r.ToString("F3") + " " + c.g.ToString("F3") + " " + c.b.ToString("F3") + ")";
    }

    /// The game's texture roles for the shader families whose G-buffer pass does not follow the common p0 pattern (albedo =
    /// _MainTex.rgb x _Color, alpha test _MainTex.a vs _Cutoff). READ from the families' DEFERRED-pass disassembly
    /// (pass 2 fragment programs).
    /// A row applies when the shader DECLARES all its key properties (Material.HasProperty asks the shader). Over the game's
    /// 673 shaders (shaders.json) each key set belongs to its family only; test/MatSourceTest.cs checks that against the file.
    internal static class RtMatFacts
    {
        internal const string MainTex = "_MainTex";
        internal const int CutMainAlpha = 0, CutSpecAlpha = 1, CutClothMask = 2;

        internal sealed class Row
        {
            internal string Label, Program, Rule, Albedo;
            internal string[] Keys;
            internal int Cut;
            internal string[] Albedos;     // 1.4: albedo = the mean of these maps (null = Albedo alone)
        }

        internal static readonly Row[] Rows =
        {
            // e0162: discard if _SpecMap.a < _CutoutValue (_MainTex.a is the gloss mask); 111 of 114 materials are *_LODLAST walls
            new Row { Label = "SMap Baked", Program = "e0162", Keys = new[] { "_CutoutValue", "_SpecMap" }, Albedo = MainTex, Cut = CutSpecAlpha,
                      Rule = "cut-out _SpecMap.a >= _CutoutValue" },
            // e0101: discard if _MainTex.a x _Color.a < (1 - _CutoutMask.r) x _CutOff at uv x _CutoutMaskUVScale (capital O: _Cutoff is never read)
            new Row { Label = "Cloth", Program = "e0101", Keys = new[] { "_CutoutMask", "_CutOff" }, Albedo = MainTex, Cut = CutClothMask,
                      Rule = "cut-out _MainTex.a x _Color.a >= (1 - _CutoutMask.r) x _CutOff" },
            // e1876: albedo _SpecMap.rgb x _Color.rgb (texture roles swapped against SMap); alpha test _MainTex.a vs _Cutoff as usual
            new Row { Label = "SMap Transparent Cutoff", Program = "e1876", Keys = new[] { "_SpecMap", "_Cutoff" }, Albedo = "_SpecMap", Cut = CutMainAlpha,
                      Rule = "albedo _SpecMap.rgb x _Color" },
            // 1.4 (far LODs; e0047): Amplify octahedron impostor, albedo = its _Albedo atlas (the atlas
            // mean includes the frames' empty background: darker than the tree; the cut-out is the atlas alpha vs _ClipMask, not
            // measured here: the impostors' coverage rule belongs to the far-LOD handling of the scene read)
            new Row { Label = "Impostor", Program = "e0047", Keys = new[] { "_Albedo", "_ClipMask" }, Albedo = "_Albedo", Cut = CutMainAlpha,
                      Rule = "albedo _Albedo atlas" },
            // 1.4 (far LODs; e0073): the terrain LOD base pass, albedo = the mean of _Splat0..3 (_Temperature2 keeps the add pass out)
            new Row { Label = "Terrain LOD base", Program = "e0073", Keys = new[] { "_Splat0", "_Smoothness0", "_Temperature2" }, Albedo = "_Splat0", Cut = CutMainAlpha,
                      Rule = "albedo mean of _Splat0..3", Albedos = new[] { "_Splat0", "_Splat1", "_Splat2", "_Splat3" } },
        };

        /// The row of a shader from the properties it declares; -1 = the common roles.
        internal static int RowOf(Func<string, bool> declares)
        {
            if (declares == null) return -1;
            for (int r = 0; r < Rows.Length; r++)
            {
                bool all = true;
                foreach (string k in Rows[r].Keys) if (!declares(k)) { all = false; break; }
                if (all) return r;
            }
            return -1;
        }

        internal static string AlbedoTex(int row) => row >= 0 && row < Rows.Length ? Rows[row].Albedo : MainTex;
        internal static string[] AlbedoTexs(int row) => row >= 0 && row < Rows.Length ? Rows[row].Albedos : null;
        internal static int CutRule(int row) => row >= 0 && row < Rows.Length ? Rows[row].Cut : CutMainAlpha;
        internal static string CutLabel(int rule) =>
            rule == CutSpecAlpha ? "_SpecMap.a >= _CutoutValue" : rule == CutClothMask ? "_MainTex.a x _Color.a >= (1 - _CutoutMask.r) x _CutOff" : "_MainTex.a >= _Cutoff";
    }
}
