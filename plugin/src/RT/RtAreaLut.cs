// RtAreaLut.cs - the game's area-light lookup tables for ToastRT.dll (feature "area-lut"). ToastRT.dll ships no copy of them:
// once per session, before the first area-shadow record, this reads the three 64 x 64 RGBA half-float tables the game's own
// Hidden/AreaLight pass samples (AreaLightLUT: TransformInv_DisneyDiffuse, TransformInv_GGX, AmpDiffAmpSpecFresnel; texel
// i = pixel (i % 64, i / 64)) from the running game and hands them over with RtSetAreaLut (3 x 4096 x 4 halves = 98304 bytes).
//
// Source, in this order:
//   1. the game's static tables (AreaLightLUT.double_0 / double_1 / s_LUTAmplitude_DisneyDiffuse / s_LUTAmplitude_GGX /
//      s_LUTFresnel_GGX), turned into halves the way AreaLightLUT.LoadLUT builds its textures: (float) of the double, columns
//      0, 2, 4, 6 of the 3x3 matrix rows, then float -> half rounded to nearest even;
//   2. the textures the game's own AreaLightLUT.LoadLUT makes (raw RGBAHalf data, read back and destroyed again): a cross-check of
//      1 (the log says whether they are identical), and the source when 1 cannot be read.
// Nothing readable: the area-light shadows stay off for this session (one log line); everything else keeps working.
// The log line gives the sha256 of the 98304 bytes handed over and whether it is the reference hash (ReferenceSha256: the tables
// of the game version SPT-Redstone 1.2.0 was made for).
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using UnityEngine;

namespace ToastRT
{
    internal static class RtAreaLut
    {
        internal const int Size = 64, Texels = Size * Size, Tables = 3;
        internal const int Halves = Tables * Texels * 4;          // 49152
        internal const uint Bytes = Halves * 2u;                  // RT_AREA_LUT_BYTES = 98304
        internal const string ReferenceSha256 = "ca8406239c1781b5028d91ad2ae53811c11ecf9d3958f8a0668f8a9ee5182c97";

        /// <summary>The tables were handed over (area records may be sent).</summary>
        internal static bool Sent;
        /// <summary>They could not be read or were refused: area-light shadows off for this session.</summary>
        internal static bool Failed;
        internal static string Sha256 = "";

        /// <summary>RtAreaShadows.Prepare, before any record: true once the DLL has the tables. Tries once per session.</summary>
        internal static bool Ensure()
        {
            if (Sent) return true;
            if (Failed) return false;
            string why;
            try
            {
                string source;
                ushort[] lut = Read(out source, out why);
                if (lut != null)
                {
                    Sha256 = Sha(lut);
                    int rc = RtNative.RtSetAreaLut(lut, Bytes);
                    if (rc == 0)
                    {
                        Sent = true;
                        RtModule.Log("[area] the game's area-light lookup tables handed to ToastRT.dll (3 x 64x64 RGBA half, " + Bytes + " bytes, "
                                     + source + "): sha256 " + Sha256 + (Sha256 == ReferenceSha256 ? " (= the reference tables)" : " (NOT the reference tables " + ReferenceSha256 + ")"));
                        return true;
                    }
                    why = "RtSetAreaLut returned " + rc;
                }
            }
            catch (Exception e) { why = e.GetType().Name + ": " + e.Message; }
            Failed = true;
            RtModule.Log("[area] the game's area-light lookup tables could not be read or handed over (" + why + "): area-light shadows off for this session; "
                         + "the game's own panel light stays and everything else keeps working");
            return false;
        }

        /// <summary>The tables from the game: the static tables (cross-checked against the game's own textures), else the textures.</summary>
        private static ushort[] Read(out string source, out string why)
        {
            source = ""; why = "";
            string whyS = "", whyT = "";
            ushort[] s = null, t = null;
            try { s = FromStatics(typeof(AreaLightLUT), out whyS); } catch (Exception e) { whyS = e.GetType().Name + ": " + e.Message; }
            try { t = FromGameTextures(out whyT); } catch (Exception e) { whyT = e.GetType().Name + ": " + e.Message; }
            if (s != null)
            {
                int d = t == null ? -1 : Differ(s, t);
                source = "from the game's AreaLightLUT tables; its own LoadLUT textures " + (t == null ? "not readable (" + whyT + ")"
                         : d == 0 ? "identical" : "differ in " + d + " of " + Halves + " halves (the tables' rounding is used)");
                return s;
            }
            if (t != null) { source = "from the game's AreaLightLUT.LoadLUT textures; its tables not readable (" + whyS + ")"; return t; }
            why = "tables: " + whyS + "; textures: " + whyT;
            return null;
        }

        // ============================================================================================ pure functions (tests)
        [StructLayout(LayoutKind.Explicit)] private struct FU { [FieldOffset(0)] public float f; [FieldOffset(0)] public uint u; }

        /// <summary>float -> IEEE half, round to nearest even (as numpy and the D3D conversion rules; NaN -> quiet NaN 0x7E00 with its sign).</summary>
        internal static ushort FloatToHalf(float f)
        {
            uint x = new FU { f = f }.u;
            uint sign = (x >> 16) & 0x8000u, ax = x & 0x7FFFFFFFu;
            if (ax >= 0x7F800000u) return (ushort)(sign | (ax > 0x7F800000u ? 0x7E00u : 0x7C00u));
            if (ax >= 0x477FF000u) return (ushort)(sign | 0x7C00u);             // >= 65520: rounds to infinity
            if (ax < 0x38800000u)                                                 // below the smallest normal half (2^-14)
            {
                int e = (int)(ax >> 23);
                if (e < 102) return (ushort)sign;                                 // < 2^-25 (and float subnormals): 0
                uint m = (ax & 0x7FFFFFu) | 0x800000u;
                int shift = 126 - e;                                              // 14..24
                uint q = m >> shift, rem = m & ((1u << shift) - 1u), half = 1u << (shift - 1);
                if (rem > half || (rem == half && (q & 1u) != 0u)) q++;
                return (ushort)(sign | q);
            }
            uint h = (ax - 0x38000000u) >> 13, r = ax & 0x1FFFu;
            if (r > 0x1000u || (r == 0x1000u && (h & 1u) != 0u)) h++;
            return (ushort)(sign | h);
        }

