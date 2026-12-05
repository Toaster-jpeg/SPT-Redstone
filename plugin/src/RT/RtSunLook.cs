// RtSunLook.cs - (since 1.5) two sun-shadow look settings. "Sun size follows haze" is on by default; "Ray-traced shadow edges"
//   is off by default since 1.5.2 (it drew bright halos and strips where the game's shadow comes from trees, bushes or glass and
//   made tree shadows flicker; owner 2026-12-05); a saved on is switched off once (RtPresets.Defaults152). The code stays for now.
//
// "Ray-traced shadow edges lead": the frame's knobs.z becomes RT_SUNAPPLY_SELECT (3) with the game's shadow-blur model in
//   bits 4..31 (ToastRT.h RT_SUNAPPLY_SELECT). The DLL's CSSunApplySelect then writes the SunApply texture so that the same
//   MULTIPLY blit (UI/Default, premultiplied) gives mask = v * lerp(game, 1, s): next to our shadow (s -> 1) the game's PCF halo is
//   replaced by our ray-traced penumbra (sharp at contact, wider with distance); elsewhere (s = 0) it is MULTIPLY bit for bit, so
//   characters, leaves and grass keep the game's shadows. Off, Sun apply mode != 1, the scope view, or a DLL without the kernel:
//   MULTIPLY as before (CSSunApply reads mode 3 as MULTIPLY).
//   The blur model: Unity's directional shadow map size (QualitySettings.shadowResolution multiplier x 3.8 x the camera's larger
//   side, next power of two, at most 4096; Light.shadowCustomResolution wins), a cascade gets half of it with 2 or 4 cascades;
//   StableFit cascade sphere radius >= f_c x sqrt(tx^2 + ty^2) (half the far face's diagonal), so the game's blur in pixels at view
//   depth z is K x f_c / z with K = texels x sqrt(1 + aspect^2) x H / res_c (field of view cancels). "texels" = the PCF reach
//   outside the true edge (default 3: Unity's 5x5 tent reaches 2.5 texels; the sphere radius is a lower bound, so K errs large,
//   which only weakens the select: an underestimate would leave a dark ring, see composite.hlsl).
//   Guard (once per session): the select layout carries colour in rgb, which MULTIPLY never used. Before the first select frame a
//   4x4 probe blits known texels through the same material (RtFrame.MulMat) onto a grey target and reads them back
//   asynchronously: (0.5, a 1) must give 0.5 and (0.5, a 0.5) over 0.25 must give 0.375. Until the answer, and for good if it
//   is wrong (vertex colour not white, a different blend), the frame stays MULTIPLY; one "[sun]" line either way.
//
// "Sun size follows haze": the sun's angular radius (gSunDir.w: the cone the sun rays sample AND the radius native hands to
//   Ray Regeneration, so both stay equal) grows with the haze the player sees: the TOD scattering density on the camera
//   (TOD_Scattering.GlobalDensity, 0.004 = the game's "no fog"; our weather fog raises it), without an active TOD scattering
//   component the weather fog
//   weight (WeatherController.method_4's value); plus 30 % of the cloud Fogginess. Clear: the "Sun angular radius" setting (0.27 deg,
//   the real sun); haze at the weather fog cap (V about 150 m, density 0.026): "Hazy sun radius" (1.5 deg). Smoothed (2 s).
//
// Main thread, a few property reads per frame, no allocation on a steady frame; pure functions are covered by test/SunLookTest.cs.
using System;
using System.Globalization;
using BepInEx.Configuration;
using EFT.Weather;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtSunLook
    {
        internal static ConfigEntry<bool> EdgesLead, SizeFollowsHaze;
        internal static ConfigEntry<float> EdgeBlurTexels, HazyRadiusDeg;

        internal const uint ModeSelect = 3u;        // ToastRT.h RT_SUNAPPLY_SELECT
        internal const int Band = 12;               // select band px (composite.hlsl RT_SUNSEL_MAXB)
        internal const float CascadeRatio = 3f;     // the shader's bound for cascades after the first: Rh = K x 3 (EFT ratios <= 3.03)
        internal const float HazeClear = 0.0045f, HazeFull = 0.026f, FogginessWeight = 0.3f, SmoothSeconds = 2f;

        // ------------------------------------------------------------------------------------------------ settings
        /// <summary>One Bind line in RtConfig.Bind (sun section). Idempotent.</summary>
        internal static void Bind(ConfigFile c)
        {
            int o = 470;
            ConfigDescription D(string t, AcceptableValueBase r = null) => new ConfigDescription(t, r, new Redstone.ConfigurationManagerAttributes { Order = o-- });
            EdgesLead = c.Bind(RtConfig.S3, "Ray-traced shadow edges", false, D(
                "Off by default: it can draw bright halos or strips where the game's shadow comes from trees, bushes or glass, and " +
                "make tree shadows flicker. On = sun shadows get the ray-traced edge: sharp where an object touches the ground, softer " +
                "further from it, without the game's blurry rim. Off = the game's edge."));
            SizeFollowsHaze = c.Bind(RtConfig.S3, "Sun size follows haze", true, D(
                "On = in haze and fog the sun's shadows get softer, as in real fog; clear days stay crisp. Off = always the size below."));
            HazyRadiusDeg = c.Bind(RtConfig.S3, "Hazy sun radius (deg)", 1.5f, D(
                "How big the sun gets in thick haze (with 'Sun size follows haze'). Bigger = softer shadows in fog.", new AcceptableValueRange<float>(0.27f, 3f)));
            EdgeBlurTexels = c.Bind(RtConfig.S3, "Edge blur of the game (texels)", 3f, D(
                "For testing. How far the game's own shadow blur reaches, in shadow-map texels. Leave at 3.", new AcceptableValueRange<float>(1f, 8f)));
        }

        // ------------------------------------------------------------------------------------------------ apply mode
        /// <summary>The blit mode of the sun masks (0 off, 1 multiply, 2 replace); "3" in the setting means multiply + edges.</summary>
        internal static int BlitMode()
        {
            int m = Mathf.Clamp(RtFrame.I(RtConfig.SunApplyMode, 1), 0, 3);
            return m == 3 ? 1 : m;
        }

        private static int _logRes = -1, _logCasc = -1;
        private static bool _edgesFailed, _hazeFailed;   // an exception switched the feature off for this session (the setting is not touched)

        /// <summary>knobs.z of the main view: BlitMode(), or RT_SUNAPPLY_SELECT + the blur model. Scope view: BlitMode() only.</summary>
        internal static uint Word(Camera cam)
        {
            int m = BlitMode();
            int setting = Mathf.Clamp(RtFrame.I(RtConfig.SunApplyMode, 1), 0, 3);
            if (m != 1 || cam == null || _edgesFailed || !(RtFrame.B(EdgesLead, false) || setting == 3)) return (uint)m;
            try
            {
                if (!BlitProbeOk()) return (uint)m;
                int custom = 0, lightRes = -1;
                Light sun = RtFrame.Sun;
                if (sun != null) { custom = sun.shadowCustomResolution; lightRes = (int)sun.shadowResolution; }
                int px = Mathf.Max(cam.pixelWidth, cam.pixelHeight);
                int size = ShadowMapSize((int)QualitySettings.shadowResolution, lightRes, custom, px, SystemInfo.maxTextureSize);
                int casc = QualitySettings.shadowCascades;
                float dist = QualitySettings.shadowDistance;
                float split = casc >= 4 ? QualitySettings.shadowCascade4Split.x : casc >= 2 ? QualitySettings.shadowCascade2Split : 1f;
                float ratio = casc >= 4 ? MaxRatio4(QualitySettings.shadowCascade4Split) : casc >= 2 ? 1f / Mathf.Max(split, 1e-3f) : 1f;
                float k = K(RtFrame.F(EdgeBlurTexels, 3f), cam.pixelWidth, cam.pixelHeight, CascadeRes(size, casc)) * Mathf.Max(1f, ratio / CascadeRatio);
                uint w = Pack(ModeSelect, Band, k, dist * split, dist);
                if (size != _logRes || casc != _logCasc)
                {
                    _logRes = size; _logCasc = casc;
                    RtModule.Log("[sun] ray-traced shadow edges: game shadow map " + size + ", " + casc + " cascade(s), cascade 0 to "
                                 + (dist * split).ToString("0.#", CultureInfo.InvariantCulture) + " m of " + dist.ToString("0.#", CultureInfo.InvariantCulture)
                                 + " m, blur " + k.ToString("0.##", CultureInfo.InvariantCulture) + " px at a cascade's far edge, band " + Band + " px");
                }
                return w;
            }
            catch (Exception e) { RtModule.Log("[sun] ray-traced shadow edges off for this session (" + e.Message + ")"); _edgesFailed = true; return (uint)m; }
        }

        // ---- the blit probe (see the header) ----
        private static int _probe;   // 0 not started, 1 waiting, 2 ok, 3 failed
        private static RenderTexture _probeRt;
        private static Texture2D _probeSrc;
        private static readonly Action<AsyncGPUReadbackRequest> ProbeDone = OnProbe;

        private static bool BlitProbeOk()
        {
            if (_probe >= 2) return _probe == 2;
            if (_probe == 1) return false;
            if (RtFrame.MulMat == null) return false;                       // MULTIPLY itself is off then (BlitMode stays, want = false)
            if (!SystemInfo.supportsAsyncGPUReadback) { _probe = 3; RtModule.Log("[sun] ray-traced shadow edges off: no GPU readback for the blit check on this device"); return false; }
            _probe = 1;
            _probeSrc = new Texture2D(4, 4, TextureFormat.RGBA32, false, true) { name = "SPT-Redstone RT sun edge probe", hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point };
            var px = new Color32[16];
            for (int i = 0; i < 16; ++i) px[i] = (i & 1) == 0 ? new Color32(128, 128, 128, 255) : new Color32(128, 128, 128, 128);
            _probeSrc.SetPixels32(px); _probeSrc.Apply(false, false);
            _probeRt = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "SPT-Redstone RT sun edge probe", hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point };
            _probeRt.Create();
            var cb = new CommandBuffer { name = "SPT-Redstone RT sun edge probe" };
            cb.SetRenderTarget(_probeRt);
            cb.ClearRenderTarget(false, true, new Color(0.25f, 0.25f, 0.25f, 0.25f));
            cb.Blit(_probeSrc, _probeRt, RtFrame.MulMat);
            Graphics.ExecuteCommandBuffer(cb);
            cb.Release();
            AsyncGPUReadback.Request(_probeRt, 0, TextureFormat.RGBA32, ProbeDone);
            return false;
        }

        private static void OnProbe(AsyncGPUReadbackRequest r)
        {
            try
            {
                if (r.hasError) { _probe = 3; RtModule.Log("[sun] ray-traced shadow edges off: the blit check's readback failed"); return; }
                var d = r.GetData<byte>(0);
                bool ok = ProbeResult(d[0], d[4], out string why);   // texel 0: a 1, texel 1: a 0.5
                _probe = ok ? 2 : 3;
                RtModule.Log(ok ? "[sun] ray-traced shadow edges: blit check ok (" + why + ")" : "[sun] ray-traced shadow edges off: the sun blit does not carry the edge layout (" + why + ")");
            }
            catch (Exception e) { _probe = 3; RtModule.Log("[sun] ray-traced shadow edges off: blit check failed (" + e.Message + ")"); }
            finally
            {
                if (_probeRt != null) { _probeRt.Release(); UnityEngine.Object.Destroy(_probeRt); _probeRt = null; }
                if (_probeSrc != null) { UnityEngine.Object.Destroy(_probeSrc); _probeSrc = null; }
            }
        }

        /// <summary>The probe's expected bytes: rgb a + dst (1 - a) with dst 0.25: 128 (a 1) and 96 (a 0.5), within 3.</summary>
        internal static bool ProbeResult(byte opaque, byte half, out string why)
        {
            why = "red " + opaque + " (128 expected), " + half + " (96 expected)";
            return Math.Abs(opaque - 128) <= 3 && Math.Abs(half - 96) <= 3;
        }

        /// <summary>Unity's directional-light shadow map size (manual "Shadow mapping": NextPowerOfTwo(pixel size x quality multiplier
        /// x 3.8), at most 4096; multipliers Low 0.125, Medium 0.25, High 0.5, Very High 1). A light's own resolution overrides the
        /// quality level; a custom resolution wins.</summary>
        internal static int ShadowMapSize(int qualityRes, int lightRes, int custom, int pixelSize, int maxTex)
        {
            if (custom > 0) return Mathf.Min(NextPow2(custom), Mathf.Max(maxTex, 1));
            int q = lightRes >= 0 ? lightRes : qualityRes;
            float mult = q <= 0 ? 0.125f : q == 1 ? 0.25f : q == 2 ? 0.5f : 1f;
            int s = NextPow2(Mathf.Max(1, (int)(pixelSize * mult * 3.8f)));
            return Mathf.Min(s, Mathf.Min(4096, maxTex > 0 ? maxTex : 4096));
        }

        /// <summary>Smallest power of two >= v (managed; Mathf.NextPowerOfTwo is an engine call).</summary>
        internal static int NextPow2(int v) { int p = 1; while (p < v && p < (1 << 30)) p <<= 1; return p; }

        /// <summary>Per-cascade resolution: 2 and 4 cascades share the atlas 2 x 2.</summary>
        internal static int CascadeRes(int size, int cascades) => cascades >= 2 ? Mathf.Max(1, size / 2) : Mathf.Max(1, size);

        internal static float MaxRatio4(Vector3 s)
        {
            float a = Mathf.Max(s.x, 1e-3f), b = Mathf.Max(s.y, a), c = Mathf.Max(s.z, b);
            return Mathf.Max(b / a, Mathf.Max(c / b, 1f / c));
        }

        /// <summary>The game's blur in render pixels at a view depth equal to its cascade's far edge.</summary>
        internal static float K(float texels, int w, int h, int resC)
        {
            float aspect = h > 0 ? (float)w / h : 1f;
            return texels * Mathf.Sqrt(1f + aspect * aspect) * h / Mathf.Max(resC, 1);
        }

        /// <summary>knobs.z: bits 0..3 mode, 4..7 band px, 8..15 K x 8, 16..25 cascade-0 far edge x 10 m, 26..31 shadow distance / 4 m.
        /// Each field is clamped (K and the edge rounded up: a larger blur only weakens the select).</summary>
        internal static uint Pack(uint mode, int band, float k, float f0, float dist)
        {
            uint kb = (uint)Mathf.Clamp(Mathf.CeilToInt(k * 8f), 1, 255);
            uint fb = (uint)Mathf.Clamp(Mathf.CeilToInt(f0 * 10f), 1, 1023);
            uint db = (uint)Mathf.Clamp(Mathf.RoundToInt(dist / 4f), 0, 63);
            return (mode & 0xFu) | ((uint)Mathf.Clamp(band, 0, 15) << 4) | (kb << 8) | (fb << 16) | (db << 26);
        }

        // ------------------------------------------------------------------------------------------------ haze -> sun size
        private static float _radDeg = -1f, _lastT = -1f, _readAt = -100f, _fogW, _fogginess, _logAt = -100f, _loggedDeg = -1f;
        private static int _frame = -1;
        private static Camera _todCam;
        private static TOD_Scattering _tod;

        /// <summary>The sun's angular radius in radians for this frame (main view and scope view get the same value).</summary>
        internal static float RadiusRad(Camera cam)
        {
            float baseDeg = RtFrame.F(RtConfig.SunAngularRadiusDeg, 0.27f);
            if (_hazeFailed || !RtFrame.B(SizeFollowsHaze, true)) { _radDeg = -1f; return baseDeg * Mathf.Deg2Rad; }
            if (Time.frameCount == _frame && _radDeg >= 0f) return _radDeg * Mathf.Deg2Rad;
            _frame = Time.frameCount;
            float target = baseDeg;
            try
            {
                float now = Time.unscaledTime;
                if (now - _readAt >= 0.5f) { _readAt = now; ReadWeather(); }
                float beta = HazeDensity(cam);
                target = RadiusDeg(baseDeg, RtFrame.F(HazyRadiusDeg, 1.5f), Haze(beta, _fogginess));
                if (_radDeg < 0f || _lastT < 0f) _radDeg = target;
                else _radDeg = Smooth(_radDeg, target, Mathf.Max(0f, now - _lastT), SmoothSeconds);
                _lastT = now;
                if (Mathf.Abs(_radDeg - _loggedDeg) > 0.05f && now - _logAt > 10f)
                {
                    _logAt = now; _loggedDeg = _radDeg;
                    RtModule.Log("[sun] size follows haze: radius " + _radDeg.ToString("0.###", CultureInfo.InvariantCulture) + " deg (haze density "
                                 + beta.ToString("0.#####", CultureInfo.InvariantCulture) + ", fogginess " + _fogginess.ToString("0.##", CultureInfo.InvariantCulture) + ")");
                }
            }
            catch (Exception e) { RtModule.Log("[sun] size follows haze off for this session (" + e.Message + ")"); _hazeFailed = true; _radDeg = -1f; return baseDeg * Mathf.Deg2Rad; }
            return _radDeg * Mathf.Deg2Rad;
        }

        private static float HazeDensity(Camera cam)
        {
            if (cam != null && !ReferenceEquals(cam, _todCam)) { _todCam = cam; _tod = cam.GetComponent<TOD_Scattering>(); }   // once per camera
            if (_tod != null && _tod.isActiveAndEnabled) return _tod.GlobalDensity;   // what the player sees (our weather fog included); the MBOIT flag is set on maps that still draw the TOD fog (glass fog only with an active WindowsManager), so it is not a test
            return _fogW;                                                                 // MBOIT maps / no TOD scattering: the weather's fog weight
        }

        private static void ReadWeather()
        {
            _fogW = 0f; _fogginess = 0f;
            WeatherController wc = WeatherController.Instance;
            if (wc != null && wc.WeatherCurve != null)
            {
                float mul = wc.FogMultyplyer != null ? wc.FogMultyplyer.Evaluate(wc.SunHeight) : 1f;
                _fogW = RtSunShafts.FogW(wc.WeatherCurve.Fog, mul);
            }
            if (TOD_Sky.Instantiated)
            {
                TOD_Sky s = TOD_Sky.Instance;
                if (s != null && s.Atmosphere != null) _fogginess = Mathf.Clamp01(s.Atmosphere.Fogginess);
            }
        }

        /// <summary>Haze 0..1: the density between the game's "no fog" and the weather fog cap, combined with 30 % of Fogginess.</summary>
        internal static float Haze(float density, float fogginess)
        {
            float tf = Mathf.Clamp01((density - HazeClear) / (HazeFull - HazeClear));
            return 1f - (1f - tf) * (1f - FogginessWeight * Mathf.Clamp01(fogginess));
        }

        internal static float RadiusDeg(float baseDeg, float hazyDeg, float haze) => baseDeg + Mathf.Max(0f, hazyDeg - baseDeg) * Mathf.Clamp01(haze);

        /// <summary>Exponential approach with time constant tau, frame-rate independent.</summary>
        internal static float Smooth(float cur, float target, float dt, float tau) => target + (cur - target) * Mathf.Exp(-dt / Mathf.Max(tau, 1e-3f));
    }
}
