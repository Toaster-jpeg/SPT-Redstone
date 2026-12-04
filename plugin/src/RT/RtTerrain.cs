// RtTerrain.cs - the map's terrain as triangles built from its heightmap (Unity draws terrain from the heightmap with LOD patches;
// there is no terrain mesh to read).
//
//   Prepare (one frame, before RtAlbedo.Issue): every active terrain is split into square tiles of TileCells x TileCells cells at the
//     sample step that matches "Terrain step" (metres). Each tile gets one RtAlbedo mix slot: the terrain layers' albedo cells weighted
//     by the alphamap at 4 x 4 points spread over the tile. No height is read here.
//   Next (4 ms slices after RtSceneBegin): one tile per call. The tile's block of height samples is read once; the hole map of its
//     terrain is read once (at the terrain's first tile) and turned into a summed-area table, so the "any hole under this cell" test is
//     O(1) per cell. Cells with a hole are left out (tunnel and bunker entrances stay open). Two triangles per kept cell, wound so
//     their face points up under DXR's default front face (RtScene instances the tiles with RT_INST_CULL_BACK).
//   The geometry itself is TileGeometry, a pure function (arrays in, arrays out): test/TerrainTest.cs checks it against the reference
//   vectors under Mono, without Unity.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace ToastRT
{
    internal static class RtTerrain
    {
        /// Cells per tile side (each tile = one CPU mesh + one instance).
        internal const int TileCells = 128;
        /// Albedo when a terrain has no usable layer colour (RtAlbedo reads it).
        internal static readonly Color DefaultAlbedo = new Color(0.22f, 0.2f, 0.16f, 1f);

        // counters for the "[scene] terrain:" log line (RtScene)
        internal static int Terrains, EmptyTiles, Triangles, HoleCells, Failed;
        internal static int Tiles => _tiles.Count;
        internal static string Detail = "";

        /// One listed terrain: what every tile of it shares. The Terrain reference lives only for the read (Reset drops it).
        private sealed class Ground
        {
            internal Terrain Terrain;
            internal TerrainData Data;
            internal string Name;
            internal int Res, Step, Cells;
            internal float Dx, Dz, SizeY;
            internal Vector3 Origin;
            internal bool HolesRead;
            internal int[] HoleSums;          // summed-area table of the hole map (null = no hole anywhere)
            internal int HoleW, HoleH;
        }

        private struct Tile { internal Ground G; internal int Cx0, Cz0, CellsX, CellsZ, Slot; }

        private static readonly List<Tile> _tiles = new List<Tile>();
        private static int _next;

        internal static void Reset()
        {
            _tiles.Clear(); _next = 0;
            Terrains = EmptyTiles = Triangles = HoleCells = Failed = 0; Detail = "";
        }

        /// The sample step for a wanted spacing in metres (>= 1 sample).
        internal static int StepFor(float stepMetres, float sampleSpacing) =>
            sampleSpacing <= 0f || float.IsNaN(stepMetres) ? 1 : Math.Max(1, (int)Math.Round(stepMetres / sampleSpacing));

        /// Cells per side for a heightmap of res samples at a step (the last cell may be narrower: its far vertex is
        /// clamped to the last sample).
        internal static int CellsFor(int res, int step) => (res - 1 + step - 1) / step;

        // ------------------------------------------------------------------ listing (one frame)

        /// List every active terrain's tiles and register their colours with RtAlbedo (MixSlot) before RtAlbedo.Issue; fills
        /// Terrains / Detail / Failed. No geometry yet.
        internal static void Prepare(float stepMetres)
        {
            _tiles.Clear(); _next = 0;
            var detail = new List<string>();
            Terrain[] all = Terrain.activeTerrains;
            if (all == null) return;
            for (int t = 0; t < all.Length; t++)
            {
                Terrain terrain = all[t];
                if (terrain == null) continue;
                TerrainData data = terrain.terrainData;
                if (data == null) continue;
                int res = data.heightmapResolution;
                if (res < 2) continue;
                Terrains++;
                string name = SafeName(terrain);
                try
                {
                    Vector3 size = data.size;
                    float spacing = size.x / (res - 1);
                    int step = StepFor(stepMetres, spacing);
                    int n = CellsFor(res, step);
                    var g = new Ground
                    {
                        Terrain = terrain, Data = data, Name = name, Res = res, Step = step, Cells = n,
                        Dx = size.x / (res - 1), Dz = size.z / (res - 1), SizeY = size.y, Origin = terrain.GetPosition(),
                    };
                    TerrainLayer[] layers = data.terrainLayers ?? new TerrainLayer[0];
                    var cells = new int[layers.Length];
                    for (int l = 0; l < layers.Length; l++) cells[l] = layers[l] != null ? RtAlbedo.Cell(layers[l].diffuseTexture) : -1;
                    int ares = data.alphamapResolution, alayers = data.alphamapLayers;
                    bool useAlpha = ares > 0 && alayers == layers.Length && layers.Length > 0;
                    int perSide = (n + TileCells - 1) / TileCells;
                    for (int tz = 0; tz < perSide; tz++)
                        for (int tx = 0; tx < perSide; tx++)
                        {
                            int cx0 = tx * TileCells, cz0 = tz * TileCells;
                            int cX = Math.Min(TileCells, n - cx0), cZ = Math.Min(TileCells, n - cz0);
                            float[] w = TileWeights(data, layers.Length, useAlpha, ares, res, step, cx0, cz0, cX, cZ);
                            int slot = RtAlbedo.MixSlot(cells, w, RtSpec.TerrainFd);   // 1.4: MicroSplat's diffuse factor 0.779 (gamma), used by "Game diffuse factor at hits"
                            _tiles.Add(new Tile { G = g, Cx0 = cx0, Cz0 = cz0, CellsX = cX, CellsZ = cZ, Slot = slot });
                        }
                    detail.Add("'" + name + "' " + res + "^2 samples, " + size.x.ToString("F0") + " x " + size.z.ToString("F0") + " m, step " + step
                               + " (" + (step * spacing).ToString("F2") + " m), " + n + "^2 cells, " + (perSide * perSide) + " tiles, " + layers.Length
                               + " layers, holes " + (data.holesResolution > 0 ? "yes" : "no"));
                }
                catch (Exception e)
                {
                    Failed++;
                    detail.Add("'" + name + "' FAILED: " + e.GetType().Name + ": " + e.Message);
                }
            }
            Detail = string.Join("; ", detail.ToArray());
        }

        private static string SafeName(Terrain t) { try { return t.name; } catch (Exception) { return "?"; } }

        /// Layer weights of one tile: the alphamap summed at 4 x 4 points spread over the tile (every weight 1 when the alphamap does
        /// not match the layers). One 1 x 1 read per distinct texel: at most 16 small reads per tile (a whole-terrain block would be
        /// resolution^2 x layers floats, tens of MB on the large maps).
        private static float[] TileWeights(TerrainData data, int layers, bool useAlpha, int ares, int res, int step, int cx0, int cz0, int cX, int cZ)
        {
            var w = new float[layers];
            if (!useAlpha) { for (int l = 0; l < layers; l++) w[l] = 1f; return w; }
            float inv = 1f / (res - 1);
            float u0 = cx0 * step * inv, du = cX * step * inv, v0 = cz0 * step * inv, dv = cZ * step * inv;
            int lastX = -1, lastY = -1; float[,,] a = null;
            for (int b = 0; b < 4; b++)
                for (int q = 0; q < 4; q++)
                {
                    float u = u0 + du * (q + 0.5f) / 4f, v = v0 + dv * (b + 0.5f) / 4f;
                    int ax = Mathf.Clamp(Mathf.FloorToInt(u * ares), 0, ares - 1), ay = Mathf.Clamp(Mathf.FloorToInt(v * ares), 0, ares - 1);
                    if (a == null || ax != lastX || ay != lastY) { a = data.GetAlphamaps(ax, ay, 1, 1); lastX = ax; lastY = ay; }
                    for (int l = 0; l < layers; l++) w[l] += a[0, 0, l];
                }
            return w;
        }

        // ------------------------------------------------------------------ geometry (one tile per call)

        /// The next tile's triangles. pos = float3 positions (tile-local), idx = 32-bit indices, l2w = the tile's placement, slot = its
        /// RtAlbedo slot. pos/idx null = nothing to add for this tile (all holes, or failed). Returns false when every tile is done.
        internal static bool Next(out float[] pos, out uint[] idx, out Matrix4x4 l2w, out int slot)
        {
            pos = null; idx = null; l2w = Matrix4x4.identity; slot = -1;
            if (_next >= _tiles.Count) return false;
            Tile tile = _tiles[_next++];
            Ground g = tile.G;
            slot = tile.Slot;
            int x0 = tile.Cx0 * g.Step, z0 = tile.Cz0 * g.Step;
            l2w = Matrix4x4.Translate(g.Origin + new Vector3(x0 * g.Dx, 0f, z0 * g.Dz));
            try
            {
                if (!g.HolesRead) ReadHoles(g);
                int bw = Math.Min(tile.CellsX * g.Step, g.Res - 1 - x0) + 1, bh = Math.Min(tile.CellsZ * g.Step, g.Res - 1 - z0) + 1;
                float[,] h = g.Data.GetHeights(x0, z0, bw, bh);
                int tris = TileGeometry(h, g.Res, g.Step, tile.Cx0, tile.Cz0, tile.CellsX, tile.CellsZ, g.Dx, g.Dz, g.SizeY,
                                        g.HoleSums, g.HoleW, g.HoleH, out pos, out idx, out int holes);
                HoleCells += holes;
                if (tris == 0) { EmptyTiles++; pos = null; idx = null; return true; }
                Triangles += tris;
            }
            catch (Exception)
            {
                Failed++;
                pos = null; idx = null;
            }
            return true;
        }

        /// The hole map of a terrain, once: GetHoles is true = solid, false = hole. Any failure = no holes.
        private static void ReadHoles(Ground g)
        {
            g.HolesRead = true;
            try
            {
                int hr = g.Data.holesResolution;
                if (hr <= 0) return;
                bool[,] holeMap = g.Data.GetHoles(0, 0, hr, hr);
                g.HoleSums = HoleSums(holeMap, out g.HoleW, out g.HoleH);
            }
            catch (Exception) { g.HoleSums = null; }
        }

        /// Summed-area table of the holes of a map indexed [z, x] (true = solid): sums[(z + 1) * (W + 1) + x + 1] = holes in
        /// [0, x] x [0, z]. Null when the map has no hole at all. Pure.
        internal static int[] HoleSums(bool[,] holeMap, out int w, out int h)
        {
            h = holeMap.GetLength(0); w = holeMap.GetLength(1);
            int stride = w + 1;
            int[] s = null;
            for (int z = 0; z < h; z++)
            {
                int row = 0;
                for (int x = 0; x < w; x++)
                {
                    if (!holeMap[z, x])
                    {
                        if (s == null) s = new int[(h + 1) * stride];
                        row++;
                    }
                    if (s != null) s[(z + 1) * stride + x + 1] = s[z * stride + x + 1] + row;
                }
            }
            return s;
        }

        /// Tile triangles from a block of height samples (pure; arrays in, arrays out).
        ///   heights: [z, x] block read at sample origin (cx0 * step, cz0 * step), values 0..1 of sizeY;
        ///   holeSums: HoleSums of the terrain's hole map (null = no holes), holeW x holeH texels.
        /// Corner (i, j) is sample (min((cx0 + i) * step, res - 1), min((cz0 + j) * step, res - 1)); its tile-local position is
        /// ((sx - x0) * dx, h * sizeY, (sz - z0) * dz). A cell is left out when any hole texel lies under it. Two triangles per kept
        /// cell, split along the (i+1, j) - (i, j+1) diagonal, each with a positive up component of (v1 - v0) x (v2 - v0).
        /// Returns the triangle count (0 = nothing); holeCells = cells left out.
        internal static int TileGeometry(float[,] heights, int res, int step, int cx0, int cz0, int cellsX, int cellsZ, float dx, float dz, float sizeY,
                                         int[] holeSums, int holeW, int holeH, out float[] pos, out uint[] idx, out int holeCells)
        {
            int x0 = cx0 * step, z0 = cz0 * step, vx = cellsX + 1, vz = cellsZ + 1;
            var corner = new int[vx];   // sample x of each corner column
            for (int i = 0; i < vx; i++) corner[i] = Math.Min((cx0 + i) * step, res - 1);
            // which cells are kept
            var keep = new bool[cellsX * cellsZ];
            int kept = 0; holeCells = 0;
            double rX = holeSums != null ? holeW / (double)(res - 1) : 0.0, rZ = holeSums != null ? holeH / (double)(res - 1) : 0.0;
            for (int j = 0; j < cellsZ; j++)
            {
                int b0 = Math.Min((cz0 + j) * step, res - 1), b1 = Math.Min((cz0 + j + 1) * step, res - 1);
                int zl = 0, zh = 0;
                if (holeSums != null) TexelSpan(b0, b1, rZ, holeH, out zl, out zh);
                for (int i = 0; i < cellsX; i++)
                {
                    bool open = false;
                    if (holeSums != null)
                    {
                        TexelSpan(corner[i], corner[i + 1], rX, holeW, out int xl, out int xh);
                        open = HolesIn(holeSums, holeW, xl, xh, zl, zh) > 0;
                    }
                    if (open) { holeCells++; continue; }
                    keep[j * cellsX + i] = true;
                    kept++;
                }
            }
            if (kept == 0) { pos = null; idx = null; return 0; }
            // vertices: every corner of the tile (unused corners of open cells cost a few bytes and keep the indexing trivial)
            pos = new float[vx * vz * 3];
            int p = 0;
            for (int j = 0; j < vz; j++)
            {
                int sz = Math.Min((cz0 + j) * step, res - 1);
                float lz = (sz - z0) * dz;
                for (int i = 0; i < vx; i++)
                {
                    int sx = corner[i];
                    pos[p++] = (sx - x0) * dx;
                    pos[p++] = heights[sz - z0, sx - x0] * sizeY;
                    pos[p++] = lz;
                }
            }
            idx = new uint[kept * 6];
            int q = 0;
            for (int j = 0; j < cellsZ; j++)
                for (int i = 0; i < cellsX; i++)
                {
                    if (!keep[j * cellsX + i]) continue;
                    uint a = (uint)(j * vx + i), bx = a + 1, bz = a + (uint)vx, c = bz + 1;
                    // (a, bz, bx) and (bx, bz, c): with x to the right and z forward both point up ((v1-v0) x (v2-v0)).y > 0
                    idx[q++] = a; idx[q++] = bz; idx[q++] = bx;
                    idx[q++] = bx; idx[q++] = bz; idx[q++] = c;
                }
            return kept * 2;
        }

        /// The hole texels [lo, hi) under the sample span [s0, s1] (scale r texels per sample, n texels).
        private static void TexelSpan(int s0, int s1, double r, int n, out int lo, out int hi)
        {
            lo = Math.Min((int)Math.Floor(s0 * r), n - 1);
            hi = Math.Min(Math.Max(lo + 1, (int)Math.Ceiling(s1 * r)), n);
        }

        private static int HolesIn(int[] s, int w, int xl, int xh, int zl, int zh)
        {
            int stride = w + 1;
            return s[zh * stride + xh] - s[zl * stride + xh] - s[zh * stride + xl] + s[zl * stride + xl];
        }
    }
}
