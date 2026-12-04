// RtAmbient.cs - the game's sky SH for ray tracing, and the game's diffuse sky term switched off around the cameras ray tracing
// draws.
//
// The sky SH: AmbientLight.SetSH writes seven shader globals (_SHAr/g/b, _SHBr/g/b, _SHC) once per frame. A Harmony postfix
// on it keeps the same seven vectors in Sh (the GI's sky / miss term). Without the hook (or without a recent call) they are
// read back from the globals.
//
// The diffuse sky term: AmbientLight's "Custom Ambient" pass (AfterLighting) adds SH(N) x albedo, which our GI replaces. The
// globals must stay (forward shaders read them later in the frame), so the seven values are written as zero onto the pass's
// own material between a ray-traced camera's OnPreRender and OnPostRender (a material value wins over a global of the same
// name), and the game's current globals are put back afterwards. A material cannot "forget" a value once set, so a material
// we ever wrote is kept equal to the globals from then on (the SetSH postfix, or Tick without it).
//
// Sources: the AmbientLight objects whose material we write (at most MaxSources): the instance SetSH runs on, the camera's own
// component, and while none is known a rate-limited scene search. Each source has at most one recorded material: the game
// makes a new one each time it re-initialises the light (every OnEnable) and stops drawing the old one, which is then dropped.
// Main thread only. No allocation on a steady frame.
//
// 1.4: the game's leftover sky ambient. Two more sky terms are not
// covered by the zeroing above: AmbientHighlight ("Ambient Highlight" buffer, AfterLighting, FPS camera only, recorded one frame
// ahead in OnRenderObject) adds SH(N) x albedo x _HighlightMultiplier with its own SH (ToDController feeds it), and the material
// shaders add Unity's ambient probe (unity_SH*) into the emission target at G-buffer time. With "Remove leftover game sky
// ambient" on, a prefix on AmbientHighlight.UpdateAmbientBuffer records the highlight with min = max = 0 (multiplier 0: the
// pass adds nothing) while ray-traced GI draws on the FPS camera; a finalizer puts the game's values back at once. Unity's
// probe term is only measured (LeftoverLine, once per map in the log): zeroing it per camera would also darken every forward
// and transparent draw of that camera. Install also hooks the sun steps (RtSunSteps, RtFrame.cs) with the same Harmony.
//
// 1.5: the game's sky SH carries a fake ground-bounce lobe (EFT.Weather.ToDController's SH job:
// AddDirLightMT along normalize(-sun + down) with the sun colour x BounceHarmonicIntensity x max(1 - 1.3 (cloud + fog), 0)).
// Our GI already traces real bounce, so a ray that escapes downward (map edges, slopes, high ground) should not also get the fake
// one. The job's "SH without top" holds the same lobe plus an ambient term that touches only coefficient 0, all scaled by the same
// (1 - HarmonicsDaylight) factor as the full SH: its coefficients 1..8 ARE the lobe's, and the lobe's coefficient 0 is 0.5 x |L1|
// per channel (a directional light in AddDirLightMT's normalisation: c0 / |c1..c3| = (0.2820948 fC0) / (0.48860252 fC1) = 0.5).
// The SetSH postfix splits it off when the argument is that job's full SH (any other caller: no split) and keeps both: Sh stays
// the game's SH for every reader (materials, glow calibration, diagnostics); SkySh is what the GI constants take (RtCamera /
// RtScopeCamera): Sh, or Sh without the lobe while "GI sky without the fake ground bounce" is on. One SH reaches the
// native side, so with the setting on the composite's game-match reference and its far fade (beyond the GI distance) lose the
// lobe too: default off until the native side takes a second SH for the misses only. The lobe's size is
// logged once per map ([ambient] ground-bounce line) either way.
using System;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtAmbient
    {
        /// <summary>This frame's sky SH as the 7 shader vectors in the game's order and packing (_SHAr _SHAg _SHAb _SHBr _SHBg
        /// _SHBb _SHC). Read by RtCamera / RtScopeCamera (frame constants), RtGlow (calibration) and RtDiag. Never reallocated.</summary>
        internal static readonly Vector4[] Sh = new Vector4[7];
        /// <summary>Time.frameCount of the last SetSH seen by the hook (-1 = none yet). RtDiag, RtHideout.</summary>
        internal static int SetShFrame = -1;
        /// <summary>SetSH calls seen this session. RtDiag.</summary>
        internal static long SetShCalls;
        /// <summary>Sh last came from reading the game's globals back (no recent SetSH). RtDiag.</summary>
        internal static bool ShFromGlobals;
        /// <summary>The SetSH hook is installed. RtDiag.</summary>
        internal static bool Patched => _hooked;

        // ---- the sky SH for the GI constants (header)
        /// <summary>The sky SH the GI constants take (RtCamera / RtScopeCamera): Sh, or Sh without the game's ground-bounce lobe
        /// while "GI sky without the fake ground bounce" is on and this frame's SH came from the game's TOD job.</summary>
        internal static Vector4[] SkySh => _skyFix ? _miss : Sh;
        internal static ConfigEntry<bool> SkyWithoutBounce;
        /// SetSH calls whose SH was the TOD job's (split possible) / not (another caller). RtDiag.
        internal static long BounceSplits, BounceForeign;
        private static readonly Vector4[] _miss = new Vector4[7], _lobeV = new Vector4[7];
        private static readonly float[] _full = new float[27], _wot = new float[27], _missF = new float[27], _lobeF = new float[27];
        private static bool _skyFix, _bounceLogged;
        private static string _bounceMap;

        /// <summary>Section "RT: 10. Camera and light" (called from RtConfig.Bind).</summary>
        internal static void BindLook(ConfigFile c)
        {
            SkyWithoutBounce = c.Bind(WeatherLook.Section, "GI sky without the fake ground bounce", false, new ConfigDescription(
                "The game adds a fake 'light bouncing up from the ground' term to its sky light. Ray-traced bounce light already brings the " +
                "real one. On: rays that leave the scene downward (map edges, slopes) no longer get the fake term. For now this also removes " +
                "it from the 'Match the game's brightness' reference and from the far distance, so it stays off by default. No cost.", null,
                new Redstone.ConfigurationManagerAttributes { Order = 70 }));
        }

        /// <summary>Pure (offline test): the game's ground-bounce lobe from the TOD job's two SHs (27 floats each, channel-major
        /// [channel x 9 + coefficient], as SphericalHarmonicsL2 stores them): lobe coefficients 1..8 = the "without top" SH's,
        /// coefficient 0 = 0.5 x |L1| per channel; miss = full - lobe. False (outputs untouched) when an array is short.</summary>
        internal static bool SplitBounce(float[] full, float[] withoutTop, float[] miss, float[] lobe)
        {
            if (full == null || withoutTop == null || miss == null || lobe == null || full.Length < 27 || withoutTop.Length < 27 || miss.Length < 27 || lobe.Length < 27) return false;
            for (int c = 0; c < 3; c++)
            {
                int o = c * 9;
                float l1 = (float)Math.Sqrt(withoutTop[o + 1] * withoutTop[o + 1] + withoutTop[o + 2] * withoutTop[o + 2] + withoutTop[o + 3] * withoutTop[o + 3]);
                lobe[o] = 0.5f * l1;
                for (int k = 1; k < 9; k++) lobe[o + k] = withoutTop[o + k];
                for (int k = 0; k < 9; k++) miss[o + k] = full[o + k] - lobe[o + k];
            }
            return true;
        }

        /// <summary>Pure: ToVectors for 27 channel-major floats (same packing as the SphericalHarmonicsL2 overload).</summary>
        internal static void ToVectorsF(float[] f, Vector4[] into)
        {
            for (int i = 0; i < 3; i++)
            {
                int o = i * 9;
                into[i] = new Vector4(f[o + 3], f[o + 1], f[o + 2], f[o] - f[o + 6]);
                into[3 + i] = new Vector4(f[o + 4], f[o + 5], f[o + 6] * 3f, f[o + 7]);
            }
            into[6] = new Vector4(f[8], f[17], f[26], 1f);
        }

        private static void ToFloats(SphericalHarmonicsL2 sh, float[] into)
        {
            for (int c = 0; c < 3; c++) for (int k = 0; k < 9; k++) into[c * 9 + k] = sh[c, k];
        }

        // From the SetSH postfix: split the lobe off when sh is the TOD job's full SH (ToDController.Update completed that job
        // right before its SetSH call, so the static container holds the matching pair). Never throws.
        private static void BounceSplit(SphericalHarmonicsL2 sh)
        {
            _skyFix = false;
            try
            {
                EFT.Weather.ToDController.SphericalHarmonicsContainer box = EFT.Weather.ToDController._sphericalHarmonicsContainer;
                ToFloats(sh, _full);
                ToFloats(box.FullSH, _wot);
                for (int i = 0; i < 27; i++) if (_full[i] != _wot[i]) { BounceForeign++; return; }   // not the TOD job's SH
                ToFloats(box.SHWithoutTop, _wot);
                if (!SplitBounce(_full, _wot, _missF, _lobeF)) return;
                BounceSplits++;
                ToVectorsF(_missF, _miss);
                _skyFix = RtFrame.B(SkyWithoutBounce, false);
                string map = RtScene.Map;
                if (!_bounceLogged || !string.Equals(map, _bounceMap, StringComparison.Ordinal)) { _bounceLogged = true; _bounceMap = map; LogBounce(); }
            }
            catch (Exception) { _skyFix = false; }
        }

        private static void LogBounce()
        {
            try
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                ToVectorsF(_lobeF, _lobeV);
                Vector3 lDown = DownOf(_lobeV), lUp = UpOf(_lobeV), fDown = DownOf(Sh), fUp = UpOf(Sh);
                // the lobe's direction (toward the light it stands for) from its luminance-weighted L1: (c3, c1, c2) = (x, y, z)
                Vector3 d = new Vector3(0.2126f * _lobeF[3] + 0.7152f * _lobeF[12] + 0.0722f * _lobeF[21],
                                        0.2126f * _lobeF[1] + 0.7152f * _lobeF[10] + 0.0722f * _lobeF[19],
                                        0.2126f * _lobeF[2] + 0.7152f * _lobeF[11] + 0.0722f * _lobeF[20]);
                d = d.sqrMagnitude > 1e-20f ? d.normalized : Vector3.zero;
                float yD = 0.2126f * lDown.x + 0.7152f * lDown.y + 0.0722f * lDown.z, yFD = 0.2126f * fDown.x + 0.7152f * fDown.y + 0.0722f * fDown.z;
                float yU = 0.2126f * lUp.x + 0.7152f * lUp.y + 0.0722f * lUp.z, yFU = 0.2126f * fUp.x + 0.7152f * fUp.y + 0.0722f * fUp.z;
                RtModule.Log("[ambient] the game's ground-bounce lobe in the sky SH (map " + (_bounceMap ?? "-") + "): from (" + d.x.ToString("0.00", inv) + ", " + d.y.ToString("0.00", inv) + ", "
                             + d.z.ToString("0.00", inv) + "), facing down it gives (" + lDown.x.ToString("0.####", inv) + ", " + lDown.y.ToString("0.####", inv) + ", " + lDown.z.ToString("0.####", inv)
                             + ") = " + (yFD > 1e-6f ? (100f * yD / yFD).ToString("0", inv) : "-") + " % of the SH's down value, facing up "
                             + (yFU > 1e-6f ? (100f * yU / yFU).ToString("0", inv) : "-") + " %; 'GI sky without the fake ground bounce' " + (RtFrame.B(SkyWithoutBounce, false) ? "on (GI misses take the SH without it)" : "off"));
            }
            catch (Exception) { }
        }

        private const int MaxSources = 8;
        private const int StaleFrames = 2;           // older SetSH than this: read the globals instead

        private static bool _hooked;
        private static AccessTools.FieldRef<AmbientLight, Material> _passMaterial;
        private static int[] _shProp;                // the seven property ids in Sh's order (built on first use)
        private static readonly Vector4[] _scratch = new Vector4[7];

        private static readonly AmbientLight[] _src = new AmbientLight[MaxSources];
        private static readonly Material[] _written = new Material[MaxSources];   // per source: the material we wrote (null = none)
        private static int _srcCount;
        private static bool _suppressed;
        private static Camera _askedCam;              // camera of the previous Suppress (its component lookup is not repeated)
        // Whole-scene search only while no source is known: 3 tries, 30 s apart, keyed on the FPS camera (so a new raid's
        // camera gets new tries, and the scope camera alternating with the FPS camera does not reset the count).
        private static readonly SearchGate SceneSearch = new SearchGate(3, 30f);
        private static bool _toldShader, _toldStuck;

        /// <summary>RtModule start: null when ready, else the reason the ray-tracing module must stay off.</summary>
        internal static string Install(Harmony h, Action<string> warn)
        {
            try
            {
                var f = AccessTools.Field(typeof(AmbientLight), "_screenAmbientMaterial");
                if (f == null || f.FieldType != typeof(Material)) throw new MissingFieldException("AmbientLight", "_screenAmbientMaterial");
                _passMaterial = AccessTools.FieldRefAccess<AmbientLight, Material>(f);
            }
            catch (Exception e)
            {
                return "AmbientLight._screenAmbientMaterial not found in this game version (" + e.Message + ")";
            }

            try
            {
                var target = AccessTools.DeclaredMethod(typeof(AmbientLight), nameof(AmbientLight.SetSH), new[] { typeof(SphericalHarmonicsL2) });
                if (target == null) throw new MissingMethodException("AmbientLight", "SetSH(SphericalHarmonicsL2)");
                h.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(RtAmbient), nameof(AfterSetSh))));
                _hooked = true;
                RtModule.Log("[ambient] SetSH hook installed: the sky SH comes from the game's own call");
            }
            catch (Exception e)
            {
                _hooked = false;
                warn?.Invoke("[ambient] SetSH hook not installed (" + e.Message + "): the sky SH is read from the shader globals instead");
            }
            InstallLeftover(h, warn);           // 1.4: AmbientHighlight prefix + finalizer (never throws)
            RtSunSteps.Install(h, warn);        // 1.4: TOD_Sky.UpdateCelestials prefix + postfix (never throws)
            return null;
        }

        /// <summary>The game's packing of an L2 SH into the seven shader vectors (AmbientLight.SetSH): per channel i,
        /// A = (c3, c1, c2, c0 - c6), B = (c4, c5, 3 c6, c7); C = the three c8 with w = 1.</summary>
        internal static void ToVectors(SphericalHarmonicsL2 sh, Vector4[] into)
        {
            for (int i = 0; i < 3; i++)
            {
                into[i] = new Vector4(sh[i, 3], sh[i, 1], sh[i, 2], sh[i, 0] - sh[i, 6]);
                into[3 + i] = new Vector4(sh[i, 4], sh[i, 5], sh[i, 6] * 3f, sh[i, 7]);
            }
            into[6] = new Vector4(sh[0, 8], sh[1, 8], sh[2, 8], 1f);
        }

        // Postfix on AmbientLight.SetSH (main thread, the game's call). Never throws.
        private static void AfterSetSh(AmbientLight __instance, SphericalHarmonicsL2 sh)
        {
            try
            {
                ToVectors(sh, Sh);
                SetShFrame = Time.frameCount;
                SetShCalls++;
                ShFromGlobals = false;
                AddSource(__instance);
                if (!_suppressed) WriteAll(Sh);   // the materials we ever wrote stay equal to the new globals
                BounceSplit(sh);                  // SkySh
            }
            catch (Exception) { }
        }

        /// <summary>Any non-zero SH term (the constant 1 in _SHC.w does not count). RtDiag, RtHideout.</summary>
        internal static bool ShNonZero()
        {
            const float Eps = 1e-6f;
            for (int i = 0; i < Sh.Length; i++)
            {
                Vector4 v = Sh[i];
                if (Math.Abs(v.x) > Eps || Math.Abs(v.y) > Eps || Math.Abs(v.z) > Eps) return true;
                if (i < 6 && Math.Abs(v.w) > Eps) return true;
            }
            return false;
        }

        /// <summary>Largest absolute difference between Sh and the game's global SH vectors right now. RtDiag, a few times a minute.</summary>
        internal static float GlobalsDiff()
        {
            ReadGlobals(_scratch);
            float d = 0f;
            for (int i = 0; i < 7; i++)
            {
                Vector4 a = Sh[i], b = _scratch[i];
                d = Math.Max(d, Math.Max(Math.Max(Math.Abs(a.x - b.x), Math.Abs(a.y - b.y)), Math.Max(Math.Abs(a.z - b.z), Math.Abs(a.w - b.w))));
            }
            return d;
        }

        /// <summary>From the OnPreRender of a camera ray tracing draws: the game's diffuse sky term off for this camera's
        /// lighting. Never throws.</summary>
        internal static void Suppress(Camera cam)
        {
            try
            {
                if (!_hooked || SetShFrame < Time.frameCount - StaleFrames)
                {
                    ReadGlobals(Sh);
                    ShFromGlobals = true;
                    _skyFix = false;   // no TOD job pair to split: SkySh = Sh
                }
                FindSources(cam);

                bool any = false;
                Material first = null;
                for (int i = 0; i < _srcCount; i++)
                {
                    Material m = _passMaterial(_src[i]);   // every time: the game replaces it when it re-initialises the light
                    if (!ReferenceEquals(m, _written[i])) _written[i] = null;   // the old one is no longer drawn: forget it
                    if (m == null) continue;
                    ClearSky(m);
                    _written[i] = m;
                    if (!any) first = m;
                    any = true;
                }
                if (!any) return;
                _suppressed = true;
                if (!_toldShader)
                {
                    _toldShader = true;
                    RtModule.Log("[ambient] the diffuse sky term of " + (first.shader != null ? first.shader.name : "?")
                                 + " is switched off around ray-traced cameras (its specular and reflection terms stay)");
                }
            }
            catch (Exception e) { RtModule.Fault("ambient zeroing", e); }
        }

        /// <summary>From that camera's OnPostRender and every off path: the game's diffuse sky term back. Never throws; a no-op
        /// when nothing is suppressed.</summary>
        internal static void Release()
        {
            if (!_suppressed) return;
            _suppressed = false;
            try
            {
                // the globals, not Sh: they are exactly what the pass reads without a material value
                ReadGlobals(_scratch);
                WriteAll(_scratch);
            }
            catch (Exception e) { RtModule.Log("[ambient] restoring the game's sky term failed: " + e.Message); }
        }

        /// <summary>RtModule.Update, once per frame before anything renders. Never throws.</summary>
        internal static void Tick()
        {
            try
            {
                if (_suppressed)
                {
                    if (!_toldStuck)
                    {
                        _toldStuck = true;
                        RtModule.Log("[ambient] a camera's sky-term suppression was not released after the camera (skipped render?): released now");
                    }
                    Release();
                }
                else if (!_hooked && _srcCount > 0)
                {
                    // without the hook nothing else keeps the written materials equal to the globals
                    ReadGlobals(_scratch);
                    WriteAll(_scratch);
                }
            }
            catch (Exception) { }
        }

        // ---------------------------------------------------------------------------------------------------- 1.4: leftover sky ambient
        internal static ConfigEntry<bool> RemoveLeftover;
        /// AmbientHighlight objects seen recording (this session) and highlight recordings made with multiplier 0. RtDiag.
        internal static int HighlightSeen;
        internal static long HighlightZeroed;
        internal static string HighlightInfo = "";    // the last seen object's settings (built once per object)
        private static bool _hlHooked;
        private static AmbientHighlight _hlLast;
        private static AmbientHighlight.HighlightSettings[] _hlSet;   // the array zeroed in the running call (null = none)
        private static float[] _hlMin = new float[4], _hlMax = new float[4];
        private static int _hlN;

        private static void InstallLeftover(Harmony h, Action<string> warn)
        {
            try
            {
                var target = AccessTools.DeclaredMethod(typeof(AmbientHighlight), nameof(AmbientHighlight.UpdateAmbientBuffer), new[] { typeof(CommandBuffer), typeof(Camera) });
                if (target == null) throw new MissingMethodException("AmbientHighlight", "UpdateAmbientBuffer(CommandBuffer, Camera)");
                h.Patch(target, prefix: new HarmonyMethod(AccessTools.Method(typeof(RtAmbient), nameof(HighlightPrefix))),
                                finalizer: new HarmonyMethod(AccessTools.Method(typeof(RtAmbient), nameof(HighlightFinalizer))));
                _hlHooked = true;
            }
            catch (Exception e) { _hlHooked = false; warn?.Invoke("[ambient] AmbientHighlight hook not installed (" + e.Message + "): its sky glow stays under ray tracing"); }
        }

        // Prefix on AmbientHighlight.UpdateAmbientBuffer (main thread, the FPS camera's OnRenderObject). Never throws.
        private static void HighlightPrefix(AmbientHighlight __instance, Camera currentCamera)
        {
            try
            {
                AmbientHighlight.HighlightSettings[] set = __instance._highlightSettings;
                if (!ReferenceEquals(__instance, _hlLast)) { _hlLast = __instance; HighlightSeen++; DescribeHighlight(__instance, set); }
                if (set == null || set.Length == 0 || !RtFrame.B(RemoveLeftover, false)) return;
                if (!RtFrame.Drawing || !ReferenceEquals(currentCamera, RtFrame.FpsCam) || !RtFrame.B(RtConfig.Gi, true) || RtCalibMaps.Current.KeepGameAmbient) return;
                if (_hlMin.Length < set.Length) { _hlMin = new float[set.Length]; _hlMax = new float[set.Length]; }   // rare (one object, a few rows)
                for (int i = 0; i < set.Length; i++)
                {
                    AmbientHighlight.HighlightSettings x = set[i];
                    if (x == null) continue;
                    _hlMin[i] = x.HighlightMinMultiplier; _hlMax[i] = x.HighlightMaxMultiplier;
                    x.HighlightMinMultiplier = 0f; x.HighlightMaxMultiplier = 0f;
                }
                _hlSet = set; _hlN = set.Length;
                HighlightZeroed++;
            }
            catch (Exception) { }
        }

        // Finalizer: the game's multipliers back right after the recording (also when it threw). Never throws.
        private static void HighlightFinalizer()
        {
            AmbientHighlight.HighlightSettings[] set = _hlSet;
            if (set == null) return;
            _hlSet = null;
            try
            {
                for (int i = 0; i < _hlN && i < set.Length; i++)
                {
                    if (set[i] == null) continue;
                    set[i].HighlightMinMultiplier = _hlMin[i]; set[i].HighlightMaxMultiplier = _hlMax[i];
                }
            }
            catch (Exception) { }
            _hlN = 0;
        }

        private static void DescribeHighlight(AmbientHighlight a, AmbientHighlight.HighlightSettings[] set)
        {
            try
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                string t = "'" + a.name + "': " + (set != null ? set.Length : 0) + " setting(s)";
                if (set != null)
                    for (int i = 0; i < set.Length && i < 4; i++)
                        if (set[i] != null) t += (i == 0 ? " (" : ", ") + "multiplier " + set[i].HighlightMinMultiplier.ToString("0.##", inv) + ".." + set[i].HighlightMaxMultiplier.ToString("0.##", inv)
                                                 + " on " + set[i].StencilTypeToUse + (i == set.Length - 1 || i == 3 ? ")" : "");
                HighlightInfo = t;
                RtModule.Log("[ambient] the game's AmbientHighlight draws on the FPS camera: " + t + "; 'Remove leftover game sky ambient' "
                             + (RtFrame.B(RemoveLeftover, false) ? "on (multiplier 0 while ray-traced bounce light draws)" : "off"));
            }
            catch (Exception) { }
        }

        /// <summary>Once per map (RtDiag, first RT frame): the game's sky terms that the GI does not replace, logged to measure them:
        /// Unity's ambient (mode, intensity, ambient probe irradiance up / down: what the material shaders' own unity_SH* term adds),
        /// light probes, the global unity_SHAr, and the AmbientHighlight objects seen so far. Allocates (log line only).</summary>
        internal static string LeftoverLine()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder(512);
            sb.Append("[ambient] leftover sky terms: ");
            try
            {
                sb.Append("Unity ambient ").Append(RenderSettings.ambientMode).Append(" intensity ").Append(RenderSettings.ambientIntensity.ToString("0.###", inv));
                var v = new Vector4[7];
                ToVectors(RenderSettings.ambientProbe, v);
                sb.Append(", probe irradiance up ").Append(Rgb(UpOf(v), inv)).Append(" down ").Append(Rgb(DownOf(v), inv));
                LightProbes lp = LightmapSettings.lightProbes;
                sb.Append(", light probes ").Append(lp != null ? lp.count : 0);
                Vector4 g = Shader.GetGlobalVector("unity_SHAr");
                sb.Append(", global unity_SHAr (").Append(g.x.ToString("0.####", inv)).Append(", ").Append(g.y.ToString("0.####", inv)).Append(", ")
                  .Append(g.z.ToString("0.####", inv)).Append(", ").Append(g.w.ToString("0.####", inv)).Append(')');
            }
            catch (Exception e) { sb.Append("(read failed: ").Append(e.GetType().Name).Append(')'); }
            sb.Append("; AmbientHighlight ").Append(!_hlHooked ? "not hooked" : HighlightSeen == 0 ? "not drawn so far" : "drawn by " + HighlightSeen + " object(s), last " + HighlightInfo)
              .Append(", recorded with multiplier 0 ").Append(HighlightZeroed).Append(" time(s)")
              .Append("; 'Remove leftover game sky ambient' ").Append(RtFrame.B(RemoveLeftover, false) ? "on" : "off");
            return sb.ToString();
        }

        /// Irradiance-like SH value up (+Y) / down (-Y) from the seven vectors (as RtDiag): pure.
        internal static Vector3 UpOf(Vector4[] v) => new Vector3(v[0].y + v[0].w - v[6].x, v[1].y + v[1].w - v[6].y, v[2].y + v[2].w - v[6].z);
        internal static Vector3 DownOf(Vector4[] v) => new Vector3(v[0].w - v[0].y - v[6].x, v[1].w - v[1].y - v[6].y, v[2].w - v[2].y - v[6].z);
        private static string Rgb(Vector3 c, System.Globalization.CultureInfo inv) =>
            "(" + c.x.ToString("0.###", inv) + ", " + c.y.ToString("0.###", inv) + ", " + c.z.ToString("0.###", inv) + ")";

        // ------------------------------------------------------------------------------------------------ helpers
        private static int[] ShProps()
        {
            if (_shProp != null) return _shProp;
            var p = new int[7];
            const string Channels = "rgb";
            for (int i = 0; i < 3; i++)
            {
                p[i] = Shader.PropertyToID("_SHA" + Channels[i]);
                p[3 + i] = Shader.PropertyToID("_SHB" + Channels[i]);
            }
            p[6] = Shader.PropertyToID("_SHC");
            return _shProp = p;
        }

        private static void ReadGlobals(Vector4[] into)
        {
            int[] p = ShProps();
            for (int i = 0; i < 7; i++) into[i] = Shader.GetGlobalVector(p[i]);
        }

        private static void ClearSky(Material m)
        {
            int[] p = ShProps();
            for (int i = 0; i < 7; i++) m.SetVector(p[i], Vector4.zero);
        }

        // The seven values onto every recorded material that still exists.
        private static void WriteAll(Vector4[] v)
        {
            int[] p = null;
            for (int s = 0; s < _srcCount; s++)
            {
                Material m = _written[s];
                if (ReferenceEquals(m, null)) continue;
                if (m == null) { _written[s] = null; continue; }   // destroyed
                if (p == null) p = ShProps();
                for (int i = 0; i < 7; i++) m.SetVector(p[i], v[i]);
            }
        }

        private static void FindSources(Camera cam)
        {
            DropDead();
            if (cam != null && !ReferenceEquals(cam, _askedCam))
            {
                _askedCam = cam;
                AddSource(cam.GetComponent<AmbientLight>());
            }
            if (_srcCount == 0) AddSource(RtLamps.MapAmbient);   // 1.4: the scene read's census first (no search)
            if (_srcCount > 0 || !SceneSearch.Allow(RtFrame.Cam != null ? RtFrame.Cam : cam, Time.unscaledTime)) return;
            long h = RtHitch.Begin();
            AmbientLight[] all = UnityEngine.Object.FindObjectsOfType<AmbientLight>();
            RtHitch.End(h, "search.ambient");
            for (int i = 0; i < all.Length; i++) AddSource(all[i]);
        }

        private static void AddSource(AmbientLight a)
        {
            if (a == null) return;
            for (int i = 0; i < _srcCount; i++) if (ReferenceEquals(_src[i], a)) return;
            if (_srcCount == MaxSources) DropDead();
            if (_srcCount == MaxSources) return;
            _src[_srcCount] = a;
            _written[_srcCount] = null;
            _srcCount++;
        }

        // Destroyed sources leave the set (their materials are no longer drawn); the set stays packed.
        private static void DropDead()
        {
            int k = 0;
            for (int i = 0; i < _srcCount; i++)
            {
                if (_src[i] == null) continue;
                _src[k] = _src[i];
                _written[k] = _written[i];
                k++;
            }
            for (int i = k; i < _srcCount; i++) { _src[i] = null; _written[i] = null; }
            _srcCount = k;
        }
    }
}
