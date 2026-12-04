// RtSpec.cs - 1.4: material facts at ray hits, taken from the game's shaders. Three things, all read when the scene is read
// (a change applies at the next scene read):
//   1. "RT: 1. Ray tracing > Game diffuse factor at hits" (0..1, default 1 since 1.4.0; 0 = 1.3): the game writes GB0 = texture x tint x fd
//      in gamma space; fd = _DefVals.x + 0.25 x _DefVals.y on p0 shaders (f = 0.5 (1 - V.N)^2 is 0..0.5 per pixel, its mean taken
//      as 0.25; defaults 0.5 / 0.7 -> 0.675), 0.7791 on SpeedTree (Nature/SpeedTreeEFT), 0.779 on MicroSplat terrain. Our albedo
//      table is linear, so the factor there is fd^2.2. Desc multiplies the row by lerp(1, fd^2.2, k): 0 = the rows as in 1.3.
//      One "[materials] diffuse factor" line per scene read: the table's mean albedo at k = 0 and at k = 1.
//   2. "RT: 9. Reflections > Material gloss from the game" (default on since 1.4.0): the spec table (native t24, export 53,
//      feature "material-spec") gets one row per material row whose shader writes the game's SMap specular:
//        smoothness = mean(_SpecMap.r) x _Specularness  (the names are swapped against their meaning),
//        F0 (gamma) = mean(_MainTex.a) x _Glossness x fs x _SpecColor.rgb, fs = 0.5 x (_SpecVals.x + 0.25 x _SpecVals.y),
//        F0 (linear, as the table wants it) = F0^2.2 per channel;
//      on "SMap Transparent Cutoff" (e1876) the two maps swap roles (smoothness _MainTex.r, F0 mask _SpecMap.a). The means are the
//      1x1 means of the albedo table (RtAlbedo.RawMean, stored values). Rows go to native at the scene read (RtScene.Spec.cs);
//      the setting itself is the frame bit RT_EXT_SPEC_TABLE with strength 1 (RtFrameExt), so it switches live.
//   3. The glass coverage lives in RtGlass ("Glass opacity from the material").
//   4. 1.5 (optional): "RT: 10. Camera and light > Bounce albedo calibration" (1 = off, default): ray hits
//      only, rho_hit = min(0.9, k x rho) per channel (textures bake cavity and dirt shading that our ray-traced AO now adds for
//      real; the measured median p0 albedo 0.075 linear is 2-3x below concrete, brick and soil). The display albedo is never
//      changed. "Game diffuse factor at hits" stays 1 (saved materials give head-on fd about 1.0, so the lighting look needs no fd
//      top-up). Applies at the next scene read.
// Shadow-only rows (RT_MAT_SHADOW_ONLY) are the scene read's flag (RtScene); this file does not set it.
using System;
using System.Collections.Generic;
using System.Text;
using BepInEx.Configuration;
using UnityEngine;

namespace ToastRT
{
    internal static class RtSpec
    {
        internal static ConfigEntry<float> DiffuseFactor;
        internal static ConfigEntry<float> BounceCalibration;
        internal const float BounceCap = 0.9f;
        internal static ConfigEntry<bool> Gloss;

        internal const float SpeedTreeFd = 0.7791f, TerrainFdGamma = 0.779f;   // gamma-space factors (the game's shaders)
        internal const float DefValsX = 0.5f, DefValsY = 0.7f, SpecValsX = 1.1f, SpecValsY = 2.0f, MeanF = 0.25f;

        internal static void Bind(ConfigFile c)
        {
            DiffuseFactor = c.Bind(RtConfig.S1, "Game diffuse factor at hits", 1f, new ConfigDescription(
                "How much of the game's own darkening of surface colour (the diffuse factor of its shaders) the light bouncing off " +
                "surfaces takes over. 1 = the game's full factor (default), 0 = none, as in 1.3 (slightly brighter bounce light). Applies at the next map load.",
                new AcceptableValueRange<float>(0f, 1f), new Redstone.ConfigurationManagerAttributes { Order = -40 }));
            Gloss = c.Bind(RtReflections.S9, "Material gloss from the game", true, new ConfigDescription(
                "Surfaces seen in ray-traced reflections show their own shine (wet concrete, metal, polished floors reflect the sky and " +
                "the sun), from the game's material values. Off = every surface in reflections looks equally matte (as in 1.3). " +
                "On in every Quality preset.",
                null, new Redstone.ConfigurationManagerAttributes { Order = 200 }));
            BounceCalibration = c.Bind(RtGameMatch.SLook, "Bounce albedo calibration", 1f, new ConfigDescription(
                "Light bouncing off surfaces uses their colour x this factor (at most 0.9), for ray hits only; what you see of the " +
                "surfaces is unchanged. Game textures have dirt and corner shading painted in, which ray tracing now adds for real. " +
                "1 = off (default). Applies at the next map load.",
                new AcceptableValueRange<float>(1f, 1.6f), new Redstone.ConfigurationManagerAttributes { Order = 290, IsAdvanced = true }));
            Gloss.SettingChanged += (s, e) => ApplyFrameBit();
            ApplyFrameBit();
        }

