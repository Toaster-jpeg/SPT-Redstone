// The managed side of AMD FSR Frame Generation: options, run-time on/off, per-frame inputs (from the FSR 4 path, which already
// has render-size depth and motion, jitter and camera), HUD-less capture and status. Nothing here does anything unless
// RedstoneFG.dll was loaded by the preloader patcher at game start.
//
// Per FSR 4 frame: FsrFrame.Upscale calls FgModule.Submit(...) right after FSR's own render event, on the same command
// buffer: RedstoneFG's render event copies FSR's depth and motion copies into its shared textures and arms the next Present.
// Without an FSR frame (main menu, loading screens, FSR off) there are no inputs, so that Present goes out without generation
// and the next generated frame starts with a reset.
using System;
using System.Diagnostics;
using System.Text;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;
using UnityEngine.Rendering;

namespace Redstone.FG
{
    public class FgModule : MonoBehaviour
    {
        internal static bool Active;            // RedstoneFG loaded and its ABI matches
        private static IntPtr _eventFunc;
        private static uint _opts = 0xffffffff;
        private static int _enabled = -1;
        private static Camera _prevCamera;
        private static bool _resetNext = true;
        private static CommandBuffer _hudlessCb; private static Camera _hudlessCam;
        private static readonly CommandBuffer[] _evCmds = new CommandBuffer[8];
        private static float _nextStatus;
        private static string _statusLine = "";
        private static readonly byte[] _nativeLine = new byte[1024];
        internal static BepInEx.Logging.ManualLogSource Log;

        internal static string StatusLine => _statusLine;
        // read by the start-up summary (src/Host/Startup.cs): RedstoneFG's ABI when it did not match (0 = matched or not loaded),
        // and the last native stats (valid once StatsSeen)
        internal static int AbiMismatch;
        internal static bool StatsSeen;
        internal static int NativeStatus, HookedBeforeD3D11;
        internal static uint Proxies;
        internal static string LastError;

        private void Awake()
        {
            Log = BepInEx.Logging.Logger.CreateLogSource("SPT-Redstone FG");
            if (!FgNative.IsLoaded())
            {
                FgConfig.Status.Value = FgConfig.Enabled.Value ? "on in settings: takes effect at the next game start" : "off";
                Log.LogInfo("[FG] RedstoneFG.dll not loaded at game start (" + FgConfig.Status.Value + ")");
                enabled = false;
                return;
            }
            int abi = FgNative.RfgGetAbiVersion();
            if (abi != FgNative.AbiVersion) { AbiMismatch = abi == 0 ? -1 : abi; Log.LogError("[FG] RedstoneFG ABI " + abi + ", expected " + FgNative.AbiVersion + ": frame generation unused"); enabled = false; return; }
            _eventFunc = FgNative.RfgGetRenderEventFunc();
            // the EarlyUpdate input point belongs to Al2Module (started by the FSR plugin next to this module)
            Active = true;
            Log.LogInfo("[FG] RedstoneFG loaded at game start; frame generation follows '" + FgConfig.EnableKey + "'");
        }

        private static bool UiScreenOpen() => Cursor.visible || Cursor.lockState != CursorLockMode.Locked;

