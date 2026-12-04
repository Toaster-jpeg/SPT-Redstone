// PrismHooks.cs - (1.5): our camera stage in Prism's slot.
//
// A Harmony prefix on PrismEffects.OnRenderImage (the HDR -> LDR step of the raid FPS camera) runs the native camera stage
// (ToastRT.dll Camera.cpp on the D3D11 pass executor, exports 57-61) instead of Prism, and returns false; in every other case
// it returns true and the game's exact Prism runs (the "game path"): setting off, ToastRT not loaded or without the exports,
// the executor KILLED / OFF_FILE, not the raid FPS camera (menus, hideout, other cameras), night vision or thermal on the FPS
// camera, no SSAA propagator targets, or an exception (then off for the session).
// Ours, per frame: SSAAPropagator.GetSourceDestinationHDRToLDR (src = display-size HDR, dst = ARGB32; both random-write in
// the raid path, else the executor's draw mode), native pointers cached per RenderTexture instance (GetNativeTexturePtr syncs
// the render thread: only on a change; the cache is dropped with one RELEASE event when SSAAImpl.RenderTexturesAreChanged
// fires, a cached target is no longer created, or a new target appears), RtD3D11PassSubmit (pass 0, op 2) + RtCameraSubmit for
// slot frameCount & 3, one command buffer IssuePluginEventAndData(CAM), ReleaseSourceDestinationHDRToLDR.
// While the stage runs, the game stages it absorbs are switched off on the FPS camera (UltimateBloom, every BloomAndFlares,
// CC_Vintage) and restored exactly on any fallback: in Tick (Update, outside the render chain), following the same decision
// the prefix makes. Log prefix "[camera]". No allocation per frame on the steady path.
// A second PrismEffects (another camera, seen while a Fika raid loads) used to set the
// decision to "game path" between two FPS-camera frames, so ours and the game path alternated EVERY frame (exposure reset each
// frame, the absorbed stages never switched off, "absorbed game stages 0"). Other instances now keep the game path without
// touching the FPS camera's state (logged once each). The prefix runs first among the PrismEffects.OnRenderImage prefixes
// (Priority.First), so RtPost's prism marks never nest our camera marks. The absorbed stages are logged with their real count
// when they are switched off, held off while ours runs (re-disabled if anything turns them on), and the 30 s line says how
// many are off. While a capture runs, RtPost.CameraFrame copies our input / output as post.prism_in / post.prism_out.
// The exposure fields Prism's skipped OnRenderImageInternal would have refreshed (middle grey, speed) are mirrored from
// EnvironmentManager every frame; the executor runs without its own timestamps (RT_D3D11P_NO_TIMING; the camera stage times 1
// event in 8); the 30 s line adds ev max and the executor's CPU time per event (state swap included).
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class PrismHooks
    {
        // ---- ToastRT.h (pass executor, camera stage)
        internal const int EventCam = 0x7430, EventRelease = 0x7432;
        internal const uint PassEnable = 0x01, PassDraw = 0x02, PassVerify = 0x04, PassSwapState = 0x08, PassNoTiming = 0x10;
        internal const int StatusIdle = 0, StatusOk = 1, StatusKilled = 2, StatusOffFile = 3;
        internal const uint OpCamera = 2;
        internal const uint CamFixedEv = 0x01, CamHold = 0x02, CamReset = 0x04;
        internal const uint PassParamsSize = 72, PassStatsSize = 232, CameraParamsSize = 288, CameraStatsSize = 128;

        [StructLayout(LayoutKind.Sequential)]
        internal struct RtD3D11PassParams   // 72
        {
            public uint structSize, flags;
            public IntPtr texSrc, texDst;
            public int rectX, rectY, rectW, rectH;
            public float knob0, knob1, knob2, knob3;
            public uint op, reserved0, reserved1, reserved2;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct RtD3D11PassStats   // 232
        {
            public uint structSize;
            public int status;
            public uint runs0, runs1, skipped0, skipped1, verifyRuns, verifyMismatches;
            public float gpuMs0, gpuMs1, gpuMsAvg0, gpuMsAvg1, cpuUs0, cpuUs1, cpuUsAvg0, cpuUsAvg1, guardUs0, guardUs1;
            public ulong t0, t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11, t12, t13, t14, t15, t16, t17, t18, t19;   // char text[160]
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct RtCameraParams   // 288
        {
            public uint structSize, flags;
            public IntPtr texLut;
            public float dt;
            public uint frameIndex, colour;
            public float lutAmount, targetLin, calib, evMin, evMax, tauBright, tauDark, pctLo, pctHi, centreSigma, centreFloor, evFixed, glow;
            public float wb0, wb1, wb2, wb3, wb4, wb5, wb6, wb7, wb8, wb9, wb10, wb11;
            public float sat, whiteStart, vigTanX, vigTanY, vigPow, ditherLsb;
            public float game0, game1, game2, game3, game4, game5;
            public float n0, n1, n2, n3, n4, n5, n6, n7, n8, n9, n10, n11, n12, n13, n14, n15, n16, n17, n18, n19, n20, n21, n22, n23;
            public uint neutralCount;
            public float toeLo, toeHi;   // ToastRT.h toeNorm[2] (was reserved[0..1])
            public uint reserved2;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct RtCameraStats   // 128
        {
            public uint structSize;
            public int lutState;
            public uint frames, statsFrame;
            public float ev, evTarget, keyLog2, pLoLog2, pHiLog2, weight;
            public float gpuMs0, gpuMs1, gpuMs2, gpuMs3, gpuMsAvg0, gpuMsAvg1, gpuMsAvg2, gpuMsAvg3;
            public double energyIn, energyOut;
            public uint width, height;
            public ulong t0, t1, t2, t3;   // char text[32]
        }

        private static class Native
        {
            private const string Dll = "ToastRT";
            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr RtD3D11PassGetEventFunc();
            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtD3D11PassSubmit(int pass, int slot, ref RtD3D11PassParams p);
            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtD3D11PassGetStats(ref RtD3D11PassStats s);
            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtCameraSubmit(int slot, ref RtCameraParams p);
            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int RtCameraGetStats(ref RtCameraStats s);
        }

        // ---- reasons (constant strings: no allocation when nothing changes)
        private const string WhySetting = "setting off", WhyNotLoaded = "ToastRT.dll not loaded", WhyExports = "exports missing",
                             WhyNotRaid = "not the raid camera", WhyNvg = "night vision", WhyThermal = "thermal", WhyPropagator = "no SSAA propagator targets",
                             WhyException = "exception", WhyUpdate = "module update not running", WhyPointer = "texture pointer missing";

        private static readonly AccessTools.FieldRef<PrismEffects, SSAAPropagator> PropRef = SafeRef();
        private static AccessTools.FieldRef<PrismEffects, SSAAPropagator> SafeRef()
        {
            try { return AccessTools.FieldRefAccess<PrismEffects, SSAAPropagator>("_ssaaPropagator"); } catch (Exception) { return null; }
        }

        internal static bool Installed;
        private static bool _probed, _exports, _dead;
        private static string _exportsWhy = "";
        private static IntPtr _evFn;
        private static CommandBuffer _cb;
        private static RtD3D11PassParams _pp;
        private static RtCameraParams _cp;
        private static RtD3D11PassStats _ps;
        private static RtCameraStats _cs;
        private static int _status;                 // executor status (polled in Tick)
        private static string _killedWhy;           // "native KILLED: <text>" (built when the status changes)
        private static float _nextPoll, _nextStatsLog;

        // per-frame state from Tick (Update)
        private static int _tickFrame = -100;
        private static string _tickWhy = WhySetting;   // null = the stage may run this frame
        private static GameObject _fpsGo;
        private static Camera _fpsCam;
        private static SSAAImpl _ssaa;
        private static CC_Vintage _vintage;

        // decision bookkeeping
        private static bool _ours;                  // the last prefix ran our stage
        private static int _oursFrame = -100;       // frame of the last prefix that ran ours
        private static string _lastWhy = "";        // the last game-path reason logged
        private static bool _activeLogged, _resetNext = true;
        private static int _lastFrameSeen = -1;
        private static readonly HashSet<int> _otherLogged = new HashSet<int>();   // other Prism instances seen (instance id)
        private static int _otherFrames;                                          // their calls (30 s line)

        // absorbed game stages (disabled while ours runs)
        private static bool _absorbed;
        private static readonly List<Behaviour> _absorbedList = new List<Behaviour>(8);
        private static readonly List<bool> _absorbedWas = new List<bool>(8);
        private static readonly List<MonoBehaviour> _scratch = new List<MonoBehaviour>(64);
        private static int _absorbedOn, _reEnabled;   // stages that were on when absorbed; re-disables while held

        // native pointer cache (4 propagator targets)
        private static readonly RenderTexture[] _rt = new RenderTexture[4];
        private static readonly IntPtr[] _rtPtr = new IntPtr[4];
        private static int _rtNext;
        private static bool _releasePending;
        private static Texture _lutTex;
        private static IntPtr _lutPtr;
        private static bool _lutLoadTried;
        private static Texture _lutLoaded;

        /// <summary>RtModule start: the prefix on PrismEffects.OnRenderImage. Never throws.</summary>
        internal static void Install(Harmony h, Action<string> warn)
        {
            try
            {
                var target = AccessTools.DeclaredMethod(typeof(PrismEffects), nameof(PrismEffects.OnRenderImage), new[] { typeof(RenderTexture), typeof(RenderTexture) });
                if (target == null) throw new MissingMethodException("PrismEffects", "OnRenderImage(RenderTexture, RenderTexture)");
                if (PropRef == null) throw new MissingFieldException("PrismEffects", "_ssaaPropagator");
                h.Patch(target, prefix: new HarmonyMethod(AccessTools.Method(typeof(PrismHooks), nameof(Prefix))) { priority = Priority.First });   // before RtPost's prism marks
                Installed = true;
            }
            catch (Exception e) { Installed = false; warn?.Invoke("[camera] prefix on PrismEffects.OnRenderImage not installed (" + e.Message + "): the game's camera stays"); }
            Probe();
            RtModule.Log("[camera] camera stage: prefix " + (Installed ? "on PrismEffects.OnRenderImage" : "NOT installed") + ", native "
                         + (_exports ? "exports 57-61 present" : "unavailable (" + _exportsWhy + ")") + "; setting 'Camera stage' " + (CameraLook.On ? "on" : "off")
                         + ", colour " + (CameraLook.GameColour ? "Game" : "Neutral"));
        }

        // The five exports, called harmlessly (wrong structSize = -22, stats into our struct). Once.
        private static void Probe()
        {
            if (_probed) return;
            _probed = true;
            if (!RtHost.Loaded) { _exports = false; _exportsWhy = "ToastRT.dll not loaded"; return; }
            try
            {
                _evFn = Native.RtD3D11PassGetEventFunc();
                var pp = new RtD3D11PassParams(); Native.RtD3D11PassSubmit(0, 0, ref pp);
                var cp = new RtCameraParams(); Native.RtCameraSubmit(0, ref cp);
                _ps.structSize = PassStatsSize; Native.RtD3D11PassGetStats(ref _ps);
                _cs.structSize = CameraStatsSize; Native.RtCameraGetStats(ref _cs);
                _exports = _evFn != IntPtr.Zero;
                if (!_exports) _exportsWhy = "RtD3D11PassGetEventFunc returned null";
            }
            catch (EntryPointNotFoundException e) { _exports = false; _exportsWhy = "this ToastRT.dll has no camera stage (" + e.Message + ")"; }
            catch (DllNotFoundException e) { _exports = false; _exportsWhy = "ToastRT.dll not found (" + e.Message + ")"; }
            catch (Exception e) { _exports = false; _exportsWhy = e.GetType().Name + ": " + e.Message; }
        }

        // ------------------------------------------------------------------ main thread (RtModule.Update)
        /// <summary>Every frame: the decision inputs, the executor status, the absorbed game stages, the stats line. Never throws.</summary>
        internal static void Tick()
        {
            try
            {
                int f = Time.frameCount;
                float dt = _lastFrameSeen < 0 ? 0f : Time.unscaledDeltaTime;
                _lastFrameSeen = f;
                CameraLook.Tick(dt);
                _tickWhy = Decide();
                _tickFrame = f;
                ApplyAbsorbed(_tickWhy == null && Installed && _ours && f - _oursFrame <= 2);   // follows the last frame's decision
                if (_ours && f - _oursFrame <= 2) StatsLine();
            }
            catch (Exception e) { Die("Tick", e); }
        }

        // Inputs that do not need the Prism instance. null = ours allowed.
        private static string Decide()
        {
            if (_dead) return WhyException;
            if (!CameraLook.On) return WhySetting;
            if (!RtHost.Loaded) return WhyNotLoaded;
            if (!_probed) Probe();
            if (!_exports) return WhyExports;
            PollStatus();
            if (_status == StatusKilled || _status == StatusOffFile) return _killedWhy ?? "native KILLED";
            Camera cam = null;
            if (EFT.CameraControl.CameraManager.Exist) cam = EFT.CameraControl.CameraManager.Instance.Camera;
            if (cam == null || cam.name != "FPS Camera" || cam.stereoEnabled || RtMenu.RaidWorldId() == 0) { SetCamera(null); return WhyNotRaid; }
            SetCamera(cam);
            var cm = EFT.CameraControl.CameraManager.Instance;
            var nv = cm.NightVision;
            if (nv != null && nv.On) return WhyNvg;
            var tv = cm.ThermalVision;
            if (tv != null && tv.On) return WhyThermal;
            var em = EFT.EnvironmentEffect.EnvironmentManager.Instance;
            if (em != null && em.IsMainThermalVisionOn) return WhyThermal;
            return null;
        }

        private static void PollStatus()
        {
            float now = Time.unscaledTime;
            if (now < _nextPoll) return;
            _nextPoll = now + 0.25f;
            _ps.structSize = PassStatsSize;
            if (Native.RtD3D11PassGetStats(ref _ps) != 0) return;
            if (_ps.status != _status)
            {
                _status = _ps.status;
                _killedWhy = _status == StatusKilled || _status == StatusOffFile ? "native " + (_status == StatusKilled ? "KILLED" : "OFF_FILE") + ": " + Text(ref _ps) : null;
            }
        }

        private static void SetCamera(Camera cam)
        {
            if (ReferenceEquals(cam, _fpsCam) && (cam == null || _fpsGo != null)) return;
            RestoreAbsorbed();
            if (!ReferenceEquals(_ssaa, null)) { try { _ssaa.RenderTexturesAreChanged -= OnTexturesChanged; } catch (Exception) { } }
            _ssaa = null; _vintage = null; _fpsGo = null; _fpsCam = cam;
            _lutTex = null; _lutPtr = IntPtr.Zero; _lutLoadTried = false; _lutLoaded = null;
            ClearPointers();
            _resetNext = true;
            if (cam == null) return;
            _fpsGo = cam.gameObject;
            _ssaa = cam.GetComponent<SSAAImpl>();
            if (_ssaa != null) _ssaa.RenderTexturesAreChanged += OnTexturesChanged;
            _vintage = cam.GetComponent<CC_Vintage>();
            CameraLook.ResetIlluminant();
        }

        private static void OnTexturesChanged() { ClearPointers(); }

        private static void ClearPointers()
        {
            bool any = false;
            for (int i = 0; i < _rt.Length; i++) { any |= _rt[i] != null; _rt[i] = null; _rtPtr[i] = IntPtr.Zero; }
            _rtNext = 0;
            if (any) _releasePending = true;
        }

        // UltimateBloom, BloomAndFlares (both instances, by type name: Assembly-CSharp-firstpass) and CC_Vintage off while ours runs.
        // Logged with the real count when switched off / restored; while held, any of them turned on again (by anything) is
        // switched off again (counted in the 30 s line). CC_Sharpen, the screen effects and GradingPostFX stay.
        private static void ApplyAbsorbed(bool want)
        {
            if (want == _absorbed)
            {
                if (want) Hold();
                return;
            }
            if (!want) { RestoreAbsorbed(); return; }
            if (_fpsGo == null) return;
            _absorbedList.Clear(); _absorbedWas.Clear(); _scratch.Clear();
            _absorbedOn = 0; _reEnabled = 0;
            _fpsGo.GetComponents(_scratch);
            string names = "";
            foreach (MonoBehaviour m in _scratch)
            {
                if (m == null) continue;
                string n = m.GetType().FullName;
                if (m is UltimateBloom || m is CC_Vintage || n == "UnityStandardAssets.ImageEffects.BloomAndFlares")
                {
                    _absorbedList.Add(m); _absorbedWas.Add(m.enabled);
                    if (m.enabled) _absorbedOn++;
                    names += (names.Length > 0 ? ", " : "") + m.GetType().Name + (m.enabled ? "" : " (was off)");
                    m.enabled = false;
                }
            }
            _scratch.Clear();
            _absorbed = true;
            RtModule.Log("[camera] absorbed game stages " + _absorbedOn + " (switched off while our stage runs: " + (names.Length > 0 ? names : "none found") + "); kept: CC_Sharpen, screen effects, GradingPostFX");
        }

        private static void Hold()
        {
            for (int i = 0; i < _absorbedList.Count; i++)
            {
                Behaviour b = _absorbedList[i];
                if (b == null || !b.enabled) continue;
                b.enabled = false;
                _absorbedWas[i] = true;   // whoever turned it on wants it on after us
                if (_reEnabled++ == 0) RtModule.Log("[camera] " + b.GetType().Name + " was switched on again while our stage runs: switched off again (counted in the 30 s line)");
            }
        }

        private static void RestoreAbsorbed()
        {
            if (!_absorbed) return;
            int n = 0;
            for (int i = 0; i < _absorbedList.Count; i++)
            {
                try { if (_absorbedList[i] != null) { _absorbedList[i].enabled = _absorbedWas[i]; if (_absorbedWas[i]) n++; } } catch (Exception) { }
            }
            _absorbedList.Clear(); _absorbedWas.Clear();
            _absorbed = false;
            _absorbedOn = 0;
            RtModule.Log("[camera] game stages restored: " + n + " back on");
        }

        // ------------------------------------------------------------------ render chain (Prism's OnRenderImage)
        private static bool Prefix(PrismEffects __instance)
        {
            if (_dead) return true;
            try
            {
                int f = Time.frameCount;
                string why = f - _tickFrame > 2 ? WhyUpdate : _tickWhy;
                if (__instance == null) return true;
                if (_fpsGo != null && __instance.gameObject != _fpsGo) { Other(__instance); return true; }   // not the FPS camera's Prism: no state change
                if (why == null && _fpsGo == null) why = WhyNotRaid;
                if (why != null) { GamePath(why); return true; }
                SSAAPropagator prop = PropRef(__instance);
                if (prop == null || !prop.GetSourceDestinationHDRToLDR(out RenderTexture src, out RenderTexture dst) || src == null || dst == null)
                { GamePath(WhyPropagator); return true; }   // GetSourceDestinationHDRToLDR is idempotent: Prism asks again
                if (!dst.IsCreated()) dst.Create();
                IntPtr ps = Ptr(src), pd = Ptr(dst);
                if (ps == IntPtr.Zero || pd == IntPtr.Zero) { GamePath(WhyPointer); return true; }
                bool game = CameraLook.GameColour;
                IntPtr lut = game ? LutPtr() : IntPtr.Zero;
                MirrorExposureFields(__instance);   // what Prism's skipped OnRenderImageInternal would have assigned
                int slot = f & 3;
                bool reset = _resetNext || !_ours || f - _oursFrame > 2;
                float dt = reset ? 0f : Time.unscaledDeltaTime;
                CameraLook.Build(ref _cp, __instance, _fpsCam, dt, reset, _vintage != null ? _vintage.amount : 0f);
                _cp.texLut = lut;
                bool draw = !dst.enableRandomWrite;
                _pp.structSize = PassParamsSize;
                // No executor timestamps (the camera stage times itself, 1 event in 8): fewer D3D11 queries per frame
                _pp.flags = PassEnable | PassSwapState | PassNoTiming | (CameraLook.Verify != null && CameraLook.Verify.Value ? PassVerify : 0u) | (draw ? PassDraw : 0u);
                _pp.texSrc = ps; _pp.texDst = pd;
                _pp.rectX = _pp.rectY = _pp.rectW = _pp.rectH = 0;
                _pp.knob0 = _pp.knob1 = _pp.knob2 = _pp.knob3 = 0f;
                _pp.op = OpCamera;
                int r1 = Native.RtD3D11PassSubmit(0, slot, ref _pp);
                int r2 = Native.RtCameraSubmit(slot, ref _cp);
                if (r1 == StatusKilled || r1 == StatusOffFile || r2 == StatusKilled || r2 == StatusOffFile)
                { _nextPoll = 0f; PollStatus(); GamePath(_killedWhy ?? "native KILLED"); return true; }
                if (r1 < 0 || r2 < 0) { Die("submit", new InvalidOperationException("RtD3D11PassSubmit " + r1 + ", RtCameraSubmit " + r2)); return true; }
                if (_cb == null) _cb = new CommandBuffer { name = "SPT-Redstone camera" };
                _cb.Clear();
                if (_releasePending) { _cb.IssuePluginEventAndData(_evFn, EventRelease, IntPtr.Zero); _releasePending = false; }
                bool tl = RtPost.MarksOn;   // post-chain timer / timeline marks 36 / 37 around our event (stage 9 "camera")
                if (tl) _cb.IssuePluginEventAndData(RtHost.EventFunc, RtTimeline.EventTlMark, (IntPtr)RtPost.MCamera);
                _cb.IssuePluginEventAndData(_evFn, EventCam, (IntPtr)slot);
                if (tl) _cb.IssuePluginEventAndData(RtHost.EventFunc, RtTimeline.EventTlMark, (IntPtr)(RtPost.MCamera + 1));
                Graphics.ExecuteCommandBuffer(_cb);
                RtPost.CameraFrame(__instance, src, dst);   // post.prism_in / prism_out of a capture = our input / output
                prop.ReleaseSourceDestinationHDRToLDR(src, dst);
                _resetNext = false;
                if (!_ours || !_activeLogged) LogOn(draw, game);
                _ours = true; _oursFrame = f; _lastWhy = "";
                return false;
            }
            catch (Exception e) { Die("the camera stage", e); return true; }
        }

        // PrismEffects.OnRenderImageInternal (skipped while ours runs) starts by copying EnvironmentManager's exposure speed and
        // middle grey into its fields; without it they stayed at the last game-path frame's values for everything that reads them
        // (our indoor share, LookState's middle_grey, RtDiag). Same two assignments, same source.
        private static void MirrorExposureFields(PrismEffects p)
        {
            var em = EFT.EnvironmentEffect.EnvironmentManager.Instance;
            if (em == null) return;
            p.exposureSpeed = em.PrismExposureSpeed;
            p.exposureMiddleGrey = em.PrismExposureOffset;
        }

        // Another PrismEffects instance (not the FPS camera): the game's Prism runs for it; logged once per instance
        private static void Other(PrismEffects p)
        {
            _otherFrames++;
            int id = p.GetInstanceID();
            if (_otherLogged.Count < 16 && _otherLogged.Add(id))
            {
                Camera c = null;
                try { c = p.GetComponent<Camera>(); } catch (Exception) { }
                RtModule.Log("[camera] another PrismEffects ('" + p.gameObject.name + "', camera " + (c != null ? "'" + c.name + "' " + (c.enabled ? "on" : "off") : "none")
                             + ", scene '" + p.gameObject.scene.name + "') keeps the game's camera; the FPS camera's stage is not affected (logged once per instance)");
            }
        }

        private static void GamePath(string why)
        {
            if (_ours || why != _lastWhy) RtModule.Log("[camera] game path: " + why);   // transitions and reason changes only
            _lastWhy = why;
            _ours = false;
            _activeLogged = false;
            _resetNext = true;
        }

        private static void LogOn(bool draw, bool game)
        {
            _activeLogged = true;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string lut = !game ? "none (neutral colour)" : _lutTex != null ? _lutTex.name + " " + _lutTex.width + "x" + _lutTex.height : "none";
            RtModule.Log("[camera] on: colour " + (game ? "Game" : "Neutral") + ", glow " + _cp.glow.ToString("0.###", inv) + ", verify "
                         + ((_pp.flags & PassVerify) != 0 ? "on" : "off") + ", " + (draw ? "draw" : "compute") + ", LUT " + lut
                         + ", target " + _cp.targetLin.ToString("0.#####", inv) + " x calib " + _cp.calib.ToString("0.###", inv)
                         + ", ev max " + _cp.evMax.ToString("0.###", inv) + "; the game's bloom / flares / LUT switch off from the next frame");   // the count is logged when they are
            _nextStatsLog = Time.unscaledTime + 30f;
        }

        private static void StatsLine()
        {
            float now = Time.unscaledTime;
            if (now < _nextStatsLog) return;
            _nextStatsLog = now + 30f;
            _cs.structSize = CameraStatsSize;
            if (Native.RtCameraGetStats(ref _cs) != 0) return;
            _ps.structSize = PassStatsSize; Native.RtD3D11PassGetStats(ref _ps);   // fresh executor CPU times for the line
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            RtModule.Log("[camera] ev " + _cs.ev.ToString("0.00", inv) + " (target " + _cs.evTarget.ToString("0.00", inv) + ", max " + _cp.evMax.ToString("0.00", inv) + "), key " + _cs.keyLog2.ToString("0.00", inv)
                         + " (p " + _cs.pLoLog2.ToString("0.00", inv) + ".." + _cs.pHiLog2.ToString("0.00", inv) + "), gpu ms meter " + Ms(_cs.gpuMsAvg0) + " glow " + Ms(_cs.gpuMsAvg1)
                         + " final " + Ms(_cs.gpuMsAvg2) + " total " + Ms(_cs.gpuMsAvg3) + ", cpu us event " + _ps.cpuUsAvg0.ToString("0.0", inv) + " (state swap " + _ps.guardUs0.ToString("0.0", inv) + "), LUT " + (_cs.lutState == 1 ? "in use" : _cs.lutState < 0 ? "refused" : "none")
                         + ", frames " + _cs.frames + ", " + _cs.width + "x" + _cs.height + "; d3d11pass status " + _ps.status + ", verify " + _ps.verifyRuns + " runs "
                         + _ps.verifyMismatches + " mismatches, day " + CameraLook.DayNow.ToString("0.00", inv) + ", indoor " + CameraLook.IndoorNow.ToString("0.00", inv)
                         + (CameraLook.GameColour ? "" : ", white balance " + (CameraLook.WbValid ? "on" : "identity"))
                         + ", absorbed " + _absorbedOn + " of " + _absorbedList.Count + (_reEnabled > 0 ? " (re-disabled " + _reEnabled + "x)" : "")
                         + (_otherFrames > 0 ? ", other Prism calls " + _otherFrames : ""));
            _otherFrames = 0;
        }

        private static string Ms(float v) => v < 0f ? "-" : v.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);

        private static IntPtr Ptr(RenderTexture rt)
        {
            for (int i = 0; i < _rt.Length; i++)
            {
                if (!ReferenceEquals(_rt[i], rt)) continue;
                if (rt.IsCreated() && _rtPtr[i] != IntPtr.Zero) return _rtPtr[i];
                ClearPointers();   // released / re-created: every pointer again, the native views dropped (RELEASE)
                break;
            }
            if (!rt.IsCreated()) rt.Create();
            IntPtr p = rt.GetNativeTexturePtr();
            if (p == IntPtr.Zero) return p;
            if (_rt[_rtNext] != null) _releasePending = true;   // a target left the set (resize): drop the native views of the old ones
            _rt[_rtNext] = rt; _rtPtr[_rtNext] = p;
            _rtNext = (_rtNext + 1) % _rt.Length;
            return p;
        }

        private static IntPtr LutPtr()
        {
            if (_vintage == null) return IntPtr.Zero;
            Texture t = _vintage.lookupTexture;
            if (t == null)
            {
                if (!_lutLoadTried && _vintage.filter != CC_Vintage.Filter.None)
                {
                    _lutLoadTried = true;   // the game loads it lazily in its own OnRenderImage, which may never have run
                    try { _lutLoaded = UnityResourcesProxy.Load<Texture2D>("Instagram/" + _vintage.filter.ToString()); } catch (Exception) { _lutLoaded = null; }
                }
                t = _lutLoaded;
            }
            if (t == null) return IntPtr.Zero;
            if (!ReferenceEquals(t, _lutTex)) { _lutTex = t; _lutPtr = t.GetNativeTexturePtr(); }
            return _lutPtr;
        }

        private static void Die(string where, Exception e)
        {
            if (_dead) return;
            _dead = true;
            try { RestoreAbsorbed(); } catch (Exception) { }
            _ours = false;
            RtModule.Log("[camera] game path: exception in " + where + " (the camera stage is off for this session; the game's camera is used): " + e);
            _lastWhy = WhyException;
        }

        /// <summary>The NUL-terminated text of a stats struct (only on a status change). Allocates the string.</summary>
        internal static string Text(ref RtD3D11PassStats s)
        {
            ulong[] w = { s.t0, s.t1, s.t2, s.t3, s.t4, s.t5, s.t6, s.t7, s.t8, s.t9, s.t10, s.t11, s.t12, s.t13, s.t14, s.t15, s.t16, s.t17, s.t18, s.t19 };
            var b = new byte[w.Length * 8];
            int n = 0;
            for (int i = 0; i < w.Length; i++)
                for (int k = 0; k < 8; k++) { byte c = (byte)(w[i] >> (8 * k)); if (c == 0) return System.Text.Encoding.UTF8.GetString(b, 0, n); b[n++] = c; }
            return System.Text.Encoding.UTF8.GetString(b, 0, n);
        }
    }
}
