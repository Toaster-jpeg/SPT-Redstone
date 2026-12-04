// RtGlow.cs - glowing surfaces (screens, exit signs, chemlights, neon, lamp faces) as light sources and as glow in ray-traced
// reflections. Everything here needs a ToastRT.dll that announces "emissive-surfaces"; without it nothing is gathered, no
// glow row is sent and RtSceneSetEmission is never called.
//
// Scene read (RtScene.Glow.cs hooks, behind the loading screen):
//   - every MeshRenderer the read visits (before the scene filter, so small chemlights count too) is checked for materials of
//     the emissive shader family ("Emissive" in the shader name, or Standard with _EMISSION). Per material: the colour
//     (_EmissiveColor for the game's "p0/" shaders, _EmissionColor for Standard), _EmissionVisibility, _EmissionPower and the
//     emission map, which joins the albedo blit as an 8x8 cell (RtAlbedo): mean colour and lit fraction (texels above 0.25 x
//     the brightest texel);
//   - per renderer and emissive material a candidate: its oriented box (the submesh's local bounds x localToWorld) and a hint
//     for the glowing side (area-weighted face normal of a readable mesh, else the side of the mesh the glowing submesh sits on);
//   - renderers whose emission the game drives at run time (LampController / ControlledLampGroup emission, EmissionFlicker)
//     get material rows of their own, so their switch state and flicker reach the reflections per renderer;
//   - the material rows of emissive materials are noted (global row = the index RtSceneAddMaterials returned + offset).
// Gather (RtLamps, after READY, sliced): classes in this order: dim (strength below 0.02), atlas (lit fraction below 0.25:
//   palette and poster atlases, garland bulbs: nothing), covered (the fixture's own controller has a gathered light, or a
//   gathered Light / AreaLight / TubeLight lies inside the bounds grown by max(0.5 m, 0.5 x the largest size): reflections
//   only), facade (larger than 6 m: reflections only), emitter. Emitters become one-sided rect lamp rows (bounce, as the 1.0
//   emissive fixtures) on the box's two largest axes at the glowing face; when the side is unknown two rects, the back one at
//   0.25 weight. L_e (gamma) = colour x visibility x power x map mean x k (k = KCal for the p0 shaders: the head-on factor of
//   their deferred pass; 1 for Standard); linear radiance = GammaToLinear(L_e).
// Emission table (RtSceneSetEmission): every material row of a non-atlas, non-dim emissive material, covered ones too
//   (RT_EMIS_NO_GI), emitters flagged RT_EMIS_ROW; resent for driven renderers while a switch ramps and for EmissionFlicker
//   renderers within 30 m (32 at most) every frame; all rows at 0 while "Glowing surfaces in reflections" is off.
// Rows (RtDirect.Fill hook): the emitters near the camera by flux / d^2, admitted with RtDirect.AdmitCore against "Glow: screen
//   budget" and a cap of min("Glow: lights at most", 16 - light-shadow rows), fade 0.3 s, become RT_LIGHTF_EMIT_ADD rows after
//   the light-shadow rows in the exact block (the row budget trims them first). Cut-off R = clamp(1.5 d0, 0.5, 12) m with
//   E(d0) = 0.003; colour = linear radiance x "Glow light strength"; 4 shadow points for rects above 0.25 m^2 when the cap is 8
//   or more (High, Max).
// Calibration: once per raid up to 8 visible emitters are read back from the frame's colour copy (1 pixel each, async, with
//   the depth at both row orders to find the pixel), the albedo x ambient estimate subtracted, and displayed / predicted is
//   logged ("[emit] calibration").
// 1.4: setting "More glowing shaders" (RT: 6. Lamps, default on, read at the scene read): three emissive families
//   without "Emissive" in their name join (read from their deferred passes):
//   - Custom/TextureGlitch (e0042): o3 = lerp(refl, _EmissionMap x _EmissionPower, _EmissionVisibility) x fs: no colour property
//     (white), power _EmissionPower, the p0 head-on factor KCal;
//   - Decal/Ultra Deferred Decal Of God 3000 (+ Dissolve) (e0014): o3 = min(_MainTex, 0.999) x _EmissionColor, blended SrcAlpha:
//     the map is _MainTex, k = 1 (no fs), visibility = _EmissionColor.a (the blend weight). 1.4: only above DecalGlowMin
//     (max channel x alpha 0.45): below it _EmissionColor is the artist's ambient stand-in for the ambient the decal covers (the
//     opaque passes write albedo x SH into o3), not light (3,947 of Customs' 3,953 emitters in a 1.4 test build came from such decals);
//   - Fake Interior/Interior (e0019): o3 = fs x interior x (_EmissionBaseLine + lit room x _EmissionPower x _TODEmissionMultiplier),
//     a room lit with probability _FrequencyEmission: colour _BaseColor, power (1.4: the light only, without the baseline, which
//     is the painted room's look at every hour) = frequency x power x the global _TODEmissionMultiplier at the read
//     (FakeInteriorTODController: 0 by day, 3 at night between 22:00 and 7:00; a raid that crosses that hour keeps the read's value:
//     INFERRED acceptable), map mean 0.5 (the interior cubemap's mean is not read: INFERRED), k = KCal.
//   At most ExtraEmitMax (128) emitters of these families per read get lamp rows; the rest glow in reflections only (class facade).
//   Off ("More glowing shaders" false) = the 1.3 set exactly: the three families are never registered (census line "... off (the
//   1.3 set)"); the "Emissive" / Standard family below is the same either way.
//   p0/Cutout/Bumped Diffuse Emissive (e0072: _EmissionMap x _EmissionColor x fs) was already in the family by its name (1.3 too).
// Pure parts (classes, shape, rows, table rows, budget) are separate from the Unity layer: test/GlowTest.cs, test/Lights14Test.cs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtGlow
    {
        // ============================================================================================ numbers
        internal const float KCal = 0.55f;            // p0 emissive shaders: head-on factor 0.5 x k0 of their deferred pass (default spec values)
        internal const float FadeSeconds = 0.3f, EndBias = 0.05f, E0 = 0.003f, BackWeight = 0.25f;
        internal const float Emit4Area = 0.25f, FacadeSize = 6f, AtlasLit = 0.25f, LitLevel = 0.25f, MinStrength = 0.02f, GrowMin = 0.5f;
        internal const float Reach = 40f, FlickerRange = 30f, MinR = 0.5f, MaxR = 12f;
        internal const int FlickerMax = 32, Emit4MinCap = 8, MaxCand = 32, MaxTracked = 40, CalibSamples = 8;
        internal const uint CookieBase = 0x40000000u;
        internal const int ClassDim = 0, ClassAtlas = 1, ClassCovered = 2, ClassFacade = 3, ClassEmitter = 4;
        internal const int KindOther = 0, KindChem = 1, KindSign = 2, KindScreen = 3;

        internal static ConfigEntry<bool> On, Refl;
        internal static ConfigEntry<float> Strength, Budget;
        internal static ConfigEntry<int> Cap;

        private static int _order;
        private static ConfigDescription D(string text, AcceptableValueBase range = null) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = _order-- });

        /// <summary>Section "RT: 6. Lamps" (RtConfig.Bind, after RtDirect, before the presets: three rows are preset rows).</summary>
        internal static void Bind(ConfigFile c)
        {
            _order = 540;
            On = c.Bind(RtLampsConfig.S6, "Glowing surfaces light the room", true, D(
                "Screens, exit signs, chemlights and other glowing surfaces without a lamp of their own softly light the walls, floors " +
                "and desks in front of them, with real shadows. Set by the Quality preset: off at Low, on from Medium. Small cost, only " +
                "near such surfaces."));
            Strength = c.Bind(RtLampsConfig.S6, "Glow light strength", 0.5f, D(
                "How bright the light from glowing surfaces is: 0 = none, 1 = the full physical amount. 0.5 keeps it subtle.",
                new AcceptableValueRange<float>(0f, 1f)));
            Budget = c.Bind(RtLampsConfig.S6, "Glow: screen budget", 1f, D(
                "How much of the screen the light of glowing surfaces may cover in total, in screens (the cost grows with it). Set by " +
                "the Quality preset: Low 0, Medium 1, High 1.5, Max 2.", new AcceptableValueRange<float>(0f, 8f)));
            Cap = c.Bind(RtLampsConfig.S6, "Glow: lights at most", 4, D(
                "How many glowing surfaces light the room at a time (the strongest and nearest first). From 8 on, large ones get " +
                "softer shadow edges. Set by the Quality preset: Low 0, Medium 4, High 8, Max 16.", new AcceptableValueRange<int>(0, 16)));
            Refl = c.Bind(RtLampsConfig.S6, "Glowing surfaces in reflections", true, D(
                "Lamps, screens and signs glow in ray-traced reflections (puddles, polished floors) as they do in the game's own " +
                "reflections, instead of showing dark. Set by the Quality preset: off at Low, on from Medium. Almost no cost."));
        }

        /// <summary>The DLL announces the feature (RtHost.NativeFeatures).</summary>
        internal static bool Native => RtHost.NativeEmissiveSurfaces;
        /// <summary>Glow rows and the static emitters' bounce rows are wanted now.</summary>
        internal static bool RoomOn => Native && RtFrame.B(On, true) && RtFrame.F(Strength, 0.5f) > 0f;
        internal static bool ReflOn => Native && RtFrame.B(Refl, true);

        // ============================================================================================ pure functions (tests)
        /// <summary>The emissive shader family: "Emissive" in the shader name, or Standard with the _EMISSION keyword.</summary>
        internal static bool IsEmissiveShader(string shader, bool emissionKeyword) =>
            shader != null && (shader.IndexOf("Emissive", StringComparison.Ordinal) >= 0 || (shader == "Standard" && emissionKeyword));

        /// <summary>1.4: the extra emissive families of "More glowing shaders" (0 = none).</summary>
        internal const int FamNone = 0, FamGlitch = 1, FamDecal = 2, FamInterior = 3;
        internal static int ExtraFamily(string shader)
        {
            if (shader == null) return FamNone;
            if (shader == "Custom/TextureGlitch") return FamGlitch;
            if (shader.StartsWith("Decal/Ultra Deferred Decal Of God", StringComparison.Ordinal)) return FamDecal;
            if (shader == "Fake Interior/Interior") return FamInterior;
            return FamNone;
        }

        /// <summary>1.4: Fake Interior's mean emission power as LIGHT: lit-room probability x power x the TOD multiplier. The
        /// baseline term (_EmissionBaseLine, 1.0 on most of the game's materials) is the painted room's own look at every hour (the
        /// room picture is drawn into the lighting target instead of the albedo), not light leaving the window: counted, it made every
        /// fake-interior window a lamp by day. By day (TOD 0) the family is therefore dim; at night lit rooms glow.</summary>
        internal static float InteriorPower(float baseline, float frequency, float power, float tod) =>
            Mathf.Clamp01(frequency) * Mathf.Max(power, 0f) * Mathf.Max(tod, 0f);

        /// <summary>1.4: a Decal Of God material glows only above this effective emission (max channel of _EmissionColor x its
        /// alpha). READ (e0014 + the opaque p0 passes): the opaque deferred passes write albedo x SH ambient into the lighting target
        /// (o3), and the decal blends (SrcAlpha, OneMinusSrcAlpha) o3 = min(_MainTex, 0.999) x _EmissionColor over it, so its
        /// _EmissionColor is the artist's stand-in for the ambient the decal covers: grey, effective 0.36 at most over all 715 game
        /// decal materials (dirt, cracks, drips, road lines, graffiti; Customs 33 materials -> 3,947 "emitters" in a 1.4 test build), while
        /// the light decals start at 0.47 (decal_light_white; zapravka_light 0.82, light gradients 1.0, decal_light_round_red 12.8).
        /// An alpha-0 colour adds nothing at all (the blend weight is 0).</summary>
        internal const float DecalGlowMin = 0.45f;
        internal static float DecalStrength(Color emission) => Mathf.Max(emission.r, Mathf.Max(emission.g, emission.b)) * Mathf.Clamp01(emission.a);
        internal static bool DecalGlows(Color emission) => DecalStrength(emission) >= DecalGlowMin;

        /// <summary>1.4: the extra families (More glowing shaders) give at most this many emitters (lamp rows) per read; the rest
        /// keep their glow in reflections and for the rays (class facade: emission table, no rows), so the lamp table stays at the
        /// 1.3 size whatever a map holds.</summary>
        internal const int ExtraEmitMax = 128;
        internal static int CapExtra(int cls, int fam, int keptSoFar) =>
            fam != FamNone && cls == ClassEmitter && keptSoFar >= ExtraEmitMax ? ClassFacade : cls;

        /// <summary>1.4: k of an extra family: KCal where the deferred pass multiplies the emission by fs (TextureGlitch, Fake
        /// Interior), 1 for the decals.</summary>
        internal static float KCalForFamily(int fam) => fam == FamDecal ? 1f : KCal;

        /// <summary>The game's own shaders ("p0/..."): their emission colour is _EmissiveColor and their deferred pass scales it by a
        /// view-dependent factor (KCal head-on).</summary>
        internal static bool IsP0(string shader) => shader != null && shader.StartsWith("p0/", StringComparison.Ordinal);

        /// <summary>The colour property the shader reads: _EmissiveColor for the p0 family, _EmissionColor otherwise.</summary>
        internal static string ColorProperty(string shader) => IsP0(shader) ? "_EmissiveColor" : "_EmissionColor";

        /// <summary>k of L_e: KCal for the p0 shaders, 1 for Standard (its deferred pass writes the emission as is).</summary>
        internal static float KCalFor(bool p0) => p0 ? KCal : 1f;

        /// <summary>Strength of a material (the dim test): max channel of the colour x visibility x power.</summary>
        internal static float StrengthOf(Color c, float vis, float power) => Mathf.Max(c.r, Mathf.Max(c.g, c.b)) * vis * power;

        /// <summary>L_e in gamma: colour x visibility x power x map mean x k (alpha 1).</summary>
        internal static Color GammaRadiance(Color c, float vis, float power, Color mean, float k)
        {
            float s = vis * power * k;
            return new Color(Mathf.Max(c.r * mean.r * s, 0f), Mathf.Max(c.g * mean.g * s, 0f), Mathf.Max(c.b * mean.b * s, 0f), 1f);
        }

        /// <summary>sRGB decode (the game's GammaToLinearSpace), also above 1.</summary>
        internal static float ToLinear(float g)
        {
            if (!(g > 0f)) return 0f;
            return g <= 0.04045f ? g / 12.92f : (float)Math.Pow((g + 0.055) / 1.055, 2.4);
        }
        internal static Color ToLinear(Color c) => new Color(ToLinear(c.r), ToLinear(c.g), ToLinear(c.b), 1f);
        internal static float Lum(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;

        /// <summary>Mean colour and lit fraction of a cell of `count` texels (rgb triplets): lit = texels whose luminance is above
        /// LitLevel x the brightest texel's (0 for a black cell).</summary>
        internal static void CellStats(float[] rgb, int count, out Color mean, out float lit)
        {
            double r = 0, g = 0, b = 0; float mx = 0f;
            for (int i = 0; i < count; i++)
            {
                float cr = Math.Max(rgb[3 * i], 0f), cg = Math.Max(rgb[3 * i + 1], 0f), cb = Math.Max(rgb[3 * i + 2], 0f);
                r += cr; g += cg; b += cb;
                mx = Math.Max(mx, 0.2126f * cr + 0.7152f * cg + 0.0722f * cb);
            }
            int n = Math.Max(count, 1), on = 0;
            mean = new Color((float)(r / n), (float)(g / n), (float)(b / n), 1f);
            if (!(mx > 0f)) { lit = 0f; return; }
            for (int i = 0; i < count; i++)
            {
                float l = 0.2126f * Math.Max(rgb[3 * i], 0f) + 0.7152f * Math.Max(rgb[3 * i + 1], 0f) + 0.0722f * Math.Max(rgb[3 * i + 2], 0f);
                if (l > LitLevel * mx) on++;
            }
            lit = on / (float)n;
        }

        /// <summary>The class of an emissive renderer + material: dim, atlas, covered, facade, emitter (tested in this order).</summary>
        internal static int Classify(float strength, float lit, bool covered, float largestSize)
        {
            if (!(strength >= MinStrength)) return ClassDim;
            if (lit < AtlasLit) return ClassAtlas;
            if (covered) return ClassCovered;
            if (largestSize > FacadeSize) return ClassFacade;
            return ClassEmitter;
        }

        /// <summary>The position rule grows the renderer's bounds by max(0.5 m, 0.5 x its largest size).</summary>
        internal static float Grow(float largestSize) => Mathf.Max(GrowMin, 0.5f * Mathf.Max(largestSize, 0f));

        /// <summary>Is p inside the box (min, max) grown by g on every side?</summary>
        internal static bool InGrownBox(Vector3 min, Vector3 max, float g, Vector3 p) =>
            p.x >= min.x - g && p.x <= max.x + g && p.y >= min.y - g && p.y <= max.y + g && p.z >= min.z - g && p.z <= max.z + g;

        /// <summary>Cut-off sphere R = clamp(1.5 d0, 0.5, 12) m, where the far-field irradiance A x L / (pi d0^2) falls to E0.</summary>
        internal static float CutOff(float area, float lumLinear)
        {
            if (!(area > 0f) || !(lumLinear > 0f)) return MinR;
            float d0 = Mathf.Sqrt(area * lumLinear / (Mathf.PI * E0));
            return Mathf.Clamp(1.5f * d0, MinR, MaxR);
        }

        /// <summary>The census kind of a material by its name.</summary>
        internal static int NameKind(string mat)
        {
            string n = (mat ?? "").ToLowerInvariant();
            if (n.Contains("chemlight")) return KindChem;
            if (n.Contains("monitor") || n.Contains("screen") || n.Contains("display") || n.Contains("lcd") || n.Contains("terminal") || n.Contains("tv_") || n.Contains("_tv"))
                return KindScreen;
            if (n.Contains("sign") || n.Contains("exit") || n.Contains("neon") || n.Contains("arrow") || n.Contains("turnstile") || n.Contains("poster")
                || n.Contains("banner") || n.Contains("billboard") || n.Contains("led") || n.Contains("advert"))
                return KindSign;
            return KindOther;
        }

        /// <summary>The rect of an oriented box (half-axis vectors a0..a2): tangent = the largest axis, the rect's second side = the
        /// middle axis, normal = the smallest axis (unit; sign as given by the box). ha / hb = half extents, hd = half depth.</summary>
        internal static void RectAxes(Vector3 a0, Vector3 a1, Vector3 a2, out Vector3 tangent, out Vector3 normal, out float ha, out float hb, out float hd)
        {
            Vector3 x = a0, y = a1, z = a2, t;
            if (x.sqrMagnitude < y.sqrMagnitude) { t = x; x = y; y = t; }
            if (y.sqrMagnitude < z.sqrMagnitude) { t = y; y = z; z = t; }
            if (x.sqrMagnitude < y.sqrMagnitude) { t = x; x = y; y = t; }
            ha = x.magnitude; hb = y.magnitude; hd = z.magnitude;
            tangent = ha > 1e-6f ? x / ha : Vector3.right;
            if (hd > 1e-6f) normal = z / hd;
            else
            {
                Vector3 c = Vector3.Cross(tangent, hb > 1e-6f ? y / hb : Vector3.up);
                normal = c.sqrMagnitude > 1e-12f ? c.normalized : Vector3.up;
            }
        }

        /// <summary>Which side of the rect glows: +1 / -1 along `normal` when the hint is clear (|cos| above 0.3), else 0 (two
        /// rects, the back one at BackWeight).</summary>
        internal static int FrontSide(Vector3 normal, Vector3 hint)
        {
            float m = hint.magnitude;
            if (!(m > 1e-6f)) return 0;
            float c = Vector3.Dot(normal, hint) / m;
            return c > 0.3f ? 1 : c < -0.3f ? -1 : 0;
        }

        /// <summary>Side hint from where the glowing submesh sits in its mesh: the offset of the submesh's centre from the whole
        /// mesh's centre along the normal (a screen in front of its housing). Zero when it is not clearly to one side.</summary>
        internal static Vector3 OffsetHint(Vector3 subCenter, Vector3 meshCenter, Vector3 normal, float hd)
        {
            float o = Vector3.Dot(subCenter - meshCenter, normal);
            return Mathf.Abs(o) > Mathf.Max(0.25f * hd, 0.005f) ? normal * Mathf.Sign(o) : Vector3.zero;
        }

        /// <summary>The front face's centre: box centre + normal x half depth.</summary>
        internal static Vector3 FrontPos(Vector3 center, Vector3 normal, float hd) => center + normal * hd;

        /// <summary>An additive glow row (RT_LIGHT_RECT | RT_LIGHTF_EMIT_ADD [| RT_LIGHTF_EMIT_4]).</summary>
        internal static RtLightDesc EmitRow(Vector3 pos, Vector3 dir, uint tangentOct, float ha, float hb, Color linear, float strength,
                                            float range, float w, bool four, int id)
        {
            float s = Mathf.Max(strength, 0f);
            return new RtLightDesc
            {
                px = pos.x, py = pos.y, pz = pos.z, range = range,
                r = linear.r * s, g = linear.g * s, b = linear.b * s,
                typeFlags = RtNative.LightRect | RtNative.LightfEmitAdd | (four ? RtNative.LightfEmit4 : 0u),
                dx = dir.x, dy = dir.y, dz = dir.z, cosOuter = 0f, cosInner = 0f,
                sizeA = ha, sizeB = hb, tangentOct = tangentOct,
                boxX = EndBias, boxY = Mathf.Clamp01(w), hardness = 0f,
                cookie = CookieBase | ((uint)id & 0x3FFFFFFFu),
            };
        }

        /// <summary>4 fixed shadow points: rects above Emit4Area when "Glow: lights at most" is Emit4MinCap or more (High, Max).</summary>
        internal static bool UseFour(float area, int capSetting) => area > Emit4Area && capSetting >= Emit4MinCap;

        /// <summary>The glow rows' cap: min(setting, 16 - the light-shadow rows of the frame), never below 0.</summary>
        internal static int GlowCap(int setting, int exactRows) => Mathf.Clamp(Mathf.Min(setting, RtDirect.NativeMax - Mathf.Max(exactRows, 0)), 0, RtDirect.NativeMax);

        /// <summary>Pick score: flux / d^2 = lum(linear radiance) x area x live scale / max(d^2, 1).</summary>
        internal static float Score(Color linear, float area, float live, float d2) => Lum(linear) * Mathf.Max(area, 0f) * Mathf.Max(live, 0f) / Mathf.Max(d2, 1f);

        /// <summary>Flags of an emission-table row by class: covered = RT_EMIS_NO_GI, emitter = RT_EMIS_ROW, facade = none.</summary>
        internal static uint EmisFlags(int cls) => cls == ClassCovered ? RtNative.EmisNoGi : cls == ClassEmitter ? RtNative.EmisRow : 0u;

        /// <summary>Does a class get an emission-table row (glow in reflections)?</summary>
        internal static bool InTable(int cls) => cls == ClassCovered || cls == ClassFacade || cls == ClassEmitter;

        /// <summary>One emission-table row: linear radiance (0 = none) and flags.</summary>
        internal static RtEmissionDesc EmisRow(int materialRow, Color linear, uint flags) =>
            new RtEmissionDesc { materialRow = materialRow, r = Mathf.Max(linear.r, 0f), g = Mathf.Max(linear.g, 0f), b = Mathf.Max(linear.b, 0f), flags = flags };

        /// <summary>The game's SH ambient (EFT packing: _SHAr.._SHC) at normal n.</summary>
        internal static Color ShAt(Vector4[] sh, Vector3 n)
        {
            if (sh == null || sh.Length < 7) return Color.black;
            Vector4 a = new Vector4(n.x, n.y, n.z, 1f), b = new Vector4(n.x * n.y, n.y * n.z, n.z * n.z, n.z * n.x);
            float c = n.x * n.x - n.y * n.y;
            return new Color(Mathf.Max(0f, Vector4.Dot(sh[0], a) + Vector4.Dot(sh[3], b) + sh[6].x * c),
                             Mathf.Max(0f, Vector4.Dot(sh[1], a) + Vector4.Dot(sh[4], b) + sh[6].y * c),
                             Mathf.Max(0f, Vector4.Dot(sh[2], a) + Vector4.Dot(sh[5], b) + sh[6].z * c), 1f);
        }

        /// <summary>Median of the first n values (sorts them in place).</summary>
        internal static float Median(float[] v, int n)
        {
            if (n <= 0) return 0f;
            Array.Sort(v, 0, n);
            return (n & 1) == 1 ? v[n / 2] : 0.5f * (v[n / 2 - 1] + v[n / 2]);
        }

        // ============================================================================================ scene read
        private sealed class Mat
        {
            internal string Name; internal bool P0; internal int Fam; internal Color Col; internal float Vis = 1f, Power = 1f; internal bool HasVis;
            internal int ColorId, Cell = -1, Kind; internal Color Mean = Color.white; internal float Lit = 1f;
            internal Color Gamma => GammaRadiance(Col, Vis, Power, Mean, Fam != FamNone ? KCalForFamily(Fam) : KCalFor(P0));
            internal float Strength => StrengthOf(Col, Vis, Power);
        }
        /// <summary>A glowing site of the scene read: one (renderer, emissive material slot), measured by Measure (AddSite).
        /// GatherOne / BuildTable read the fields; the read and the gather run once per raid, behind the loading screen.</summary>
        private struct GlowSite
        {
            internal Renderer R; internal int Sub, Mat, Class; internal bool Driven, Flicker, Pos;
            internal Vector3 C, A0, A1, A2, Hint, Min, Max;
        }
        private struct MRow { internal int Row, Mat, Run; }

        private static readonly List<Mat> _mats = new List<Mat>();
        private static readonly Dictionary<int, int> _matOf = new Dictionary<int, int>();        // material id -> index (-1 not emissive)
        private static readonly List<GlowSite> _sites = new List<GlowSite>();
        private static readonly HashSet<int> _drivenIds = new HashSet<int>();                    // renderers whose emission the game drives
        private static readonly Dictionary<int, EFT.Visual.EmissionFlicker> _flickerOf = new Dictionary<int, EFT.Visual.EmissionFlicker>();
        private static readonly HashSet<int> _drivenCovered = new HashSet<int>();                // driven renderers covered by their controller's light
        private static readonly List<MRow> _mrows = new List<MRow>();
        private static readonly Dictionary<int, Renderer> _uniqueRun = new Dictionary<int, Renderer>();   // run -> renderer (own rows)
        private static readonly Dictionary<long, int> _runMatClass = new Dictionary<long, int>();        // (run, material) -> class
        private static readonly Dictionary<int, List<int>> _runsOf = new Dictionary<int, List<int>>();     // renderer id -> its runs
        private static readonly Dictionary<long, Vector3> _normalOf = new Dictionary<long, Vector3>();    // readable mesh, submesh -> local area-weighted normal (zero = none)
        private static readonly List<Material> _matList = new List<Material>();
        private static bool _reading, _rowsGlobal;
        private static int IdEmissive, IdEmission, IdVis, IdPower, IdMap;
        private static bool _ids;
        private static void Ids()
        {
            if (_ids) return;
            _ids = true;
            IdEmissive = Shader.PropertyToID("_EmissiveColor"); IdEmission = Shader.PropertyToID("_EmissionColor");
            IdVis = Shader.PropertyToID("_EmissionVisibility"); IdPower = Shader.PropertyToID("_EmissionPower"); IdMap = Shader.PropertyToID("_EmissionMap");
        }
        private static int _readRenderers, _readNoMesh, _mapCells;

        /// <summary>RtScene.Run, at the start of each read: forget the last read; gather only with the feature and one of the two
        /// glow settings on.</summary>
        internal static void BeginRead()
        {
            ClearRead();
            _reading = Native && (RtFrame.B(On, true) || RtFrame.B(Refl, true));
            _drivenPending = _reading;   // 1.4: the driven set comes from the read's census (ReceiveDriven), before the first Consider
            // 1.4: "More glowing shaders" is read once per read (a change mid-read must not mix the two sets); off = the 1.3 set:
            // the three extra families are not registered at all, the "Emissive" / Standard+_EMISSION family is untouched either way.
            _moreGlow = _reading && RtLampsConfig.MoreGlow != null && RtLampsConfig.MoreGlow.Value;
        }

        private static bool _drivenPending, _moreGlow;

        /// <summary>1.4: the read's "More glowing shaders" value (the census line reports this one, not the live setting).</summary>
        internal static bool MoreGlowRead => _moreGlow;

        /// <summary>1.4: the scene read's census (one walk of the loaded scenes, inactive included) hands over its
        /// LampControllers, ControlledLampGroups and EmissionFlickers: the driven set without the three whole-scene searches
        /// (355 ms in one frame on Customs, 1.3).</summary>
        internal static void ReceiveDriven(List<EFT.Interactive.LampController> lcs, List<ControlledLampGroup> cgs, List<EFT.Visual.EmissionFlicker> fl)
        {
            if (!_drivenPending) return;
            _drivenPending = false;
            _drivenSource = SrcCensus;
            FillDriven(lcs, cgs, fl);
        }

        /// <summary>Renderers whose emission the game drives: LampController / ControlledLampGroup emission, EmissionFlicker
        /// (one search each, once per read, behind the loading screen). 1.4: only the fallback when no census came.</summary>
        private static void FindDriven()
        {
            long hs = RtHitch.Begin();
            _drivenSource = SrcSearch; DrivenSearches++;
            FillDriven(Resources.FindObjectsOfTypeAll<EFT.Interactive.LampController>(), Resources.FindObjectsOfTypeAll<ControlledLampGroup>(),
                       Resources.FindObjectsOfTypeAll<EFT.Visual.EmissionFlicker>());
            RtHitch.End(hs, "search.glow(read)");
        }

        /// <summary>1.4: where the read's driven set came from (0 none yet, 1 the census hand-out, 2 the fallback search), the
        /// searches made this session (tests: a hand-out must make none) and the counts of the last fill (census line).</summary>
        internal const int SrcNone = 0, SrcCensus = 1, SrcSearch = 2;
        internal static int DrivenSource => _drivenSource;
        internal static int DrivenSearches;
        internal static int DrivenRenderers => _drivenIds.Count;
        internal static int FlickerRenderers => _flickerOf.Count;
        private static int _drivenSource, _inLc, _inCg, _inFl;

        private static void FillDriven(IList<EFT.Interactive.LampController> lcs, IList<ControlledLampGroup> cgs, IList<EFT.Visual.EmissionFlicker> fl)
        {
            _inLc = lcs != null ? lcs.Count : 0; _inCg = cgs != null ? cgs.Count : 0; _inFl = fl != null ? fl.Count : 0;
            if (lcs != null)
                foreach (EFT.Interactive.LampController lc in lcs)
                {
                    if (lc == null || !lc.gameObject.scene.IsValid() || lc._materialsWithEmission == null) continue;
                    foreach (var me in lc._materialsWithEmission) if (me != null && me.Renderer != null) _drivenIds.Add(me.Renderer.GetInstanceID());
                }
            if (cgs != null)
                foreach (ControlledLampGroup cg in cgs)
                {
                    if (cg == null || !cg.gameObject.scene.IsValid() || cg._meshRenderers == null) continue;
                    foreach (MeshRenderer mr in cg._meshRenderers) if (mr != null) _drivenIds.Add(mr.GetInstanceID());
                }
            if (fl != null)
                foreach (EFT.Visual.EmissionFlicker f in fl)
                    if (f != null && f.gameObject.scene.IsValid() && f._meshRenderer != null) _flickerOf[f._meshRenderer.GetInstanceID()] = f;
        }

        /// <summary>The driven set's part of the census line.</summary>
        internal static string DrivenText() =>
            "driven set from " + (_drivenSource == SrcCensus ? "the census hand-out" : _drivenSource == SrcSearch ? "the fallback search" : "nothing")
            + " (" + _inLc + " LampControllers, " + _inCg + " lamp groups, " + _inFl + " emission flickers -> " + _drivenIds.Count + " driven renderers, "
            + _flickerOf.Count + " flickering)";

        private static void ClearRead()
        {
            _mats.Clear(); _matOf.Clear(); _sites.Clear(); _drivenIds.Clear(); _flickerOf.Clear(); _drivenCovered.Clear(); _mrows.Clear();
            _uniqueRun.Clear(); _runMatClass.Clear(); _runsOf.Clear(); _normalOf.Clear(); _matList.Clear();
            _reading = false; _rowsGlobal = false; _readRenderers = _readNoMesh = _mapCells = 0;
            Array.Clear(_extra, 0, _extra.Length);
            Array.Clear(_extraOut, 0, _extraOut.Length);
            _drivenPending = false; _moreGlow = false;
            _drivenSource = SrcNone; _inLc = _inCg = _inFl = 0; _cExtraEmit = _cExtraCapped = 0;
        }

        /// <summary>The colour property id of a material for its shader family (-1 = it has none). Used by RtLamps' fixtures too.</summary>
        internal static int EmissionColorId(Material m)
        {
            if (m == null) return -1;
            Ids();
            Shader sh = m.shader;
            bool p0 = IsP0(sh != null ? sh.name : null);
            int first = p0 ? IdEmissive : IdEmission, second = p0 ? IdEmission : IdEmissive;
            return m.HasProperty(first) ? first : m.HasProperty(second) ? second : -1;
        }

        /// <summary>Power x k of a fixture's material (RtLamps): _EmissionPower and KCal for the p0 shaders, 1 for Standard.</summary>
        internal static float PowerK(Material m, out bool p0)
        {
            Shader sh = m != null ? m.shader : null;
            p0 = IsP0(sh != null ? sh.name : null);
            Ids();
            float power = p0 && m.HasProperty(IdPower) ? Mathf.Max(m.GetFloat(IdPower), 0f) : 1f;
            return power * KCalFor(p0);
        }

        /// <summary>Registry index of an emissive material (-1 = not emissive or dim). Registers it on first sight.</summary>
        private static int MatIndex(Material m)
        {
            int id = m.GetInstanceID();
            if (_matOf.TryGetValue(id, out int k)) return k;
            k = -1;
            try
            {
                Shader sh = m.shader;
                string sn = sh != null ? sh.name : null;
                int fam = _moreGlow ? ExtraFamily(sn) : FamNone;   // 1.4: the read's value (off = exactly the 1.3 family)
                if (fam != FamNone) k = MatIndexExtra(m, sn, fam);
                else if (IsEmissiveShader(sn, m.IsKeywordEnabled("_EMISSION")))
                {
                    int cid = EmissionColorId(m);
                    var x = new Mat { Name = RtFoliage.StripInstance(m.name), P0 = IsP0(sn), ColorId = cid };
                    x.Col = cid >= 0 ? m.GetColor(cid) : Color.black;
                    x.HasVis = m.HasProperty(IdVis);
                    x.Vis = x.HasVis ? Mathf.Max(m.GetFloat(IdVis), 0f) : 1f;
                    x.Power = x.P0 && m.HasProperty(IdPower) ? Mathf.Max(m.GetFloat(IdPower), 0f) : 1f;
                    x.Kind = NameKind(x.Name);
                    if (x.Strength >= MinStrength)
                    {
                        Texture t = m.HasProperty(IdMap) ? m.GetTexture(IdMap) : null;
                        x.Cell = t != null ? RtAlbedo.EmissionCell(t) : -1;
                        k = _mats.Count;
                        _mats.Add(x);
                    }
                }
            }
            catch (Exception) { k = -1; }
            _matOf[id] = k;
            return k;
        }

        /// <summary>1.4: registry index of a material of an extra family (-1 = dim).</summary>
        private static int MatIndexExtra(Material m, string sn, int fam)
        {
            var x = new Mat { Name = RtFoliage.StripInstance(m.name), P0 = fam != FamDecal, ColorId = -1, Fam = fam };
            Texture map = null;
            switch (fam)
            {
                case FamGlitch:
                    x.Col = Color.white;
                    x.HasVis = m.HasProperty(IdVis);
                    x.Vis = x.HasVis ? Mathf.Max(m.GetFloat(IdVis), 0f) : 1f;
                    x.Power = m.HasProperty(IdPower) ? Mathf.Max(m.GetFloat(IdPower), 0f) : 1f;
                    map = m.HasProperty(IdMap) ? m.GetTexture(IdMap) : null;
                    break;
                case FamDecal:
                    x.ColorId = m.HasProperty(IdEmission) ? IdEmission : -1;
                    Color ec = x.ColorId >= 0 ? m.GetColor(x.ColorId) : Color.black;
                    // 1.4: the blend weight (alpha) scales what the decal adds; a grey ambient stand-in is not light
                    if (!DecalGlows(ec)) { _extraOut[fam]++; return -1; }
                    x.Col = new Color(ec.r, ec.g, ec.b, 1f);
                    x.Vis = Mathf.Clamp01(ec.a);
                    map = m.HasProperty("_MainTex") ? m.GetTexture("_MainTex") : null;
                    break;
                default:   // FamInterior
                    x.Col = m.HasProperty("_BaseColor") ? m.GetColor("_BaseColor") : Color.white;
                    x.Power = InteriorPower(F(m, "_EmissionBaseLine"), F(m, "_FrequencyEmission"), F(m, "_EmissionPower"), Shader.GetGlobalFloat("_TODEmissionMultiplier"));
                    x.Mean = new Color(0.5f, 0.5f, 0.5f, 1f);
                    break;
            }
            x.Kind = NameKind(x.Name);
            if (!(x.Strength >= MinStrength)) { _extraOut[fam]++; return -1; }
            x.Cell = map != null ? RtAlbedo.EmissionCell(map) : -1;
            int k = _mats.Count;
            _mats.Add(x);
            _extra[fam]++;
            return k;
        }
        private static float F(Material m, string p) => m.HasProperty(p) ? m.GetFloat(p) : 0f;
        private static readonly int[] _extra = new int[4];      // materials kept per extra family (census)
        private static readonly int[] _extraOut = new int[4];   // 1.4: materials of an extra family left out (dim / decal ambient stand-in)
        private static int _cExtraEmit, _cExtraCapped;          // 1.4: extra-family emitters kept / demoted by ExtraEmitMax

        /// <summary>RtAlbedo.MaterialSlot: the registry index of a kept material (-1 = none).</summary>
        internal static int MaterialIndexOf(Material m)
        {
            if (!_reading || m == null) return -1;
            return _matOf.TryGetValue(m.GetInstanceID(), out int k) ? k : -1;
        }

        /// <summary>RtScene.Consider (every renderer the read visits, before the scene filter): candidates of this renderer.
        /// Returns 0 = no emissive material, 1 = emissive, 2 = emissive and driven at run time (material rows of its own).</summary>
        internal static int Consider(MeshRenderer r)
        {
            if (!_reading || r == null) return 0;
            if (_drivenPending) { _drivenPending = false; FindDriven(); }   // 1.4: no census came (fallback: the searches)
            _readRenderers++;
            r.GetSharedMaterials(_matList);
            int found = 0;
            for (int k = 0; k < _matList.Count; k++)
            {
                Material m = _matList[k];
                if (m == null) continue;
                int mi = MatIndex(m);
                if (mi < 0) continue;
                if (found == 0)
                {
                    GameObject go = r.gameObject;
                    if (!go.scene.IsValid() || !RtSceneFilter.CountsAsLoaded(go) || r.shadowCastingMode == ShadowCastingMode.ShadowsOnly) return 0;
                }
                if (AddSite(r, k, mi)) found++;
            }
            if (found == 0) return 0;
            int id = r.GetInstanceID();
            return _drivenIds.Contains(id) || _flickerOf.ContainsKey(id) ? 2 : 1;
        }

        /// <summary>One site for (renderer, material slot sub, registry index mi). False when the renderer has no
        /// mesh to measure (counted in _readNoMesh).</summary>
        private static bool AddSite(MeshRenderer r, int sub, int mi)
        {
            if (!Measure(r, sub, true, out Vector3 c, out Vector3 a0, out Vector3 a1, out Vector3 a2, out Vector3 hint)) { _readNoMesh++; return false; }
            // world AABB of the oriented box: per axis, the half-axes' absolute components add up
            var w = new Vector3(Mathf.Abs(a0.x) + Mathf.Abs(a1.x) + Mathf.Abs(a2.x),
                                Mathf.Abs(a0.y) + Mathf.Abs(a1.y) + Mathf.Abs(a2.y),
                                Mathf.Abs(a0.z) + Mathf.Abs(a1.z) + Mathf.Abs(a2.z));
            int id = r.GetInstanceID();
            _sites.Add(new GlowSite
            {
                R = r, Sub = sub, Mat = mi, Class = -1,
                Driven = _drivenIds.Contains(id), Flicker = _flickerOf.ContainsKey(id),
                C = c, A0 = a0, A1 = a1, A2 = a2, Hint = hint, Min = c - w, Max = c + w,
            });
            return true;
        }

        /// <summary>The oriented world box of renderer r's material slot `sub` and its glowing-side hint (zero = unknown). One
        /// measurement for the read's sites and RtLamps' fixtures (BoxOf). False when r has no mesh (the box is then r.bounds).
        /// meshNormal: a readable submesh may decide the side by its area-weighted normal first (the read only; BoxOf does not).
        /// Statically batched renderers draw one combined mesh: only their world bounds describe them.</summary>
        private static bool Measure(Renderer r, int sub, bool meshNormal, out Vector3 c, out Vector3 a0, out Vector3 a1, out Vector3 a2, out Vector3 hint)
        {
            hint = Vector3.zero;
            MeshFilter mf = r.GetComponent<MeshFilter>();
            Mesh mesh = mf != null ? mf.sharedMesh : null;
            if (mesh == null || r.isPartOfStaticBatch)
            {
                Bounds wb = r.bounds;
                Vector3 e = wb.extents;
                c = wb.center; a0 = new Vector3(e.x, 0f, 0f); a1 = new Vector3(0f, e.y, 0f); a2 = new Vector3(0f, 0f, e.z);
                return mesh != null;
            }
            Bounds whole = mesh.bounds, local = whole;
            bool ownSub = false;
            if (sub >= 0 && sub < mesh.subMeshCount)
            {
                Bounds sb = mesh.GetSubMesh(sub).bounds;
                if (sb.size.sqrMagnitude > 0f) { local = sb; ownSub = true; }
            }
            Matrix4x4 l2w = r.localToWorldMatrix;
            Vector3 ext = local.extents;
            c = l2w.MultiplyPoint3x4(local.center);
            a0 = l2w.MultiplyVector(new Vector3(ext.x, 0f, 0f));
            a1 = l2w.MultiplyVector(new Vector3(0f, ext.y, 0f));
            a2 = l2w.MultiplyVector(new Vector3(0f, 0f, ext.z));
            if (!ownSub) return true;   // the box is the whole mesh: its centre gives no side either

            if (meshNormal && mesh.isReadable)
            {
                Vector3 ln = LocalNormal(mesh, sub);
                if (ln != Vector3.zero) hint = l2w.inverse.transpose.MultiplyVector(ln);   // normals map with the inverse transpose
            }
            RectAxes(a0, a1, a2, out _, out Vector3 n, out _, out _, out float hd);
            if (FrontSide(n, hint) == 0) hint = OffsetHint(c, l2w.MultiplyPoint3x4(whole.center), n, hd);
            return true;
        }

        /// <summary>Area-weighted normal of a readable submesh in local space (zero when its faces cancel: a closed shape).</summary>
        private static Vector3 LocalNormal(Mesh mesh, int sub)
        {
            long key = ((long)mesh.GetInstanceID() << 8) ^ (uint)sub;
            if (_normalOf.TryGetValue(key, out Vector3 n)) return n;
            n = Vector3.zero;
            try
            {
                SubMeshDescriptor sd = mesh.GetSubMesh(sub);
                if (sd.topology == MeshTopology.Triangles && sd.indexCount <= 30000 && mesh.vertexCount <= 65535)
                {
                    int[] tri = mesh.GetTriangles(sub);
                    Vector3[] v = mesh.vertices;
                    Vector3 sum = Vector3.zero; float abs = 0f;
                    for (int i = 0; i + 2 < tri.Length; i += 3)
                    {
                        Vector3 cr = Vector3.Cross(v[tri[i + 1]] - v[tri[i]], v[tri[i + 2]] - v[tri[i]]);
                        sum += cr; abs += cr.magnitude;
                    }
                    if (abs > 0f && sum.magnitude > 0.5f * abs) n = sum;
                }
            }
            catch (Exception) { n = Vector3.zero; }
            _normalOf[key] = n;
            return n;
        }

        /// <summary>RtScene.AddInst: the instance of renderer r uses material run `run`.</summary>
        internal static void OnRun(MeshRenderer r, int run, bool unique)
        {
            if (!_reading || r == null) return;
            int id = r.GetInstanceID();
            if (unique) _uniqueRun[run] = r;
            if (!_runsOf.TryGetValue(id, out List<int> l)) _runsOf[id] = l = new List<int>(2);
            if (!l.Contains(run)) l.Add(run);
        }

        /// <summary>RtScene's material rows: row `localRow` (index in its material list) shows albedo slot `slot` of run `run`.</summary>
        internal static void OnRow(int localRow, int slot, int run, uint subFlags)
        {
            if (!_reading || (subFlags & RtNative.SubGlass) != 0) return;
            int mi = RtAlbedo.EmissiveOf(slot);
            if (mi >= 0) _mrows.Add(new MRow { Row = localRow, Mat = mi, Run = run });
        }

        /// <summary>RtScene, after RtSceneAddMaterials returned the first global row: rows become global; the emission maps' means
        /// and lit fractions are taken from RtAlbedo before it is reset.</summary>
        internal static void OnRowsAdded(int firstRow)
        {
            if (!_reading) return;
            for (int i = 0; i < _mrows.Count; i++) { MRow m = _mrows[i]; m.Row += firstRow; _mrows[i] = m; }
            _rowsGlobal = true;
            _mapCells = RtAlbedo.EmissionCells;
            for (int i = 0; i < _mats.Count; i++)
            {
                Mat x = _mats[i];
                if (x.Cell >= 0 && RtAlbedo.EmissionStats(x.Cell, out Color mean, out float lit)) { x.Mean = mean; x.Lit = lit; }
            }
        }

        /// <summary>RtLamps (fixtures): a driven renderer whose controller owns a gathered light.</summary>
        internal static void NoteDrivenCovered(Renderer r) { if (r != null) _drivenCovered.Add(r.GetInstanceID()); }

        // ============================================================================================ gather (RtLamps, after READY)
        /// <summary>One emitter as RtLamps builds its rect rows from it.</summary>
        internal struct Spec
        {
            internal Renderer R; internal int Sub, ColorId, Flicker; internal bool P0, HasVis; internal float VisMax, EmitRef;
            internal Color Gamma, Linear; internal Vector3 C, T, N; internal float Ha, Hb, Hd, Range; internal int Side;   // Side 0 = two rects
        }

        /// <summary>Sites of the current read (0 when not reading). RtLamps' gather, GlowTest.</summary>
        internal static int SiteCount => _reading ? _sites.Count : 0;
        private static int _cEmit, _cChem, _cSign, _cScreen, _cCovered, _cCovPos, _cAtlas, _cFacade, _cDim, _cDriven, _cRaySide, _cTwo;

        /// <summary>The shape of an oriented box with the side decided: hint, else the raycast test (exactly one side blocked by
        /// something within 0.6 m = the back), else two rects.</summary>
        internal static void Shape(Vector3 c, Vector3 a0, Vector3 a1, Vector3 a2, Vector3 hint, bool raycast, out Vector3 t, out Vector3 n, out float ha, out float hb, out float hd, out int side)
        {
            RectAxes(a0, a1, a2, out t, out n, out ha, out hb, out hd);
            side = FrontSide(n, hint);
            if (side == 0 && raycast)
            {
                bool fwd = Physics.Raycast(c + n * (hd + 0.02f), n, 0.6f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
                bool back = Physics.Raycast(c - n * (hd + 0.02f), -n, 0.6f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
                if (fwd != back) { side = back ? 1 : -1; _cRaySide++; }
            }
            if (side < 0) { n = -n; side = 1; }
            if (side == 0) _cTwo++;
            ha = Mathf.Max(ha, 0.02f); hb = Mathf.Max(hb, 0.02f);
        }

        /// <summary>The oriented box of a renderer's submesh and its glowing-side hint (RtLamps' fixtures that the read did not
        /// see), the same measurement as AddSite.</summary>
        internal static void BoxOf(Renderer r, int sub, out Vector3 c, out Vector3 a0, out Vector3 a1, out Vector3 a2, out Vector3 hint)
            => Measure(r, sub, false, out c, out a0, out a1, out a2, out hint);

        /// <summary>RtLamps' gather, candidate i: its class (logged, kept for the emission table). Returns true with the spec of an
        /// emitter whose rect rows RtLamps builds (driven renderers are built by RtLamps' fixture code instead).</summary>
        internal static bool GatherOne(int i, Func<Vector3, Vector3, bool> lightInside, out Spec s)
        {
            s = default(Spec);
            GlowSite c = _sites[i];
            Mat x = _mats[c.Mat];
            float largest = 2f * Mathf.Max(c.A0.magnitude, Mathf.Max(c.A1.magnitude, c.A2.magnitude));
            bool covered = c.Driven && _drivenCovered.Contains(c.R != null ? c.R.GetInstanceID() : 0);
            if (!covered && x.Strength >= MinStrength && x.Lit >= AtlasLit && lightInside != null)
            {
                float g = Grow(largest);
                covered = lightInside(c.Min - new Vector3(g, g, g), c.Max + new Vector3(g, g, g));
                c.Pos = covered;
            }
            c.Class = Classify(x.Strength, x.Lit, covered, largest);
            if (x.Fam != FamNone && c.Class == ClassEmitter)   // 1.4: the extra families add at most ExtraEmitMax lamp-row emitters
            {
                c.Class = CapExtra(c.Class, x.Fam, _cExtraEmit);
                if (c.Class == ClassEmitter) _cExtraEmit++; else _cExtraCapped++;
            }
            _sites[i] = c;
            switch (c.Class)
            {
                case ClassDim: _cDim++; break;
                case ClassAtlas: _cAtlas++; break;
                case ClassCovered: _cCovered++; if (c.Pos) _cCovPos++; break;
                case ClassFacade: _cFacade++; break;
                default:
                    _cEmit++;
                    if (x.Kind == KindChem) _cChem++; else if (x.Kind == KindSign) _cSign++; else if (x.Kind == KindScreen) _cScreen++;
                    if (c.Driven) _cDriven++;
                    break;
            }
            int live = c.Flicker && c.R != null && InTable(c.Class) ? LiveFor(c.R, c.Sub, c.Mat, c.C) : -1;
            if (c.Class != ClassEmitter || c.Driven || c.R == null) return false;
            Shape(c.C, c.A0, c.A1, c.A2, c.Hint, true, out s.T, out s.N, out s.Ha, out s.Hb, out s.Hd, out s.Side);
            s.R = c.R; s.Sub = c.Sub; s.ColorId = x.ColorId; s.P0 = x.P0; s.HasVis = x.HasVis; s.VisMax = Mathf.Max(x.Vis, 1e-4f);
            s.EmitRef = Mathf.Max(Lum(x.Col), 1e-6f);
            s.Gamma = x.Gamma; s.Linear = ToLinear(s.Gamma); s.C = c.C;
            s.Range = CutOff(4f * s.Ha * s.Hb, Lum(s.Linear));
            s.Flicker = live;
            return true;
        }

        /// <summary>1.4: the materials with the most emitters (lamp rows) this read, so a census that grows names its cause
        /// (in a 1.4 test build Customs went from 6 to 3,953 emitters, the first pre-season read to 17,991 with the switch off).</summary>
        private static string TopMaterials()
        {
            if (_mats.Count == 0) return "most emitters: none";
            var em = new int[_mats.Count];
            for (int i = 0; i < _sites.Count; i++) if (_sites[i].Class == ClassEmitter && _sites[i].Mat >= 0 && _sites[i].Mat < em.Length) em[_sites[i].Mat]++;
            return "most emitters: " + TopText(em, _mats.Count, i => _mats[i].Name + (_mats[i].Fam != FamNone ? " (family " + _mats[i].Fam + ")" : ""), 4);
        }

        /// <summary>The `top` largest counts as "'name' count, ..." (pure: tests); "none" when all are 0.</summary>
        internal static string TopText(int[] count, int n, Func<int, string> name, int top)
        {
            var sb = new System.Text.StringBuilder();
            var used = new bool[n];
            for (int t = 0; t < top; t++)
            {
                int best = -1;
                for (int i = 0; i < n; i++) if (!used[i] && count[i] > 0 && (best < 0 || count[i] > count[best])) best = i;
                if (best < 0) break;
                used[best] = true;
                sb.Append(sb.Length > 0 ? ", '" : "'").Append(name(best)).Append("' ").Append(count[best]);
            }
            return sb.Length > 0 ? sb.ToString() : "none";
        }

        /// <summary>1.4: the extra families' part of the census line (pure: tests).</summary>
        internal static string CensusExtraText(bool on, int[] kept, int[] left, int emitters, int capped)
        {
            if (!on) return "more glowing shaders off (the 1.3 set)";
            return "more glowing shaders on: " + kept[FamGlitch] + " glitch screen, " + kept[FamDecal] + " glowing decal, " + kept[FamInterior]
                   + " fake interior material(s); left out: " + left[FamDecal] + " decal(s) without light of their own (black, or the game's ambient stand-in below "
                   + DecalGlowMin.ToString("0.00") + "), " + (left[FamGlitch] + left[FamInterior]) + " dim; " + emitters + " of their emitters with lamp rows"
                   + (capped > 0 ? ", " + capped + " more kept as glow in reflections only (at most " + ExtraEmitMax + ")" : "");
        }

        /// <summary>End of RtLamps' gather: the emission table (sent at once) and the census line.</summary>
        internal static void FinishGather()
        {
            if (!_reading) return;
            try { BuildTable(); }
            catch (Exception e) { RtModule.Log("[emit] emission table failed, glow in reflections off this raid: " + e.Message); _tn = 0; }
            RtModule.Log("[emit] census: " + _cEmit + " emitters (chemlight " + _cChem + ", sign " + _cSign + ", screen " + _cScreen + "; " + _cDriven
                         + " driven by a switch), covered by a Light " + _cCovered + " (position " + _cCovPos + "), atlas " + _cAtlas + ", facades " + _cFacade
                         + ", dim " + _cDim + ", calibration " + KCal.ToString("0.00") + " (p0 shaders; Standard 1); " + _mats.Count + " emissive materials ("
                         + _mapCells + " maps), " + _sites.Count + " candidates of " + _readRenderers + " renderers, side by raycast " + _cRaySide
                         + ", two-sided " + _cTwo + "; table " + _tn + " material rows (" + _lives.Count + " live renderers, " + _flickers.Count + " flickering)"
                         + (_rowsGlobal ? "" : " - no material rows were handed over")
                         + "; " + CensusExtraText(_moreGlow, _extra, _extraOut, _cExtraEmit, _cExtraCapped) + "; " + DrivenText() + "; " + TopMaterials());
            // the read's data is no longer needed (renderers stay referenced only by the table's live entries and the lamp rows)
            _sites.Clear(); _matOf.Clear(); _normalOf.Clear(); _mrows.Clear(); _runMatClass.Clear(); _runsOf.Clear(); _uniqueRun.Clear(); _matList.Clear(); _subOf.Clear();
        }

        // ============================================================================================ emission table
        private struct TRow { internal int Row; internal Color Gamma; internal uint Flags; internal int Live; internal float K; }
        private sealed class Live
        {
            internal Renderer R; internal int Sub; internal EFT.Visual.EmissionFlicker F; internal float MatVis; internal bool HasVis; internal int ColorId; internal float ColRef;
            internal readonly List<int> Rows = new List<int>(2); internal float K = 1f, Until; internal Vector3 Pos;
        }
        private static TRow[] _t = new TRow[0];
        private static int _tn;
        private static readonly List<Live> _lives = new List<Live>();
        private static readonly List<int> _flickers = new List<int>();           // indices into _lives
        private static readonly Dictionary<long, int> _liveOf = new Dictionary<long, int>();          // (renderer id, material) -> live entry
        private static readonly Dictionary<int, List<int>> _livesOf = new Dictionary<int, List<int>>();  // renderer id -> its live entries
        private static readonly Dictionary<long, int> _subOf = new Dictionary<long, int>();           // (renderer id, material) -> material index on the renderer
        private static readonly RtEmissionDesc[] _send = new RtEmissionDesc[256];
        private static int _sendN, _stSent, _stSendCalls;
        private static bool _tableSentOn, _tableReady;
        private static MaterialPropertyBlock _mpb;

        private static void BuildTable()
        {
            // classes per (run, material) from the candidates that use each run
            for (int i = 0; i < _sites.Count; i++)
            {
                GlowSite c = _sites[i];
                if (c.R == null) continue;
                _subOf[((long)c.R.GetInstanceID() << 32) | (uint)c.Mat] = c.Sub;
                if (c.Class < 0) continue;
                if (!_runsOf.TryGetValue(c.R.GetInstanceID(), out List<int> runs)) continue;
                for (int j = 0; j < runs.Count; j++)
                {
                    long key = ((long)runs[j] << 32) | (uint)c.Mat;
                    // shared rows: the strongest claim wins (an emitter's ROW over a covered NO_GI; any table class over dim / atlas)
                    if (!_runMatClass.TryGetValue(key, out int old) || Rank(c.Class) > Rank(old)) _runMatClass[key] = c.Class;
                }
            }
            _t = new TRow[_mrows.Count];
            _tn = 0;
            for (int i = 0; i < _mrows.Count; i++)
            {
                MRow m = _mrows[i];
                Mat x = _mats[m.Mat];
                int cls;
                if (!_runMatClass.TryGetValue(((long)m.Run << 32) | (uint)m.Mat, out cls))
                    cls = Classify(x.Strength, x.Lit, false, 0f);   // a renderer the read kept but no candidate covers: by its material alone
                if (!InTable(cls)) continue;
                var t = new TRow { Row = m.Row, Gamma = x.Gamma, Flags = EmisFlags(cls), Live = -1, K = 1f };
                if (_uniqueRun.TryGetValue(m.Run, out Renderer r) && r != null)
                    t.Live = LiveFor(r, _subOf.TryGetValue(((long)r.GetInstanceID() << 32) | (uint)m.Mat, out int sub) ? sub : 0, m.Mat, r.bounds.center);
                if (t.Live >= 0) { _lives[t.Live].Rows.Add(_tn); t.K = _lives[t.Live].K; }
                _t[_tn++] = t;
            }
            _tableReady = true;
            _tableSentOn = false;
            SendAll(ReflOn);
        }

        private static int Rank(int cls) => cls == ClassEmitter ? 4 : cls == ClassCovered ? 3 : cls == ClassFacade ? 2 : cls == ClassAtlas ? 1 : 0;

        /// <summary>The live entry of (renderer, registry material); sub = the material's index on the renderer (property block).</summary>
        private static int LiveFor(Renderer r, int sub, int mat, Vector3 pos)
        {
            int id = r.GetInstanceID();
            long key = ((long)id << 32) | (uint)mat;
            if (_liveOf.TryGetValue(key, out int have)) return have;
            Mat x = _mats[mat];
            var l = new Live { R = r, Sub = sub, MatVis = Mathf.Max(x.Vis, 1e-4f), HasVis = x.HasVis, ColorId = x.ColorId, ColRef = Mathf.Max(Lum(x.Col), 1e-6f), Pos = pos };
            int i = _lives.Count;
            if (_flickerOf.TryGetValue(id, out EFT.Visual.EmissionFlicker fl) && fl != null) { l.F = fl; _flickers.Add(i); }
            _lives.Add(l);
            _liveOf[key] = i;
            if (!_livesOf.TryGetValue(id, out List<int> list)) _livesOf[id] = list = new List<int>(1);
            list.Add(i);
            l.K = ReadK(l);
            return i;
        }

        /// <summary>Live scale of a driven / flickering renderer: the flicker's visibility / the material's; else the property
        /// block's _EmissionVisibility (per material index, then the whole renderer) / the material's, or the colour ratio; 0 while
        /// the renderer is off.</summary>
        private static float ReadK(Live l)
        {
            Renderer r = l.R;
            if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) return 0f;
            if (l.F != null && l.HasVis)
            {
                float v = l.F.EmissionVisibility;
                return v == float.MaxValue || float.IsNaN(v) ? 1f : Mathf.Max(v, 0f) / l.MatVis;
            }
            if (_mpb == null) _mpb = new MaterialPropertyBlock();
            for (int pass = 0; pass < 2; pass++)
            {
                if (pass == 0) r.GetPropertyBlock(_mpb, Mathf.Max(l.Sub, 0)); else r.GetPropertyBlock(_mpb);
                if (l.HasVis && _mpb.HasFloat(IdVis)) return Mathf.Max(_mpb.GetFloat(IdVis), 0f) / l.MatVis;
                if (!l.HasVis && l.ColorId >= 0 && _mpb.HasColor(l.ColorId)) return Lum(_mpb.GetColor(l.ColorId)) / l.ColRef;
            }
            return 1f;
        }

        private static void Queue(int ti, bool on)
        {
            TRow t = _t[ti];
            Color lin = on ? ToLinear(t.Gamma * Mathf.Max(t.K, 0f)) : Color.black;
            _send[_sendN++] = EmisRow(t.Row, lin, t.Flags);
            if (_sendN >= _send.Length) Flush();
        }

        private static void Flush()
        {
            if (_sendN == 0) return;
            int rc = Native ? NSetEmission(_send, _sendN) : 0;
            _stSent += _sendN; _stSendCalls++;
            if (rc < 0 && !_sendErrLogged) { _sendErrLogged = true; RtModule.Log("[emit] RtSceneSetEmission returned " + rc); }
            _sendN = 0;
        }
        private static bool _sendErrLogged;

        /// <summary>The export (the offline test replaces it; only ever called with the feature).</summary>
        internal static Func<RtEmissionDesc[], int, int> NSetEmission = (rows, n) => RtNative.RtSceneSetEmission(rows, n);
        internal static int NativeCalls;

        private static void SendAll(bool on)
        {
            if (!_tableReady || !Native) return;
            if (!on && !_tableSentOn) return;   // never sent: the native table is empty already
            for (int i = 0; i < _tn; i++) Queue(i, on);
            Flush();
            NativeCalls++;
            _tableSentOn = on;
        }

        /// <summary>RtLamps' switch postfixes: this renderer's rows follow its switch for a while (every frame until `until`).</summary>
        internal static void Hot(Renderer r, float until)
        {
            if (!_tableReady || r == null || !_livesOf.TryGetValue(r.GetInstanceID(), out List<int> list)) return;
            foreach (int i in list)
            {
                _lives[i].Until = until;
                if (!_hot.Contains(i)) _hot.Add(i);
            }
        }
        private static readonly List<int> _hot = new List<int>();
        private static readonly List<int> _near = new List<int>();
        private static int _nearFrame;

        /// <summary>Per frame: reflections switch, switched renderers, flickering renderers within 30 m (at most 32).</summary>
        private static void TableTick(Vector3 cam)
        {
            if (!_tableReady) return;
            bool on = ReflOn;
            if (on != _tableSentOn) { SendAll(on); return; }
            if (!on) return;
            float now = Time.unscaledTime;
            for (int h = _hot.Count - 1; h >= 0; h--)
            {
                Live l = _lives[_hot[h]];
                Update(l);
                if (now > l.Until) _hot.RemoveAt(h);
            }
            if (_flickers.Count > 0)
            {
                if (--_nearFrame <= 0)
                {
                    _nearFrame = 10;
                    _near.Clear();
                    float r2 = FlickerRange * FlickerRange;
                    for (int i = 0; i < _flickers.Count && _near.Count < FlickerMax; i++)
                        if ((_lives[_flickers[i]].Pos - cam).sqrMagnitude <= r2) _near.Add(_flickers[i]);
                }
                for (int i = 0; i < _near.Count; i++) { _stFlick++; Update(_lives[_near[i]]); }
            }
            Flush();
        }

        private static void Update(Live l)
        {
            float k = ReadK(l);
            if (Mathf.Abs(k - l.K) <= 0.01f * Mathf.Max(l.K, 0.05f)) return;
            l.K = k;
            for (int j = 0; j < l.Rows.Count; j++) { _t[l.Rows[j]].K = k; Queue(l.Rows[j], true); }
            _stUpd++;
        }

        /// <summary>Live scale of a flickering emitter's rows (RtLamps' glow rows), 1 when unknown.</summary>
        internal static float FlickerK(int live) => live >= 0 && live < _lives.Count ? _lives[live].K : 1f;

        // ============================================================================================ rows (per frame)
        private static readonly RtLightDesc[] _rows = new RtLightDesc[RtDirect.NativeMax];
        private static int _rowsN;
        private static readonly int[] _lamp = new int[MaxTracked], _tier = new int[MaxTracked];
        private static readonly float[] _w = new float[MaxTracked], _score = new float[MaxTracked], _cover = new float[MaxTracked];
        private static readonly bool[] _picked = new bool[MaxTracked];
        private static int _tracked, _gen = -1;
        private static readonly int[] _cIdx = new int[MaxCand];
        private static readonly float[] _cScore = new float[MaxCand];
        private static readonly Plane[] _planes = new Plane[6];
        private static float _lastTime = -1f;
        internal static bool Broken;

        // stats (10 s line)
        private static int _stFrames, _stRows, _stCand, _stUpd, _stFlick, _stTrim;
        private static float _stCover;
        private static long _stTicks;
        private static float _lastLog = -100f;

        /// <summary>RtDirect.Fill, after the light-shadow rows (`exact` of them): this frame's glow rows (picked first, then the ones
        /// fading out); returns how many. Never throws (a fault switches only the glow off).</summary>
        internal static int SafeFill(int exact, ref RtFrameConstants g)
        {
            _rowsN = 0;
            if (Broken || !Native) return 0;
            try { return Fill(exact, ref g); }
            catch (Exception e) { Broken = true; _rowsN = 0; RtModule.Log("[emit] error, glowing surfaces off for this session: " + e); return 0; }
        }

        /// <summary>RT_FF_LIGHTS while glow rows are sent or fading (the native copies the light rows only with it).</summary>
        internal static uint FrameFlags() => _rowsN > 0 || _tracked > 0 ? RtNative.FfLights : 0u;

        /// <summary>RtDirect: rows the row budget left to the glow (it trims them first).</summary>
        internal static void Trimmed(int kept) { if (kept < _rowsN) { _stTrim += _rowsN - kept; _rowsN = Mathf.Max(kept, 0); } }

        /// <summary>RtDirect.CopyRows: append this frame's glow rows (at most `count`) at desc[start..]; returns how many.</summary>
        internal static int CopyRows(RtLightDesc[] desc, int start, int count)
        {
            int n = 0;
            for (int i = 0; i < _rowsN && i < count && start + n < desc.Length; i++) desc[start + n++] = _rows[i];
            return n;
        }

        private static int Fill(int exact, ref RtFrameConstants g)
        {
            long t0 = Stopwatch.GetTimestamp();
            Vector3 cp = new Vector3(g.cameraPos.x, g.cameraPos.y, g.cameraPos.z);
            TableTick(cp);
            float now = Time.unscaledTime, dt = _lastTime < 0f ? 0f : Mathf.Min(now - _lastTime, 0.25f);
            _lastTime = now;
            if (RtLamps.Generation != _gen) { _gen = RtLamps.Generation; _tracked = 0; }
            int capSet = RtFrame.I(Cap, 4);
            float budget = Mathf.Max(RtFrame.F(Budget, 1f), 0f);
            bool rows = RoomOn && RtLamps.GlowReady && capSet > 0 && budget > 0f;
            int cap = rows ? GlowCap(capSet, exact) : 0;
            if (_flight != null && now - _flightAt > 3f) _flight = null;   // a readback that never came back
            bool calib = _calN < CalibSamples && !_calLogged && RtLamps.GlowReady && _flight == null && (_pending != null || now >= _calNext);
            int nc = 0;
            Camera cam = RtFrame.Cam;
            float tanX = 1f, tanY = 1f;
            if ((rows || (calib && _pending == null)) && cam != null)
            {
                GeometryUtility.CalculateFrustumPlanes(cam, _planes);
                Matrix4x4 P = cam.projectionMatrix;
                tanX = P.m00 != 0f ? Mathf.Abs(1f / P.m00) : 1f; tanY = P.m11 != 0f ? Mathf.Abs(1f / P.m11) : 1f;
                nc = RtLamps.GlowCandidates(cp, Reach, _planes, _cIdx, _cScore, MaxCand);
            }
            for (int s = 0; s < _tracked; s++) { _score[s] = 0f; _cover[s] = 0f; }
            if (rows)
            {
                for (int j = 0; j < nc; j++)
                {
                    int s = SlotOf(_cIdx[j]);
                    if (s < 0) continue;
                    if (!RtLamps.GlowRect(_cIdx[j], out Vector3 pos, out _, out _, out _, out _, out _, out float range, out _, out _, out _)) continue;
                    _cover[s] = RtDirect.Coverage(pos - cp, range, false, -1f, tanX, tanY);
                    _score[s] = _cScore[j];
                    _tier[s] = RtDirect.TierLamp;
                }
                _stCand += nc;
            }
            RtDirect.AdmitCore(_tier, _score, _cover, _picked, _tracked, cap, budget, out float used);
            _stCover += used;
            float strength = Mathf.Clamp01(RtFrame.F(Strength, 0.5f));
            for (int s = 0; s < _tracked; s++) _w[s] = rows ? RtDirect.FadeStep(_w[s], _picked[s], dt, FadeSeconds) : 0f;
            for (int pass = 0; pass < 2 && rows; pass++)          // picked rows first, then the ones fading out
                for (int s = 0; s < _tracked && _rowsN < cap; s++)
                {
                    if (_picked[s] != (pass == 0) || _w[s] <= 0f) continue;
                    if (!RtLamps.GlowRect(_lamp[s], out Vector3 pos, out Vector3 dir, out uint tan, out float ha, out float hb, out Color lin, out float range, out _, out _, out int fl)) { _w[s] = 0f; continue; }
                    if (fl >= 0) lin *= FlickerK(fl);
                    if (!(Lum(lin) > 0f)) continue;
                    _rows[_rowsN++] = EmitRow(pos, dir, tan, ha, hb, lin, strength, range, _w[s], UseFour(4f * ha * hb, capSet), _lamp[s]);
                }
            Compact();
            if (calib && cam != null) Calibrate(ref g, cp, nc);
            _stFrames++; _stRows += _rowsN;
            _stTicks += Stopwatch.GetTimestamp() - t0;
            StatsTick(capSet);
            return _rowsN;
        }

        private static int SlotOf(int lamp)
        {
            for (int s = 0; s < _tracked; s++) if (_lamp[s] == lamp) return s;
            if (_tracked >= MaxTracked) return -1;
            int k = _tracked++;
            _lamp[k] = lamp; _w[k] = 0f; _picked[k] = false; _score[k] = 0f; _cover[k] = 0f; _tier[k] = RtDirect.TierLamp;
            return k;
        }

        private static void Compact()
        {
            int o = 0;
            for (int s = 0; s < _tracked; s++)
            {
                if (!(_w[s] > 0f || _picked[s] || _score[s] > 0f)) continue;
                if (o != s) { _lamp[o] = _lamp[s]; _w[o] = _w[s]; _picked[o] = _picked[s]; _score[o] = _score[s]; _cover[o] = _cover[s]; _tier[o] = _tier[s]; }
                o++;
            }
            _tracked = o;
        }

        // ============================================================================================ calibration (once per raid)
        private sealed class CalReq
        {
            internal int X, Y0, Y1, Lamp, Done; internal float Depth, Predicted; internal Vector3 N; internal bool P0;
            internal readonly float[] Col = new float[6], Gb = new float[6], Dep = new float[2]; internal bool Bad;
        }
        private static CalReq _pending, _flight;
        private static readonly float[] _calRatio = new float[CalibSamples], _calRatioP0 = new float[CalibSamples];
        private static int _calN, _calNP0, _calTries;
        private static bool _calLogged;
        private static float _calNext, _flightAt;
        private static readonly HashSet<int> _calSeen = new HashSet<int>();

        /// <summary>Picks a visible emitter facing the camera this frame; its pixel is read back on the next frame (the colour copy
        /// then holds this frame's composited picture).</summary>
        private static void Calibrate(ref RtFrameConstants g, Vector3 cp, int nc)
        {
            if (_flight != null) return;
            if (_pending != null) { Issue(_pending); _pending = null; return; }
            float now = Time.unscaledTime;
            if (now < _calNext || RtFrame.ColorRT == null || RtFrame.DepthRT == null || !SystemInfo.supportsAsyncGPUReadback) return;
            _calNext = now + 0.5f;
            int W = RtFrame.W, H = RtFrame.H;
            for (int j = 0; j < nc; j++)
            {
                int li = _cIdx[j];
                if (_calSeen.Contains(li)) continue;
                if (!RtLamps.GlowRect(li, out Vector3 pos, out Vector3 dir, out _, out float ha, out float hb, out _, out _, out float gl, out bool p0, out int fl)) continue;
                if (fl >= 0 || !(gl > 0.05f)) continue;
                Vector3 v = cp - pos; float d = v.magnitude;
                if (d > 12f || d < 0.3f || Vector3.Dot(v / d, dir) < 0.8f) continue;
                Vector4 clip = g.worldToClip * new Vector4(pos.x, pos.y, pos.z, 1f);
                if (!(clip.w > 0f)) continue;
                float nx = clip.x / clip.w, ny = clip.y / clip.w;
                float px = Mathf.Min(ha, hb) / d * Mathf.Abs(g.viewToClip.m11) * 0.5f * H;   // projected half size in pixels
                if (px < 4f || Mathf.Abs(nx) > 0.9f || Mathf.Abs(ny) > 0.9f) continue;
                int x = Mathf.Clamp((int)((nx * 0.5f + 0.5f) * W), 0, W - 1), y = Mathf.Clamp((int)((ny * 0.5f + 0.5f) * H), 0, H - 1);
                _calSeen.Add(li);
                _pending = new CalReq { X = x, Y0 = y, Y1 = H - 1 - y, Lamp = li, Depth = clip.z / clip.w, Predicted = gl, N = dir, P0 = p0 };
                return;
            }
        }

        private static void Issue(CalReq q)
        {
            if (RtFrame.ColorRT == null || RtFrame.DepthRT == null) return;
            _flight = q; _flightAt = Time.unscaledTime; _calTries++;
            for (int k = 0; k < 2; k++)
            {
                int y = k == 0 ? q.Y0 : q.Y1, kk = k;
                AsyncGPUReadback.Request(RtFrame.ColorRT, 0, q.X, 1, y, 1, 0, 1, r => { if (!r.hasError) { var d = r.GetData<ushort>(); for (int c = 0; c < 3; c++) q.Col[3 * kk + c] = Mathf.HalfToFloat(d[c]); } else q.Bad = true; Part(q); });
                AsyncGPUReadback.Request(RtFrame.DepthRT, 0, q.X, 1, y, 1, 0, 1, r => { if (!r.hasError) q.Dep[kk] = r.GetData<float>()[0]; else q.Bad = true; Part(q); });
                if (RtFrame.Gb0RT != null && !RtFrame.ExtGb)
                    AsyncGPUReadback.Request(RtFrame.Gb0RT, 0, q.X, 1, y, 1, 0, 1, r => { if (!r.hasError) { var d = r.GetData<byte>(); for (int c = 0; c < 3; c++) q.Gb[3 * kk + c] = d[c] / 255f; } Part(q); });
                else q.Done++;
            }
        }

        private static void Part(CalReq q)
        {
            try
            {
                if (++q.Done < 6 || !ReferenceEquals(q, _flight)) return;
                _flight = null;
                if (q.Bad) return;
                int k = -1;
                for (int i = 0; i < 2 && k < 0; i++) if (Mathf.Abs(q.Dep[i] - q.Depth) <= Mathf.Max(0.03f * Mathf.Abs(q.Depth), 1e-5f)) k = i;
                if (k < 0) return;   // occluded, or the pixel is not the emitter's
                Color shown = new Color(q.Col[3 * k], q.Col[3 * k + 1], q.Col[3 * k + 2]);
                Color albedo = new Color(q.Gb[3 * k], q.Gb[3 * k + 1], q.Gb[3 * k + 2]);
                Color amb = ShAt(RtAmbient.Sh, q.N);
                float emitted = Lum(shown) - Lum(new Color(albedo.r * amb.r, albedo.g * amb.g, albedo.b * amb.b));
                float pr = q.Predicted * Mathf.Max(RtLamps.GlowLive(q.Lamp), 0f);
                if (!(pr > 1e-4f)) return;
                _calRatio[_calN++] = emitted / pr;
                if (q.P0) _calRatioP0[_calNP0++] = emitted / pr;
                if (_calN >= CalibSamples) LogCalibration();
            }
            catch (Exception) { _flight = null; }
        }

        private static void LogCalibration()
        {
            if (_calLogged) return;
            _calLogged = true;
            if (_calN == 0) return;
            var a = new float[_calN]; Array.Copy(_calRatio, a, _calN);
            float p50 = Median(a, _calN), lo = a[0], hi = a[_calN - 1];
            string p0 = "";
            if (_calNP0 > 0)
            {
                var b = new float[_calNP0]; Array.Copy(_calRatioP0, b, _calNP0);
                float m = Median(b, _calNP0);
                p0 = "; p0 shaders " + _calNP0 + " samples p50 " + m.ToString("0.00") + " -> calibration would be " + (KCal * m).ToString("0.00");
            }
            RtModule.Log("[emit] calibration: displayed / predicted p50 " + p50.ToString("0.00") + " (min " + lo.ToString("0.00") + ", max " + hi.ToString("0.00")
                         + ", " + _calN + " emitters, " + _calTries + " read back; calibration " + KCal.ToString("0.00") + p0 + ")");
        }

        // ============================================================================================ raid end, stats
        /// <summary>RtLamps.EndRaid: everything of this raid (and an unfinished read) forgotten; the calibration line if it has
        /// samples but was not logged yet.</summary>
        internal static void EndRaid()
        {
            if (_calN > 0 && !_calLogged) LogCalibration();
            ClearRead();
            _t = new TRow[0]; _tn = 0; _lives.Clear(); _flickers.Clear(); _liveOf.Clear(); _livesOf.Clear(); _subOf.Clear(); _hot.Clear(); _near.Clear(); _sendN = 0;
            _tableReady = false; _tableSentOn = false; _sendErrLogged = false;
            _tracked = 0; _rowsN = 0; _gen = -1; _lastTime = -1f;
            _pending = null; _flight = null; _calN = _calNP0 = _calTries = 0; _calLogged = false; _calNext = 0f; _calSeen.Clear();
            _cEmit = _cChem = _cSign = _cScreen = _cCovered = _cCovPos = _cAtlas = _cFacade = _cDim = _cDriven = _cRaySide = _cTwo = 0;
        }

        private static void StatsTick(int capSet)
        {
            float now = Time.unscaledTime;
            if (now - _lastLog < 10f) return;
            _lastLog = now;
            if (_stFrames > 0 && (_stRows > 0 || _stCand > 0 || _stUpd > 0 || _tracked > 0))
            {
                float f = _stFrames;
                double ms = _stTicks * 1000.0 / Stopwatch.Frequency / f;
                RtModule.Log("[emit] " + _stFrames + " frames: glow rows " + (_stRows / f).ToString("0.00") + " per frame (up to " + capSet + ", coverage "
                             + (_stCover / f).ToString("0.00") + " of " + RtFrame.F(Budget, 1f).ToString("0.#") + " screens), candidates " + (_stCand / f).ToString("0.0")
                             + (_stTrim > 0 ? ", trimmed by the 256-row budget " + _stTrim : "") + "; emission table: " + _stUpd + " renderer updates ("
                             + (_stFlick / f).ToString("0.0") + " flickering checked per frame), " + _stSent + " rows sent in " + _stSendCalls
                             + " calls; main thread " + ms.ToString("0.000") + " ms per frame; light the room " + (RoomOn ? "on" : "off")
                             + ", reflections " + (ReflOn ? "on" : "off"));
            }
            _stFrames = _stRows = _stCand = _stUpd = _stFlick = _stTrim = _stSent = _stSendCalls = 0; _stCover = 0f; _stTicks = 0;
        }
    }
}