        private void Update()
        {
            if (!Active) return;
            // Anti-Lag 2 follows its own setting (Al2Config); with FG the D3D12 path is added, which tags generated frames for the driver
            uint al2 = Al2Module.Options();
            uint opts = al2 | (al2 != 0 ? FgNative.OPT_ANTILAG2 : 0) | (FgConfig.Async.Value ? FgNative.OPT_ASYNC : 0) |
                        (FgConfig.DebugTearLines.Value ? FgNative.OPT_DEBUG_TEAR_LINES : 0) |
                        (FgConfig.Hud.Value == EFgHud.HudlessCopy ? FgNative.OPT_HUD_HUDLESS : FgNative.OPT_HUD_NONE) |
                        // RedstoneFG records present timestamps only from its own present callback (Proxy.cpp PresentCallback); it is on only
                        // while a GPU timeline is recorded (RtTimeline.Armed), so the normal path keeps AMD's own present
                        (ToastRT.RtTimeline.Armed ? FgNative.OPT_PRESENT_CALLBACK : 0u);
            if (opts != _opts) { FgNative.RfgSetOptions(opts); _opts = opts; }
            int en = FgConfig.Enabled.Value ? 1 : 0;
            if (en != _enabled) { FgNative.RfgSetEnabled(en); _enabled = en; _resetNext = true; }
            DrainNativeLines(32);
            if (Time.realtimeSinceStartup >= _nextStatus) { _nextStatus = Time.realtimeSinceStartup + 1f; UpdateStatus(); }
        }

        // Forwards up to maxLines queued native lines to the BepInEx log; the native side returns each line's length, -1 = none left.
        private static void DrainNativeLines(int maxLines)
        {
            for (int left = maxLines; left > 0; left--)
            {
                int len = FgNative.RfgNextLogLine(_nativeLine, _nativeLine.Length);
                if (len < 0) return;
                Log.LogInfo("[native] " + Encoding.UTF8.GetString(_nativeLine, 0, Math.Min(len, _nativeLine.Length)));
            }
        }

        private static ulong _lastReal, _lastGen, _lastReadyN; private static double _lastReadySum; private static float _lastT, _nextLog;
        private static void UpdateStatus()
        {
            var s = new FgNative.Stats { size = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(FgNative.Stats)) };
            if (FgNative.RfgGetStats(ref s) == 0) return;
            NativeStatus = s.status; Proxies = s.proxies; HookedBeforeD3D11 = s.hookedBeforeD3D11; LastError = s.lastError; StatsSeen = true;
            float now = Time.realtimeSinceStartup, dt = Mathf.Max(0.001f, now - _lastT);
            double realFps = (s.presents - _lastReal) / dt, genFps = (s.generated - _lastGen) / dt;
            _lastReal = s.presents; _lastGen = s.generated; _lastT = now;
            string st = s.status == FgNative.STATUS_FAILED ? "failed: " + s.lastError
                      : s.status == FgNative.STATUS_FG_RUNNING ? "running"
                      : s.status == FgNative.STATUS_ACTIVE ? "ready (no generation this frame)"
                      : s.proxies == 0 ? "not active: the game's swap chain was not taken over" + (s.hookedBeforeD3D11 == 0 ? " (loaded too late)" : "") : "idle";
            double ready = s.readyCount > _lastReadyN ? (s.readySumMs - _lastReadySum) / (s.readyCount - _lastReadyN) : 0;
            _lastReadyN = s.readyCount; _lastReadySum = s.readySumMs;
            _statusLine = string.Format("FG {0}: {1:0} real + {2:0} generated fps, input->frame rendered {3:0.0} ms, Anti-Lag 2 {4}", st, realFps, genFps,
                ready, Al2Module.Options() != 0 ? "on" : "off");
            // the F12 entry only gets the state (a value change saves the cfg file); the numbers go to the log every 30 s
            string state = "FG " + st;   // Anti-Lag 2 has its own status entry
            if (FgConfig.Status.Value != state) FgConfig.Status.Value = state;
            if (now >= _nextLog) { _nextLog = now + 30f; Log.LogInfo("[FG] " + _statusLine); }
        }

