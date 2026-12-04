// GPU timeline recorder for performance reports. The user presses "RT: 5. Debug > Timeline key" in a raid (no key is bound by
// default); ToastRT.dll then records "Timeline frames" (default 300) consecutive frames of GPU timestamps: Unity's D3D11 work
// at the hooks below, the native D3D12 command lists and stages, the fence waits on both sides, and the clocks needed to put
// both on one time axis. Files: <game>/BepInEx/SPT-Redstone-timelines/<UTC stamp>-<map>/timeline.json (native) + timeline-host.json
// (written here: Unity frame times, frame generation present stamps when RedstoneFG runs). Notices: "recording GPU
// timeline..." then "GPU timeline saved: ..." or the error.
// Cost: nothing unless triggered (one config read + one key test per frame). While recording: one plugin event per hook per
// frame (about 12 D3D11 timestamp queries plus the native ones); command buffers are added at the start and removed at the end
// of the recording. Never throws into RtModule (a failure here only stops recordings). Called from RtConfig.Bind (Bind),
// RtModule.Update (Tick) and FsrFrame.Upscale (MarkFsr, around FSR's own render event).
// 1.5: also drives RtPost (post-chain timing marks 20..35 + capture textures): Bind / Tick call it, On is true while
// either the recording's marks or RtPost's are installed, and the meta names the post marks.
using System;
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtTimeline
    {
        internal const string KeyHotkey = "Timeline key", KeyFrames = "Timeline frames", KeyNow = "Test: timeline now";
        internal const int DefaultFrames = 300, MaxFrames = 2000;
        internal const float TimeoutS = 120f;          // arm -> saved (300 frames at 30 fps = 10 s, plus a few frames of drain and writing)
        internal const int EventTlMark = 0x7409;      // RT_EVENT_TL_MARK

        // Host mark ids (meta "marks"; 1 = FRAME_END is fixed by the contract, 200+ are the native E1/E2/E3 points)
        internal const int MFrameEnd = 1, MBeforeGBuffer = 2, MAfterGBuffer = 3, MSunBeforeShadow = 4, MSunAfterShadow = 5,
                           MBeforeForwardOpaque = 6, MBeforeForwardAlpha = 7, MAfterForwardAlpha = 8, MBeforeImageEffects = 9,
                           MFsrBefore = 10, MFsrAfter = 11, MAfterImageEffects = 12, MAfterEverything = 13;
        internal static readonly string[] MarkNames =
        {
            null, "frame_end", "before_gbuffer", "after_gbuffer", "sun_before_shadowmap", "sun_after_shadowmap", "before_forward_opaque",
            "before_forward_alpha", "after_forward_alpha", "before_image_effects", "fsr_before", "fsr_after", "after_image_effects", "after_everything"
        };
        private static readonly CameraEvent[] CamEvents =
        {
            CameraEvent.BeforeGBuffer, CameraEvent.AfterGBuffer, CameraEvent.BeforeForwardOpaque, CameraEvent.BeforeForwardAlpha,
            CameraEvent.AfterForwardAlpha, CameraEvent.BeforeImageEffects, CameraEvent.AfterImageEffects, CameraEvent.AfterEverything
        };
        private static readonly int[] CamMarks = { MBeforeGBuffer, MAfterGBuffer, MBeforeForwardOpaque, MBeforeForwardAlpha, MAfterForwardAlpha,
                                                   MBeforeImageEffects, MAfterImageEffects, MAfterEverything };

        internal static ConfigEntry<KeyboardShortcut> Key;
        internal static ConfigEntry<int> Frames;
        internal static ConfigEntry<bool> Now;

        /// <summary>True while marks are installed: a recording's, or RtPost's post-chain timing (read by FsrFrame per FSR frame).</summary>
        internal static bool On => _on || RtPost.MarksOn;
        /// <summary>A recording's marks are installed (RtPost adds its post-chain marks meanwhile, for the file).</summary>
        internal static bool Recording => _on;
        private static bool _on;
        internal static string LastFolder = "", LastError = "";

        private static bool _armed, _dead;
        /// <summary>A recording is armed. FgModule turns RedstoneFG's present callback on meanwhile (its present stamps come
        /// only from that callback).</summary>
        internal static bool Armed => _armed;
        private static int _count, _frames;
        private static float _armedAt;
        private static string _folder = "";
        private static Camera _cam;
        private static Light _sun;
        private static CommandBuffer[] _camCb;
        private static CommandBuffer _sunBefore, _sunAfter, _fsrBefore, _fsrAfter, _endCb;
        private static GameObject _runnerGo;
        private static long[] _unityQpc; private static int[] _unityFrame; private static int _unityN;
        private static readonly RfgStamp[] _stampBuf = new RfgStamp[512];
        private static readonly StringBuilder _fg = new StringBuilder();
        private static int _fgN;

        private static ConfigDescription D(string text, int order, AcceptableValueBase range = null) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = order, IsAdvanced = true });

        /// <summary>Called by RtConfig.Bind, next to RtCapture.Bind. Idempotent.</summary>
        internal static void Bind(ConfigFile c)
        {
            // GPU timestamps of the game's own work, ray tracing and how long each waits for the other; costs nothing when not
            // recording. No key is bound by default; a key saved in an existing cfg is kept.
            Key = c.Bind(RtConfig.S5, KeyHotkey, KeyboardShortcut.Empty, D(
                "For performance reports: set a key here, then press it in a raid; a timing recording of the next frames is saved to " +
                "BepInEx/SPT-Redstone-timelines/. A notice says when it is saved. Not set by default.", 895));
            Frames = c.Bind(RtConfig.S5, KeyFrames, DefaultFrames, D(
                "For performance reports: how many frames one recording covers.", 894, new AcceptableValueRange<int>(30, MaxFrames)));
            Now = c.Bind(RtConfig.S5, KeyNow, false, D(
                "For performance reports: on = start one recording now (like the timeline key); it switches itself off again.", 893));
            RtPost.Bind(c);   // "Post-chain timing", "Capture: character mask"
        }

        // ------------------------------------------------------------------ per frame (RtModule.Update)
        internal static void Tick()
        {
            if (_dead || Now == null) { RtPost.Tick(); return; }
            try { TickInner(); }
            catch (Exception e)
            {
                _dead = true; _armed = false;
                try { Uninstall(); } catch (Exception) { }
                RtModule.Log("[timeline] recordings stopped after an error (RT itself is not affected): " + e.GetType().Name + ": " + e.Message);
            }
            RtPost.Tick();   // after the arm, so a new recording gets the post marks from its first frame
        }

        private static void TickInner()
        {
            if (_armed) { Poll(); return; }
            string trigger = null;
            if (Now.Value) { Now.Value = false; trigger = "test"; }
            else if (RtHotkey.Pressed(Key)) trigger = "hotkey";
            if (trigger != null) Arm(trigger);
        }

        /// <summary>null = a recording can start now; else why not.</summary>
        private static string WhyNot()
        {
            if (!RtModule.Up || !RtHost.Loaded || RtHost.EventFunc == IntPtr.Zero) return "ray tracing is not running (" + (string.IsNullOrEmpty(RtHost.StatusText) ? "status " + RtHost.Status : RtHost.StatusText) + ")";
            if (!TlNative.Available()) return "this ToastRT.dll has no timeline exports (" + TlNative.Missing + ")";
            if (!RtFrame.Drawing) return "ray tracing is not drawing (" + RtFrame.WhyNot + ")";
            if (RtCapture.Busy) return "a frame capture is running";
            if (RtFrame.FpsCam == null) return "no game camera";
            return null;
        }

        private static void Arm(string trigger)
        {
            _count++;
            string why = WhyNot();
            if (why != null) { Failed("not started: " + why); return; }
            int frames = Mathf.Clamp(Frames.Value, 30, MaxFrames);
            string map = string.IsNullOrEmpty(RtScene.Map) ? "menu" : RtScene.Map;
            string root = Path.Combine(BepInEx.Paths.BepInExRootPath, "SPT-Redstone-timelines");
            string folder = Path.Combine(root, RtCapture.FolderName(DateTime.UtcNow, map));
            Directory.CreateDirectory(folder);
            int rc = TlNative.Arm(Path.Combine(folder, "timeline.json"), frames, MetaJson(trigger, map, frames));
            if (rc <= 0) { Failed("the native part refused: " + RtCapture.CapNative.ErrName(rc)); TryRemoveEmpty(folder); return; }
            _frames = rc; _folder = folder; _armedAt = Time.realtimeSinceStartup; _armed = true;
            _unityQpc = new long[rc + 600]; _unityFrame = new int[rc + 600]; _unityN = 0;
            _fg.Length = 0; _fgN = 0;
            FgDrain(false);                                  // old present stamps out: only this recording's go into the file
            Install();
            RtModule.Log("[timeline] #" + _count + " armed (" + trigger + "): " + rc + " frames of " + map + " at " + RtFrame.W + "x" + RtFrame.H + " into " + folder);
            Redstone.Notices.Once("rt.timeline." + _count + ".start", "SPT-Redstone: recording GPU timeline (" + rc + " frames)...");
        }

        private static void Poll()
        {
            if (_unityQpc != null && _unityN < _unityQpc.Length) { _unityQpc[_unityN] = Stopwatch.GetTimestamp(); _unityFrame[_unityN] = Time.frameCount; _unityN++; }
            FgDrain(true);
            int st = TlNative.Status(out RtTimelineStatus s);
            if (st >= TlNative.Writing || st < 0) Uninstall();        // recorded: the marks come off at once
            if (st == TlNative.Done)
            {
                _armed = false;
                LastFolder = _folder; LastError = "";
                string hf = WriteHost(_folder);
                string rel = "BepInEx/SPT-Redstone-timelines/" + Path.GetFileName(_folder);
                RtModule.Log("[timeline] #" + _count + " GPU timeline saved: " + _folder + " (" + s.framesRecorded + " frames, " + s.events + " events, " + s.eventsLost + " lost" + hf + ")");
                Redstone.Notices.Once("rt.timeline." + _count + ".done", "SPT-Redstone: GPU timeline saved: " + rel);
                return;
            }
            if (st == TlNative.FailedState || st == TlNative.Cancelled || st < 0)
            {
                _armed = false;
                Failed((st == TlNative.Cancelled ? "cancelled" : RtCapture.CapNative.ErrName(s.error != 0 ? s.error : st)) + " (" + s.framesRecorded + " of " + _frames + " frames recorded)");
                return;
            }
            if (st == TlNative.Idle && Time.realtimeSinceStartup - _armedAt > 2f) { _armed = false; Uninstall(); Failed("the native recorder went idle without a result"); return; }
            if (Time.realtimeSinceStartup - _armedAt > TimeoutS || (st <= TlNative.Draining && (!RtModule.Up || _cam == null)))
            {
                _armed = false;
                TlNative.Cancel();
                Uninstall();
                Failed(!RtModule.Up || _cam == null ? "ray tracing or the camera went away (" + s.framesRecorded + " of " + _frames + " frames recorded)"
                                                    : "no result after " + TimeoutS.ToString("F0", CultureInfo.InvariantCulture) + " s (state " + st + ", " + s.framesRecorded + " of " + _frames + " frames recorded)");
            }
        }

        // ------------------------------------------------------------------ marks (only while recording)
        private static CommandBuffer MarkCb(int id)
        {
            var b = new CommandBuffer { name = "SPT-Redstone timeline " + MarkNames[id] };
            b.IssuePluginEventAndData(RtHost.EventFunc, EventTlMark, (IntPtr)id);
            return b;
        }

        private static void Install()
        {
            Uninstall();
            _cam = RtFrame.FpsCam;
            _camCb = new CommandBuffer[CamEvents.Length];
            for (int i = 0; i < CamEvents.Length; i++) { _camCb[i] = MarkCb(CamMarks[i]); _cam.AddCommandBuffer(CamEvents[i], _camCb[i]); }
            _sun = RtFrame.Sun;
            if (_sun != null)
            {
                // a light's buffers run for every camera that renders its shadows (the scope camera too), so marks can repeat (the analyser keeps their order)
                _sunBefore = MarkCb(MSunBeforeShadow); _sunAfter = MarkCb(MSunAfterShadow);
                _sun.AddCommandBuffer(LightEvent.BeforeShadowMap, _sunBefore);
                _sun.AddCommandBuffer(LightEvent.AfterShadowMap, _sunAfter);
            }
            _fsrBefore = MarkCb(MFsrBefore); _fsrAfter = MarkCb(MFsrAfter);
            _endCb = MarkCb(MFrameEnd);
            _runnerGo = new GameObject("SPT-Redstone timeline");
            UnityEngine.Object.DontDestroyOnLoad(_runnerGo);
            _runnerGo.hideFlags = HideFlags.HideAndDontSave;
            _runnerGo.AddComponent<EndOfFrame>();
            _on = true;
        }

        private static void Uninstall()
        {
            _on = false;
            if (_runnerGo != null) { UnityEngine.Object.Destroy(_runnerGo); _runnerGo = null; }
            if (_camCb != null)
            {
                for (int i = 0; i < _camCb.Length; i++)
                {
                    if (_camCb[i] == null) continue;
                    try { if (_cam != null) _cam.RemoveCommandBuffer(CamEvents[i], _camCb[i]); } catch (Exception) { }
                    _camCb[i].Release();
                }
                _camCb = null;
            }
            if (_sunBefore != null)
            {
                try { if (_sun != null) { _sun.RemoveCommandBuffer(LightEvent.BeforeShadowMap, _sunBefore); _sun.RemoveCommandBuffer(LightEvent.AfterShadowMap, _sunAfter); } } catch (Exception) { }
                _sunBefore.Release(); _sunAfter.Release(); _sunBefore = _sunAfter = null;
            }
            _fsrBefore?.Release(); _fsrAfter?.Release(); _endCb?.Release();
            _fsrBefore = _fsrAfter = _endCb = null;
            _cam = null; _sun = null;
        }

        /// <summary>Called by FsrFrame.Upscale around FSR's own render event: into the frame's command buffer, or at once.</summary>
        internal static void MarkFsr(CommandBuffer cb, bool before)
        {
            if (!On) return;
            try
            {
                if (cb != null) cb.IssuePluginEventAndData(RtHost.EventFunc, EventTlMark, (IntPtr)(before ? MFsrBefore : MFsrAfter));
                else { CommandBuffer b = (before ? _fsrBefore : _fsrAfter) ?? RtPost.FsrCb(before); if (b != null) Graphics.ExecuteCommandBuffer(b); }
            }
            catch (Exception) { }
        }

        /// <summary>The end-of-frame mark: after every camera and the UI, right before Present.</summary>
        private sealed class EndOfFrame : MonoBehaviour
        {
            private static readonly WaitForEndOfFrame Wait = new WaitForEndOfFrame();
            private void OnEnable() => StartCoroutine(Loop());
            private IEnumerator Loop()
            {
                while (true)
                {
                    yield return Wait;
                    if (!_on || _endCb == null) continue;
                    try { Graphics.ExecuteCommandBuffer(_endCb); } catch (Exception) { }
                }
            }
        }

        // ------------------------------------------------------------------ files
        internal static string MetaJson(string trigger, string map, int frames)
        {
            var sb = new StringBuilder(8192);
            sb.Append("{\"host\":\"SPT-Redstone\",\"version\":").Append(RtCapture.Js(Redstone.Plugin.Version))
              .Append(",\"trigger\":").Append(RtCapture.Js(trigger)).Append(",\"map\":").Append(RtCapture.Js(map))
              .Append(",\"frames_requested\":").Append(frames)
              .Append(",\"render_size\":[").Append(RtFrame.W).Append(',').Append(RtFrame.H).Append(']')
              .Append(",\"output_size\":[").Append(SafeScreen(true)).Append(',').Append(SafeScreen(false)).Append(']')
              .Append(",\"preset\":").Append(RtCapture.Js(SafePreset()))
              .Append(",\"fsr4\":").Append(Bool(Redstone.Fsr.FsrSettings.Enabled != null && Redstone.Fsr.FsrSettings.Enabled.Value))
              .Append(",\"fg_active\":").Append(Bool(Redstone.FG.FgModule.Active))
              .Append(",\"gpu\":").Append(RtCapture.Js(SafeGpu()))
              .Append(",\"marks\":{");
            for (int i = 1; i < MarkNames.Length; i++) { if (i > 1) sb.Append(','); sb.Append('"').Append(i).Append("\":").Append(RtCapture.Js(MarkNames[i])); }
            for (int i = 0; i < RtPost.MarkNames.Length; i++)   // post-chain marks 20..35 (RtPost)
                sb.Append(",\"").Append(RtPost.FirstMark + i).Append("\":").Append(RtCapture.Js(RtPost.MarkNames[i]));
            sb.Append("},\"settings\":");
            RtCapture.AppendSettings(sb, Redstone.Plugin.SharedConfig);
            return sb.Append('}').ToString();
        }

        private static string WriteHost(string folder)
        {
            try
            {
                FgDrain(true);
                var sb = new StringBuilder(4096 + _unityN * 32 + _fg.Length);
                sb.Append("{\"format\":\"redstone-rt-timeline-host/1\",\"qpc_freq\":").Append(Stopwatch.Frequency)
                  .Append(",\"unity_frames\":[");
                for (int i = 0; i < _unityN; i++) { if (i > 0) sb.Append(','); sb.Append('[').Append(_unityFrame[i]).Append(',').Append(_unityQpc[i]).Append(']'); }
                sb.Append("],\"unity_frames_meaning\":\"[Time.frameCount, QPC at RtModule.Update]\",\"fg_presents\":[").Append(_fg)
                  .Append("],\"fg_presents_meaning\":\"[QPC of the FG present callback, frameId, generated 0/1, latencyUs] (RedstoneFG RfgTestPopPresentStamps)\"}");
                File.WriteAllText(Path.Combine(folder, "timeline-host.json"), sb.ToString(), new UTF8Encoding(false));
                return ", host file " + _unityN + " Unity frames, " + _fgN + " FG presents";
            }
            catch (Exception e) { return ", timeline-host.json not written: " + e.Message; }
        }

        // RedstoneFG's present-callback stamps (QPC): drained when arming (dropped) and every frame while recording (kept).
        // The callback runs only while Armed (FgModule sets RFG_OPT_PRESENT_CALLBACK from the next frame generation frame on).
        private static int _fgAvail = -1;
        private static void FgDrain(bool keep)
        {
            if (_fgAvail == 0 || !Redstone.FG.FgModule.Active) return;
            try
            {
                for (int guard = 0; guard < 64; guard++)
                {
                    int n = RfgTestPopPresentStamps(_stampBuf, _stampBuf.Length);
                    _fgAvail = 1;
                    if (n <= 0) break;
                    if (keep)
                        for (int i = 0; i < n && _fgN < 20000; i++, _fgN++)
                        {
                            if (_fgN > 0) _fg.Append(',');
                            _fg.Append('[').Append(_stampBuf[i].qpc).Append(',').Append(_stampBuf[i].frameId).Append(',').Append(_stampBuf[i].generated).Append(',').Append(_stampBuf[i].latencyUs).Append(']');
                        }
                    if (n < _stampBuf.Length) break;
                }
            }
            catch (Exception) { _fgAvail = 0; }   // an older RedstoneFG.dll without the test export: no FG presents in the file
        }

        [StructLayout(LayoutKind.Sequential)] private struct RfgStamp { public long qpc; public ulong frameId; public int generated, latencyUs; }   // RedstoneFG.h RfgPresentStamp (24 bytes)
        [DllImport("RedstoneFG", CallingConvention = CallingConvention.Cdecl)] private static extern int RfgTestPopPresentStamps([Out] RfgStamp[] o, int cap);

        private static void Failed(string why)
        {
            LastError = why;
            RtModule.Log("[timeline] #" + _count + " GPU timeline failed: " + why);
            Redstone.Notices.Once("rt.timeline." + _count + ".fail", "SPT-Redstone: GPU timeline failed: " + why);
        }

        private static void TryRemoveEmpty(string dir)
        {
            try { if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0) Directory.Delete(dir); } catch (Exception) { }
        }
        private static string Bool(bool b) => b ? "true" : "false";
        private static int SafeScreen(bool w) { try { return w ? Screen.width : Screen.height; } catch (Exception) { return 0; } }
        private static string SafeGpu() { try { return SystemInfo.graphicsDeviceName; } catch (Exception) { return ""; } }
        private static string SafePreset() { try { return RtPresets.Current.ToString(); } catch (Exception) { return "?"; } }

        // ------------------------------------------------------------------ native (bound lazily: missing exports = not available)
        internal static class TlNative
        {
            internal const int Idle = 0, Armed = 1, Recording = 2, Draining = 3, Writing = 4, Done = 5, FailedState = 6, Cancelled = 7;
            internal static string Missing = "";
            private static int _avail = -1;

            [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
            private static extern int RtDebugTimelineArm(string path, int frames, byte[] metaJsonUtf8);
            [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl)] private static extern int RtDebugTimelineStatus(ref RtTimelineStatus s);
            [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl)] private static extern int RtDebugTimelineCancel();

            internal static bool Available()
            {
                if (_avail >= 0) return _avail == 1;
                try { Status(out _); _avail = 1; }
                catch (EntryPointNotFoundException e) { _avail = 0; Missing = e.Message; }
                catch (DllNotFoundException e) { _avail = 0; Missing = e.Message; }
                return _avail == 1;
            }
            internal static int Arm(string path, int frames, string meta) => RtDebugTimelineArm(path, frames, Encoding.UTF8.GetBytes(meta + "\0"));
            internal static int Status(out RtTimelineStatus s)
            {
                s = new RtTimelineStatus { structSize = 32 };
                return RtDebugTimelineStatus(ref s);
            }
            internal static void Cancel() { try { RtDebugTimelineCancel(); } catch (Exception) { } }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RtTimelineStatus                     // 32 bytes (ToastRT.h)
    {
        public uint structSize; public int state, error;
        public uint framesRequested, framesRecorded, events, eventsLost, reserved;
    }
}