        /// <summary>The three tables as AreaLightLUT.LoadLUT builds them: [table][texel][rgba]; tables 0 / 1 from the 4096 x 9
        /// matrices (float of columns 0, 2, 4, 6), table 2 = (amplitude diffuse, amplitude GGX, Fresnel GGX, 0).</summary>
        internal static ushort[] Build(double[,] diffuse, double[,] ggx, float[] ampDiffuse, float[] ampGgx, float[] fresnelGgx)
        {
            if (diffuse == null || ggx == null || ampDiffuse == null || ampGgx == null || fresnelGgx == null) return null;
            if (diffuse.GetLength(0) != Texels || diffuse.GetLength(1) < 7 || ggx.GetLength(0) != Texels || ggx.GetLength(1) < 7
                || ampDiffuse.Length != Texels || ampGgx.Length != Texels || fresnelGgx.Length != Texels) return null;
            var o = new ushort[Halves];
            for (int i = 0; i < Texels; i++)
            {
                int a = i * 4, b = (Texels + i) * 4, c = (2 * Texels + i) * 4;
                o[a] = FloatToHalf((float)diffuse[i, 0]); o[a + 1] = FloatToHalf((float)diffuse[i, 2]);
                o[a + 2] = FloatToHalf((float)diffuse[i, 4]); o[a + 3] = FloatToHalf((float)diffuse[i, 6]);
                o[b] = FloatToHalf((float)ggx[i, 0]); o[b + 1] = FloatToHalf((float)ggx[i, 2]);
                o[b + 2] = FloatToHalf((float)ggx[i, 4]); o[b + 3] = FloatToHalf((float)ggx[i, 6]);
                o[c] = FloatToHalf(ampDiffuse[i]); o[c + 1] = FloatToHalf(ampGgx[i]); o[c + 2] = FloatToHalf(fresnelGgx[i]); o[c + 3] = 0;
            }
            return o;
        }

        /// <summary>The tables from the static fields of the game's AreaLightLUT class (null + why if they are not there).</summary>
        internal static ushort[] FromStatics(Type lutClass, out string why)
        {
            const BindingFlags S = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            string missing = "";
            object Get(string n) { FieldInfo f = lutClass.GetField(n, S); if (f == null) missing += (missing.Length > 0 ? ", " : "") + n + " missing"; return f?.GetValue(null); }
            var d0 = Get("double_0") as double[,]; var d1 = Get("double_1") as double[,];
            var ad = Get("s_LUTAmplitude_DisneyDiffuse") as float[]; var ag = Get("s_LUTAmplitude_GGX") as float[]; var fg = Get("s_LUTFresnel_GGX") as float[];
            why = missing;
            if (why.Length > 0) return null;
            ushort[] o = Build(d0, d1, ad, ag, fg);
            if (o == null) why = "unexpected table types or sizes";
            return o;
        }

        /// <summary>The raw RGBAHalf data of the three textures the game's own AreaLightLUT.LoadLUT makes (made, read, destroyed).</summary>
        private static ushort[] FromGameTextures(out string why)
        {
            why = "";
            var o = new ushort[Halves];
            var types = new[] { AreaLightLUT.LUTType.TransformInv_DisneyDiffuse, AreaLightLUT.LUTType.TransformInv_GGX, AreaLightLUT.LUTType.AmpDiffAmpSpecFresnel };
            for (int k = 0; k < Tables; k++)
            {
                Texture2D tex = AreaLightLUT.LoadLUT(types[k]);
                try
                {
                    if (tex == null) { why = types[k] + ": no texture"; return null; }
                    if (tex.width != Size || tex.height != Size || tex.format != TextureFormat.RGBAHalf) { why = types[k] + ": " + tex.width + "x" + tex.height + " " + tex.format; return null; }
                    if (!tex.isReadable) { why = types[k] + ": not readable"; return null; }
                    byte[] raw = tex.GetRawTextureData();
                    if (raw == null || raw.Length < Texels * 8) { why = types[k] + ": " + (raw == null ? 0 : raw.Length) + " bytes"; return null; }
                    Buffer.BlockCopy(raw, 0, o, k * Texels * 8, Texels * 8);
                }
                finally { if (tex != null) UnityEngine.Object.Destroy(tex); }
            }
            return o;
        }

        internal static int Differ(ushort[] a, ushort[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return -1;
            int n = 0;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) n++;
            return n;
        }

        /// <summary>sha256 of the bytes handed over (little-endian uint16, the RtSetAreaLut layout), lower-case hex.</summary>
        internal static string Sha(ushort[] lut)
        {
            var bytes = new byte[lut.Length * 2];
            Buffer.BlockCopy(lut, 0, bytes, 0, bytes.Length);
            using (var h = SHA256.Create())
            {
                byte[] d = h.ComputeHash(bytes);
                var sb = new System.Text.StringBuilder(64);
                foreach (byte x in d) sb.Append(x.ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