        // Called by FsrFrame.Upscale (FG block) for the flatscreen eye after FSR's own render event. Returns false when FG
        // is not active (the caller then does nothing more).
        internal static bool Submit(Camera cam, IntPtr depthTex, IntPtr motionTex, int renderWidth, int renderHeight, float jitterOffsetX,
                                    float jitterOffsetY, float motionVectorScaleX, float motionVectorScaleY, float cameraNear, float cameraFar,
                                    float cameraFovAngleVertical, float frameTimeDelta,
                                    bool depthInfinite, bool fsrReset, bool optic, CommandBuffer record)
        {
            if (!Active || depthTex == IntPtr.Zero || motionTex == IntPtr.Zero) return false;
            uint flags = FgNative.F_DEPTH_INVERTED | (depthInfinite ? FgNative.F_DEPTH_INFINITE : 0);
            if (fsrReset || _resetNext || cam != _prevCamera) { flags |= FgNative.F_RESET; _resetNext = false; }
            _prevCamera = cam;
            if ((FgConfig.OffInMenus.Value && UiScreenOpen()) || (FgConfig.OffInOptics.Value && optic)) { flags |= FgNative.F_NO_FG; _resetNext = true; }
            EnsureHudlessCapture(FgConfig.Hud.Value == EFgHud.HudlessCopy ? cam : null);
            Transform t = cam.transform;
            Vector3 p = t.position, u = t.up, r = t.right, f = t.forward;
            var fp = new FgNative.FrameParams
            {
                size = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(FgNative.FrameParams)), flags = flags,
                renderWidth = (uint)renderWidth, renderHeight = (uint)renderHeight,
                jitterOffsetX = jitterOffsetX, jitterOffsetY = jitterOffsetY, motionVectorScaleX = motionVectorScaleX, motionVectorScaleY = motionVectorScaleY,
                frameTimeDelta = frameTimeDelta, cameraNear = cameraNear, cameraFar = cameraFar, cameraFovAngleVertical = cameraFovAngleVertical,
                viewSpaceToMetersFactor = 1f, depth = depthTex, motionVectors = motionTex,
                cameraPositionX = p.x, cameraPositionY = p.y, cameraPositionZ = p.z, cameraUpX = u.x, cameraUpY = u.y, cameraUpZ = u.z,
                cameraRightX = r.x, cameraRightY = r.y, cameraRightZ = r.z, cameraForwardX = f.x, cameraForwardY = f.y, cameraForwardZ = f.z,
                inputQpc = Al2Module.InputQpc,   // input point owned by Al2Module
            };
            int slot = FgNative.RfgSubmitFrame(ref fp);
            if (slot < 0) return false;   // no proxy (FG failed to start): nothing to arm
            if (record != null) record.IssuePluginEvent(_eventFunc, slot);
            else
            {
                if (_evCmds[slot] == null) { _evCmds[slot] = new CommandBuffer { name = "RedstoneFG" }; _evCmds[slot].IssuePluginEvent(_eventFunc, slot); }
                Graphics.ExecuteCommandBuffer(_evCmds[slot]);
            }
            return true;
        }

        // HUD-less copy: at the end of the FSR camera (after its image effects, before Screen Space Overlay canvases) RedstoneFG
        // copies the back buffer into its HUD-less texture.
        private static void EnsureHudlessCapture(Camera cam)
        {
            if (cam == _hudlessCam) return;
            if (_hudlessCam != null && _hudlessCb != null) { try { _hudlessCam.RemoveCommandBuffer(CameraEvent.AfterEverything, _hudlessCb); } catch { } }
            _hudlessCam = cam;
            if (cam == null) return;
            if (_hudlessCb == null) { _hudlessCb = new CommandBuffer { name = "RedstoneFG HUD-less" }; _hudlessCb.IssuePluginEvent(_eventFunc, FgNative.EVENT_HUDLESS_CAPTURE); }
            cam.AddCommandBuffer(CameraEvent.AfterEverything, _hudlessCb);
        }

        internal static void RequestReset() { _resetNext = true; }
        internal static void Disable(string why)
        {
            if (!Active) return;
            Active = false;
            try { FgNative.RfgSetEnabled(0); } catch { }
            Log?.LogError("[FG] frame generation switched off for this session: " + why);
            FgConfig.Status.Value = "off for this session: " + why;
        }
    }
}
