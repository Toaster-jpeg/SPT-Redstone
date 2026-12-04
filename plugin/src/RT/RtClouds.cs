// RtClouds.cs - 1.4 cloud shadows in ray tracing, C# part (export 54 RtSetCloudCookie, event 0x740B
// RT_EVENT_CLOUD_PREWARM, RT_SHARED_CLOUD 10, cb gCloud rows through RtFrameExt; the native side samples t25).
// Also binds the 1.4 sky, sun and thermal settings (Bind: one line in RtConfig.Bind).
//
// Game facts (decompiled EFT.Rendering.Clouds.CloudController / CloudLayerRenderer): the game's
// cloud shadows are the sun light's cookie. CloudController (Camera.onPreRender) sets sun.cookie = the "Cloud Shadows" render
// texture (DefaultHDR, N x N, N = 128 / 256 / 512, repeat, bilinear) and sun.cookieSize = CloudLayer.ShadowSize (500 m); the
// bake (compute "BakeCloudShadows", command buffer at BeforeGBuffer, every frame) projects along the light's right / up axes and
// calls IncrementUpdateCount. Unity applies the cookie in the deferred directional pass with the light matrix
// T(0.5, 0.5, 0) * S(1/size, 1/size, 0) * worldToLight (UnityPlayer.dll CalculateLightMatrix; RtFrameExt.cs header).
//
// Per frame (RtFrame.TickGuarded, Update, only when the main view is ready this frame):
//   1. setting on, the DLL has "cloud-shadows" + "frame-ext", the chosen sun light gives light and has a 2D square cookie;
//   2. the cookie side N differs from the stored one: RtSetCloudCookie(N, R8) + RT_EVENT_CLOUD_PREWARM, no copy for
//      SettleFrames frames (the render thread re-creates RT_SHARED_CLOUD; nothing may be copied into the old texture);
//   3. RtGetSharedTexture(10) wrapped as an external R8 Texture2D (re-wrapped when the pointer changes; NULL = ask again, at most
//      every RetrySeconds);
//   4. when the cookie was re-baked (updateCount) or replaced: Blit cookie.r -> owned R8 RT, CopyTexture -> shared 10. This
//      copies the bake of the previous frame, made with the light transform read here (TOD_Sky moves the light in LateUpdate);
//   5. the rows (RtCloudMath.Rows) and both CLOUD bits into RtFrameExt; RtFrame submits the block.
// Use-after-free rule: copies run only on frames the main view is ready (RtFrame pauses through every PREWARM) and never within
// SettleFrames of our own CLOUD_PREWARM. Assumption for the native side: RT_SHARED_CLOUD's pointer changes only at
// RT_EVENT_CLOUD_PREWARM, at a re-create that bumps RtGetSharedGeneration, or at RELEASE_SCENE.
// Once per cookie: one AsyncGPUReadback logs the cookie's channel statistics ([clouds] line: which channel carries the shadow).
// Main thread only; no allocation on a steady frame.
// 1.4: no render-thread sync in this path. The R8 copy target is made without GetNativeTexturePtr (its pointer was
// never used; RtFrame.Own asked for it, and that call waits for the render thread: 22.7 ms in the first cloud frame of a Woods raid,
// the render thread being busy with the frame re-create then). It is made while the cloud texture settles, the statistics readback
// is issued a frame after the first copy, and the first copy logs its main-thread time ("[clouds] first copy" line).
using System;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtClouds
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<float> Strength;

        /// Rows and CLOUD bits were set this frame (overlay, [stats]).
        internal static bool Active;
        /// Why not active (constant strings; "" = active).
        internal static string Why = "not started";
        /// The cookie side stored with RtSetCloudCookie (0 = none yet).
        internal static int Size;
        internal static long Copies;

        private const int SettleFrames = 4;           // the main thread runs at most about 2 frames ahead of the render thread
        private const float RetrySeconds = 5f, LogGap = 2f;
        private static bool _pending;
        private static int _pendingFrame;
        private static float _retryAt, _logAt = -100f;
        private static int _refusedN = -1;
        private static IntPtr _ptr;
        private static Texture2D _ext;
        private static RenderTexture _r8;
        private static uint _lastCount;
        private static Texture _lastCookie, _readCookie;
        private static CommandBuffer _cb;
        private static string _lastLogged;
        private static bool _toldError, _toldWrap;

        // reasons (constant strings: no per-frame allocation)
        private const string WhyDll = "this ToastRT.dll has no cloud shadows", WhySetting = "setting off", WhyStrength = "strength 0",
                             WhyNoSun = "no sun light", WhyUnlit = "sun gives no light", WhyNoCookie = "the sun light has no cloud cookie",
                             WhyShape = "cookie not a square 2D texture of at most 1024", WhyFormat = "cookie format without a red channel",
                             WhyCopy = "no texture copy on this device", WhyPreparing = "preparing the cloud texture",
                             WhyNoShared = "no cloud texture from the native part", WhyOwn = "could not make the copy texture",
                             WhyRequest = "the native part refused the cloud texture size", WhyError = "off after an error", WhyPaused = "ray tracing paused";

        // ------------------------------------------------------------------------------------------------ settings
        /// <summary>The 1.4 sky, sun and thermal settings (one Bind line in RtConfig.Bind, after the sun section's rows). Idempotent.</summary>
        internal static void Bind(ConfigFile c)
        {
            int o = 450;
            ConfigDescription D(string t, AcceptableValueBase r = null) => new ConfigDescription(t, r, new Redstone.ConfigurationManagerAttributes { Order = o-- });
            // the section constant at every call: the member check reads each Bind's section and key as string literals
            Enabled = c.Bind(RtConfig.S3, "Cloud shadows in ray tracing", true, D(
                "Moving cloud shadows also darken the ray-traced bounce light and sun shafts, as they darken the game's own sunlight. Very small cost. " +
                "Off = no cloud shadows in the ray-traced light (as in 1.3). On in every Quality preset."));
            Strength = c.Bind(RtConfig.S3, "Cloud shadow strength", 1f, D(
                "How dark the cloud shadows are in the ray-traced light (1 = as dark as the game's own cloud shadows, 0 = none). No cost.",
                new AcceptableValueRange<float>(0f, 1f)));
            RtSunSteps.ResetOnSteps = c.Bind(RtConfig.S3, "Sun steps reset sun history", true, D(
                "When the sun jumps (the switch between day and night, a time skip), the ray-traced sun shadows start fresh instead of " +
                "smearing from the old position. The small steps of lower shadow quality settings are too small to need it. No cost."));
            RtAmbient.RemoveLeftover = c.Bind(RtConfig.S1, "Remove leftover game sky ambient", true, D(
                "On maps where the game adds an extra sky glow on top of its own lighting, leave it out while ray-traced bounce light is drawn " +
                "(the ray tracing already brings the sky light). No cost. Off = keep the game's extra glow (as in 1.3)."));
            RtCamera.SnowSeesRt = c.Bind(RtConfig.S3, "Winter snow sees ray-traced sun shadows", true, D(
                "In winter, the snow's glitter is hidden in shade. On = it also uses the ray-traced sun shadows (shade the game does not " +
                "draw itself). Winter maps only. No cost. Off = only the game's own shade hides it (as in 1.3)."));
            RtStencilMask.Test = c.Bind(RtScope.STest, "Test: first-person motion from the game hands mask", false, D(
                "For testing: the bounce light tells your own hands and weapon apart from the world by the game's own mask instead of " +
                "by distance. Applies after a short pause. Off = as before."));
            RtNotices.ThermalPause = c.Bind(RtConfig.S1, "Pause GI and reflections under thermal", true, D(
                "Ray tracing pauses while thermal vision is on: the thermal picture replaces the lighting, so it would only cost time. " +
                "Off = keep ray tracing running under thermal vision."));
        }

        // ------------------------------------------------------------------------------------------------ per frame
        /// <summary>RtFrame.TickGuarded, once per frame after the main view was made ready, before RtFrameExt.Submit. Never throws.</summary>
        internal static void Frame(Light sun)
        {
            try { FrameInner(sun); }
            catch (Exception e)
            {
                Off(WhyError);
                if (!_toldError) { _toldError = true; RtModule.Log("[clouds] off after an error (ray tracing continues): " + e.GetType().Name + ": " + e.Message); }
            }
        }

        /// <summary>RtFrame's off / pause paths: no rows this frame (the shared texture is kept). Never throws.</summary>
        internal static void Pause()
        {
            if (Active || !ReferenceEquals(Why, WhyPaused)) { Active = false; Why = WhyPaused; }
            try { RtFrameExt.CloudOff(); } catch (Exception) { }
        }

        private static void FrameInner(Light sun)
        {
            Texture cookie;
            string why = Wanted(sun, out cookie);
            if (why != null) { Off(why); return; }
            int n = cookie.width;
            if (n != Size)
            {
                if (n == _refusedN && Time.unscaledTime < _retryAt) { Off(WhyRequest); return; }   // refused: ask again after RetrySeconds
                Request(n);
                Off(Size == n ? WhyPreparing : WhyRequest);
                return;
            }
            if (_pending)
            {
                if (!CopyTarget(n)) { Off(WhyOwn); return; }   // made while the cloud texture settles (no copy into it yet)
                if (Time.frameCount - _pendingFrame < SettleFrames) { Off(WhyPreparing); return; }
                _pending = false;
            }
            IntPtr p = RtNative.RtGetSharedTexture(RtNative.SharedCloud);
            if (p == IntPtr.Zero)
            {
                DropWrap();
                float now = Time.unscaledTime;
                if (now >= _retryAt) { _retryAt = now + RetrySeconds; Request(n); }   // released (raid end) or not made: ask again
                Off(WhyNoShared);
                return;
            }
            long t0 = _firstCopyLogged ? 0 : System.Diagnostics.Stopwatch.GetTimestamp(), t1 = t0, t2 = t0;   // first-copy timing
            if (p != _ptr || _ext == null)
            {
                _ext = RtFrame.WrapExt(_ext, p, n, n, true, "SPT-Redstone RT Cloud", TextureFormat.R8);
                _ptr = p;
                _lastCookie = null;   // copy again into the new texture
                if (!_toldWrap) { _toldWrap = true; RtModule.Log("[clouds] shared cloud texture " + n + "x" + n + " R8 wrapped"); }
            }
            if (!_firstCopyLogged) t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!CopyTarget(n)) { Off(WhyOwn); return; }   // (was RtFrame.Own: + GetNativeTexturePtr, a render-thread sync)
            if (!_firstCopyLogged) t2 = System.Diagnostics.Stopwatch.GetTimestamp();

            uint count = cookie.updateCount;
            if (!ReferenceEquals(cookie, _lastCookie) || count != _lastCount)
            {
                if (_cb == null) _cb = new CommandBuffer { name = "SPT-Redstone RT cloud copy" };
                _cb.Clear();
                _cb.Blit(cookie, _r8);          // the cookie's red channel (1 = lit) into R8
                _cb.CopyTexture(_r8, _ext);     // into RT_SHARED_CLOUD (read by the native side at this frame's FRAME_BEGIN or later)
                Graphics.ExecuteCommandBuffer(_cb);
                _lastCookie = cookie; _lastCount = count;
                Copies++;
                if (!_firstCopyLogged)
                {
                    _firstCopyLogged = true;
                    long t3 = System.Diagnostics.Stopwatch.GetTimestamp();
                    double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    RtModule.Log("[clouds] first copy: main thread " + ((t3 - t0) * f).ToString("0.00", Inv) + " ms (wrap " + ((t1 - t0) * f).ToString("0.00", Inv)
                                 + ", copy target " + ((t2 - t1) * f).ToString("0.00", Inv) + ", copy " + ((t3 - t2) * f).ToString("0.00", Inv)
                                 + "); no render-thread sync (no native pointer asked for), statistics readback asynchronous one frame later");
                }
            }

            Transform t = sun.transform;
            Vector3 right = t.right, up = t.up;
            float inv; Vector2 off;
            RtCloudMath.Rows(right, up, t.position, sun.cookieSize, out inv, out off);
            float s = RtFrame.F(Strength, 1f);
            RtFrameExt.Cloud(s, inv, off, right, up);
            RtFrameExt.Set(RtNative.ExtCloudSunAtHit | RtNative.ExtCloudShafts, true);
            Active = true;
            if (Why.Length > 0) { Why = ""; LogState(); }
            // The statistics readback a frame after the first copy of this cookie (never in the frame of the copy set-up)
            if (!ReferenceEquals(cookie, _readCookie))
            {
                if (!ReferenceEquals(cookie, _readWait)) { _readWait = cookie; _readWaitFrame = Time.frameCount; }
                else if (Time.frameCount > _readWaitFrame) { _readWait = null; Readback(cookie, sun.cookieSize); }
            }
        }

        // ---- the owned R8 copy target, without its native pointer (nothing reads it: the copy goes by command buffer) ----
        private static Texture _readWait;
        private static int _readWaitFrame;
        private static bool _firstCopyLogged;
        private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

        private static bool CopyTarget(int n)
        {
            if (_r8 != null && _r8.width == n && _r8.height == n && _r8.IsCreated()) return true;
            if (_r8 != null) { try { if (_r8.IsCreated()) _r8.Release(); UnityEngine.Object.Destroy(_r8); } catch (Exception) { } _r8 = null; }
            if (n < 1) return false;
            // as RtFrame.Own made it (one level, no depth, linear R8, point filter), minus GetNativeTexturePtr
            var desc = new RenderTextureDescriptor(n, n, RenderTextureFormat.R8, 0, 1, RenderTextureReadWrite.Linear) { autoGenerateMips = false, useMipMap = false };
            RenderTexture made;
            try { made = new RenderTexture(desc); }
            catch (Exception e) { RtModule.Log("[clouds] no texture description for the cloud copy " + n + "x" + n + " R8: " + e.Message); return false; }
            made.name = "SPT-Redstone RT Cloud copy";
            made.anisoLevel = 0;
            made.filterMode = FilterMode.Point;
            if (!made.Create()) { UnityEngine.Object.Destroy(made); RtModule.Log("[clouds] could not create the cloud copy " + n + "x" + n + " R8"); return false; }
            _r8 = made;
            return true;
        }

        private static string Wanted(Light sun, out Texture cookie)
        {
            cookie = null;
            if (!RtHost.HasNativeFeature(RtNative.FeatureCloudShadows) || !RtHost.HasNativeFeature(RtNative.FeatureFrameExt)) return WhyDll;
            if (!RtFrame.B(Enabled, false)) return WhySetting;
            if (RtFrame.F(Strength, 1f) <= 0f) return WhyStrength;
            if (sun == null) return WhyNoSun;
            if (!RtFrame.SunLit(sun)) return WhyUnlit;
            cookie = sun.cookie;
            if (cookie == null) return WhyNoCookie;
            if (cookie.dimension != TextureDimension.Tex2D || cookie.width != cookie.height || cookie.width < 1 || cookie.width > RtNative.CloudMax) return WhyShape;
            if (!RedChannel(cookie)) return WhyFormat;
            if ((SystemInfo.copyTextureSupport & CopyTextureSupport.RTToTexture) == 0) return WhyCopy;
            return null;
        }

        // Alpha-only textures read (0, 0, 0, a): their red channel is not the shadow.
        private static bool RedChannel(Texture t)
        {
            if (t is RenderTexture rt) return rt.format != RenderTextureFormat.Depth && rt.format != RenderTextureFormat.Shadowmap;
            if (t is Texture2D t2) return t2.format != TextureFormat.Alpha8;
            return true;
        }

        private static void Request(int n)
        {
            DropWrap();
            int rc = RtNative.SetCloudCookie(n, RtNative.CloudFmtR8);
            if (rc != 0)
            {
                Size = -1;   // never equal to a cookie side
                _refusedN = n; _retryAt = Time.unscaledTime + RetrySeconds;
                if (Time.unscaledTime >= _logAt + LogGap) { _logAt = Time.unscaledTime; RtModule.Log("[clouds] RtSetCloudCookie(" + n + ", R8) returned " + rc + ": cloud shadows off"); }
                return;
            }
            RtHost.Issue(RtNative.EventCloudPrewarm, IntPtr.Zero);
            Size = n;
            _pending = true;
            _pendingFrame = Time.frameCount;
            _retryAt = Time.unscaledTime + RetrySeconds;   // a NULL texture right after the settle frames is asked for again only after this
            RtModule.Log("[clouds] cloud texture " + n + "x" + n + " R8 requested (RT_EVENT_CLOUD_PREWARM, frame " + Time.frameCount + ")");
        }

        // Forget the wrapped texture (its native texture may be re-created): nothing is copied until it is wrapped again.
        private static void DropWrap()
        {
            _ptr = IntPtr.Zero;
            _lastCookie = null;
            if (_ext != null) { UnityEngine.Object.Destroy(_ext); _ext = null; }
        }

        private static void Off(string why)
        {
            Active = false;
            RtFrameExt.CloudOff();
            if (!ReferenceEquals(why, Why)) { Why = why; LogState(); }
        }

        private static void LogState()
        {
            float now = Time.unscaledTime;
            if (ReferenceEquals(Why, WhyPaused) || ReferenceEquals(_lastLogged, Why) || Why.Length > 0 && now < _logAt + LogGap) return;   // a pause is silent; "on" always
            _logAt = now; _lastLogged = Why;
            RtModule.Log(Why.Length == 0 ? "[clouds] on: the game's cloud shadows reach the ray-traced sun at hits and the sun shafts (strength "
                                           + RtFrame.F(Strength, 1f).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + ")"
                                         : "[clouds] off: " + Why);
        }

        /// [stats] token: "on", "-" (no feature in the DLL) or the reason with '_' for spaces.
        internal static string StatsToken() => Active ? "on" : ReferenceEquals(Why, WhyDll) ? "-" : Why.Replace(' ', '_');

        // ------------------------------------------------------------------------------------------------ one readback per cookie
        private static float _readSize;
        private static RenderTextureFormat _readFmt;
        private static bool _readHalf;
        private static readonly Action<AsyncGPUReadbackRequest> ReadbackDone = OnReadback;

        private static void Readback(Texture cookie, float size)
        {
            _readCookie = cookie;
            if (!SystemInfo.supportsAsyncGPUReadback) { RtModule.Log("[clouds] cookie '" + cookie.name + "' " + cookie.width + "x" + cookie.height + ": no GPU readback on this device"); return; }
            _readSize = size;
            var rt = cookie as RenderTexture;
            _readFmt = rt != null ? rt.format : RenderTextureFormat.Default;
            _readHalf = rt != null && rt.format == RenderTextureFormat.ARGBHalf;
            if (_readHalf) AsyncGPUReadback.Request(cookie, 0, ReadbackDone);                       // raw RGBA half
            else AsyncGPUReadback.Request(cookie, 0, TextureFormat.RGBA32, ReadbackDone);           // 8 bits per channel
        }

        private static void OnReadback(AsyncGPUReadbackRequest r)
        {
            try
            {
                Texture c = _readCookie;
                string head = "[clouds] cookie '" + (c != null ? c.name : "?") + "' " + (c != null ? c.width + "x" + c.height : "?") + " " + (_readHalf ? "ARGBHalf" : _readFmt.ToString())
                              + ", size " + _readSize.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " m";
                if (r.hasError) { RtModule.Log(head + ": GPU readback failed"); return; }
                var st = new RtCloudMath.ChannelStats();
                if (_readHalf)
                {
                    var d = r.GetData<ushort>(0);
                    for (int i = 0; i + 3 < d.Length; i += 4) st.Add(Mathf.HalfToFloat(d[i]), Mathf.HalfToFloat(d[i + 1]), Mathf.HalfToFloat(d[i + 2]), Mathf.HalfToFloat(d[i + 3]));
                }
                else
                {
                    var d = r.GetData<byte>(0);
                    for (int i = 0; i + 3 < d.Length; i += 4) st.Add(d[i] / 255f, d[i + 1] / 255f, d[i + 2] / 255f, d[i + 3] / 255f);
                }
                RtModule.Log(head + ": " + st.Text() + "; ray tracing takes r (1 = lit)");
            }
            catch (Exception e) { RtModule.Log("[clouds] cookie readback failed: " + e.GetType().Name + ": " + e.Message); }
        }
    }

    /// <summary>Pure cloud-cookie maths (no Unity engine calls): unit-tested offline against Unity's light matrix.</summary>
    internal static class RtCloudMath
    {
        /// Unity's directional cookie matrix T(0.5, 0.5, 0) * S(1/size, 1/size, 0) * worldToLight as rows: uv = (dot(P, right),
        /// dot(P, up)) * inv + offset, offset = frac(0.5 - (dot(right, L), dot(up, L)) * inv) (the cookie repeats, so the whole
        /// part does not matter; frac keeps it small for float precision). size <= 1 mm = no cookie (inv 0, offset 0.5).
        internal static void Rows(Vector3 right, Vector3 up, Vector3 lightPos, float cookieSize, out float inv, out Vector2 offset)
        {
            double iv = cookieSize > 1e-3f ? 1.0 / cookieSize : 0.0;
            double ox = 0.5 - ((double)right.x * lightPos.x + (double)right.y * lightPos.y + (double)right.z * lightPos.z) * iv;
            double oy = 0.5 - ((double)up.x * lightPos.x + (double)up.y * lightPos.y + (double)up.z * lightPos.z) * iv;
            inv = (float)iv;
            offset = new Vector2((float)(ox - Math.Floor(ox)), (float)(oy - Math.Floor(oy)));
        }

        /// The shader's lookup (RtFrameExt header): uv of world position p, before the wrap.
        internal static Vector2 Uv(Vector3 p, Vector3 uRow, Vector3 vRow, float inv, Vector2 offset) =>
            new Vector2((p.x * uRow.x + p.y * uRow.y + p.z * uRow.z) * inv + offset.x, (p.x * vRow.x + p.y * vRow.y + p.z * vRow.z) * inv + offset.y);

        /// Per-channel mean / min / max of a readback (allocation-free accumulation; Text allocates once per cookie).
        internal struct ChannelStats
        {
            private double _r, _g, _b, _a; private float _rMin, _rMax, _aMin, _aMax; private int _n; private bool _init;
            internal void Add(float r, float g, float b, float a)
            {
                if (!_init) { _init = true; _rMin = _rMax = r; _aMin = _aMax = a; }
                _r += r; _g += g; _b += b; _a += a; _n++;
                if (r < _rMin) _rMin = r; if (r > _rMax) _rMax = r; if (a < _aMin) _aMin = a; if (a > _aMax) _aMax = a;
            }
            internal string Text()
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                if (_n == 0) return "no texels";
                return "r mean " + (_r / _n).ToString("0.000", inv) + " min " + _rMin.ToString("0.000", inv) + " max " + _rMax.ToString("0.000", inv)
                     + ", g mean " + (_g / _n).ToString("0.000", inv) + ", b mean " + (_b / _n).ToString("0.000", inv)
                     + ", a mean " + (_a / _n).ToString("0.000", inv) + " min " + _aMin.ToString("0.000", inv) + " max " + _aMax.ToString("0.000", inv)
                     + " (" + _n + " texels)";
            }
        }
    }
}