        internal static float DiffuseK => DiffuseFactor != null ? Mathf.Clamp01(DiffuseFactor.Value) : 0f;   // unbound (offline tests): 0
        internal static bool Available => RtHost.HasNativeFeature(RtNative.FeatureMaterialSpec) && RtHost.HasNativeFeature(RtNative.FeatureFrameExt);

        /// The frame bit RT_EXT_SPEC_TABLE and its strength (1) from the setting; off without the native features.
        internal static void ApplyFrameBit()
        {
            bool on = Gloss != null && Gloss.Value && Available;
            RtFrameExt.Set(RtNative.ExtSpecTable, on);
            RtFrameExt.SpecStrength = on ? 1f : 0f;
        }

        // ------------------------------------------------------------------ 1. the game's diffuse factor

        internal static float Linear(float gamma) => Mathf.Pow(Mathf.Clamp01(gamma), 2.2f);

        /// fd = _DefVals.x + 0.25 x _DefVals.y (gamma), the mean of the game's per-pixel factor.
        internal static float DefValsFd(float x, float y) => x + MeanF * y;

        /// The material's diffuse factor in linear space (1 = none known).
        internal static float DiffuseFactorOf(Material m)
        {
            if (m == null) return 1f;
            try
            {
                if (m.HasProperty("_DefVals")) { Vector4 v = m.GetVector("_DefVals"); return Linear(DefValsFd(v.x, v.y)); }
                Shader sh = m.shader;
                if (sh != null && sh.name == "Nature/SpeedTreeEFT") return Linear(SpeedTreeFd);
            }
            catch (Exception) { }
            return 1f;
        }

        /// MicroSplat terrain (RtTerrain tiles): 0.779 in gamma.
        internal static float TerrainFd => Linear(TerrainFdGamma);

        /// The row colour with the diffuse factor blended in by the setting (k 0 = unchanged).
        internal static Color ApplyDiffuse(Color c, float fd) => Calibrate(ApplyDiffuse(c, fd, DiffuseK), BounceK);   // + the bounce calibration

        /// The bounce calibration factor (1 = off; unbound = 1).
        internal static float BounceK => BounceCalibration != null ? Mathf.Clamp(BounceCalibration.Value, 1f, 1.6f) : 1f;
        /// rho_hit = min(0.9, k x rho) per channel; k <= 1 returns c unchanged (bit for bit).
        internal static Color Calibrate(Color c, float k)
        {
            if (!(k > 1f)) return c;
            return new Color(Mathf.Min(BounceCap, c.r * k), Mathf.Min(BounceCap, c.g * k), Mathf.Min(BounceCap, c.b * k), c.a);
        }
        internal static Color ApplyDiffuse(Color c, float fd, float k)
        {
            if (k <= 0f || fd >= 1f || float.IsNaN(fd)) return c;
            float f = Mathf.Lerp(1f, Mathf.Clamp01(fd), Mathf.Clamp01(k));
            return new Color(c.r * f, c.g * f, c.b * f, c.a);
        }

        internal static string DiffuseCensus(int slots, Func<int, Color> colour, Func<int, float> fd)
        {
            double a0 = 0, a1 = 0; int n = 0, withFd = 0;
            for (int i = 0; i < slots; i++)
            {
                Color c = colour(i); float f = fd(i);
                if (float.IsNaN(c.r)) continue;
                n++;
                if (f < 1f) withFd++;
                a0 += (c.r + c.g + c.b) / 3.0;
                a1 += (c.r + c.g + c.b) / 3.0 * Mathf.Clamp01(f);
            }
            return "[materials] game diffuse factor: " + withFd + " of " + n + " slots have one; mean linear albedo " + (n > 0 ? a0 / n : 0).ToString("F3")
                   + " at factor 0 -> " + (n > 0 ? a1 / n : 0).ToString("F3") + " at factor 1; setting " + DiffuseK.ToString("F2") + " (\"Game diffuse factor at hits\")";
        }

        // ------------------------------------------------------------------ 2. the spec table

        /// What a material contributes to the spec table (cells of the albedo table + scalars). null = no row.
        internal sealed class Inputs
        {
            internal int SmoothCell = -1, MaskCell = -1;   // smoothness map (r), F0 mask (a)
            internal float Specularness = 1f, Glossness = 1f, Fs = 0.8f;
            internal Color SpecColor = Color.white;        // gamma, as the material holds it
        }

        /// The spec inputs of a material: shaders that declare _SpecMap, _Specularness, _Glossness and _SpecColor (the SMap family).
        internal static Inputs InputsOf(Material m, int factsRow, Func<Material, string, int> cell)
        {
            if (m == null || cell == null) return null;
            try
            {
                if (!(m.HasProperty("_SpecMap") && m.HasProperty("_Specularness") && m.HasProperty("_Glossness") && m.HasProperty("_SpecColor"))) return null;
                bool swapped = factsRow >= 0 && RtMatFacts.AlbedoTex(factsRow) == "_SpecMap";   // e1876: albedo in _SpecMap, roles swapped
                var i = new Inputs
                {
                    SmoothCell = cell(m, swapped ? "_MainTex" : "_SpecMap"),
                    MaskCell = cell(m, swapped ? "_SpecMap" : "_MainTex"),
                    Specularness = m.GetFloat("_Specularness"),
                    Glossness = m.GetFloat("_Glossness"),
                    SpecColor = m.GetColor("_SpecColor"),
                };
                Vector4 sv = m.HasProperty("_SpecVals") ? m.GetVector("_SpecVals") : new Vector4(SpecValsX, SpecValsY, 0f, 0f);
                i.Fs = Fs(sv.x, sv.y);
                return i;
            }
            catch (Exception) { return null; }
        }

        /// fs = 0.5 x (_SpecVals.x + _SpecVals.y x f) at the mean f 0.25.
        internal static float Fs(float x, float y) => 0.5f * (x + y * MeanF);

        /// The spec row from the means: smoothness = smoothR x _Specularness, F0 = (maskA x _Glossness x fs x _SpecColor)^2.2.
        /// A missing map reads white (Unity's default texture for these properties). Returns false when the row adds nothing.
        internal static bool Row(float smoothR, float maskA, Inputs i, out Color f0Linear, out float smoothness)
        {
            smoothness = Mathf.Clamp01(smoothR * i.Specularness);
            float k = maskA * i.Glossness * i.Fs;
            f0Linear = new Color(Linear(k * i.SpecColor.r), Linear(k * i.SpecColor.g), Linear(k * i.SpecColor.b), 1f);
            return f0Linear.r > 0f || f0Linear.g > 0f || f0Linear.b > 0f;
        }

        /// The row of an albedo slot (RtAlbedo means must be in). false = no row.
        internal static bool RowOfSlot(int slot, out RtMaterialSpecDesc d)
        {
            d = default(RtMaterialSpecDesc);
            Inputs i = RtAlbedo.SpecOf(slot);
            if (i == null) return false;
            float r = RtAlbedo.RawMean(i.SmoothCell, out Color sc) ? sc.r : 1f;
            float a = RtAlbedo.RawMean(i.MaskCell, out Color mc) ? mc.a : 1f;
            if (!Row(r, a, i, out Color f0, out float sm)) return false;
            d = new RtMaterialSpecDesc { f0r = f0.r, f0g = f0.g, f0b = f0.b, smoothness = sm };
            return true;
        }

        // scene read: (local row, slot) pairs, then the global rows once RtSceneAddMaterials returned (RtScene.Spec.cs)
        private static readonly List<RtMaterialSpecDesc> _rows = new List<RtMaterialSpecDesc>();
        internal static int RowsSent, RowsLast, Rc = int.MinValue;
        private static double _f0Sum, _smSum;

        internal static void OnRow(int localRow, int slot)
        {
            if (!RowOfSlot(slot, out RtMaterialSpecDesc d)) return;
            d.materialRow = localRow;
            _rows.Add(d);
            _f0Sum += Mathf.Max(d.f0r, Mathf.Max(d.f0g, d.f0b)); _smSum += d.smoothness;
        }

        internal static void OnRowsAdded(int firstRow)
        {
            try
            {
                int n = _rows.Count;
                RowsLast = n;
                if (n == 0 || firstRow < 0) { Rc = 0; return; }
                var a = new RtMaterialSpecDesc[n];
                for (int i = 0; i < n; i++) { var d = _rows[i]; d.materialRow += firstRow; a[i] = d; }
                Rc = Available ? RtNative.SceneSetMaterialSpec(a, n) : 1;
                if (Rc == 0) RowsSent += n;
                RtModule.Log("[spec] material gloss table: " + n + " material rows from the game's SMap values (mean max F0 " + (_f0Sum / n).ToString("F3")
                             + " linear, mean smoothness " + (_smSum / n).ToString("F3") + "), " + (Rc == 0 ? "sent" : Rc == 1 ? "not sent (DLL without material-spec)" : "refused, rc " + Rc)
                             + "; \"Material gloss from the game\" " + (Gloss != null && Gloss.Value ? "on" : "off"));
            }
            catch (Exception e) { RtModule.Log("[spec] spec rows not sent: " + e.Message); }
            finally { _rows.Clear(); _f0Sum = _smSum = 0; ApplyFrameBit(); }
        }

        internal static void BeginRead() { _rows.Clear(); _f0Sum = _smSum = 0; }
    }
}
