// In-game trigger of the ray tracing frame capture, for bug reports. The user presses "RT: 5. Debug > Capture key" (no key is
// bound by default) while a fault is visible, or a test tool sets "Test: capture now" to true (it resets itself to false); the
// native debug exports then record "Capture frames" consecutive frames of every input and output of the pipeline into
// <game>/BepInEx/SPT-Redstone-captures/<UTC stamp>-<map>/. This file adds what the native side cannot know to capture.json (build
// hashes, map id, every RT and FSR setting, output size, trigger, the user's note) as one JSON object handed to the arm call,
// shows "Capturing N frames..." then "Capture saved: <folder> (<size> MB)" or the error (Redstone.Notices), and logs the folder.
// Nothing happens unless triggered: one config read + one key test per frame; the native status is polled only while a capture
// runs. Never throws into RtModule (a failure here only stops captures). Called from RtConfig.Bind (Bind) and RtModule.Update
// (Tick).
// 1.5: "Capture preset" (Full / Compact = 2 frames); capture.json gets "look" (the picture state at arm time, LookState);
// the first poll after the last recorded frame writes final.png + state.json next to it (LookDebug.CaptureRecording); Tick
// first runs the look debug tools (LookDebug.Tick: test pins, blind A/B, diagnostic lines).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace ToastRT
{
    internal static class RtCapture
    {
        internal const string KeyNow = "Test: capture now", KeyNote = "Capture note", KeyFrames = "Capture frames", KeyHotkey = "Capture key", KeyPreset = "Capture preset";
        internal const int DefaultFrames = 64, MaxFrames = 128;   // the native side lowers the count to fit memory / disk, never below 24
        internal const float TimeoutS = 600f;   // arm -> saved: allocation + the frames + writing several GB to disk; after this the capture counts as failed

        internal static ConfigEntry<bool> Now;
        internal static ConfigEntry<string> Note;
        internal static ConfigEntry<int> Frames;
        internal static ConfigEntry<KeyboardShortcut> Key;
        internal static ConfigEntry<CapturePreset> Preset;

        /// <summary>The last finished capture: folder (absolute) or "" ; last error or "" (offline test / overlay).</summary>
        internal static string LastFolder = "", LastError = "";
        internal static bool Busy => _armed;

        private static bool _armed, _dead;
        private static string _folder = "";
        private static int _count, _frames;
        private static float _armedAt;
        private static string _pluginSha, _rtSha;
        private static int _requested;
        private static bool _extras;   // final.png + state.json requested for the running capture
        // per-frame Unity camera data for host_frames.json (cameraToWorldMatrix / worldToCameraMatrix / transform.position as
        // Unity reports them, independent of the view matrix that is submitted); filled from the arm on, so the first recorded
        // frame has its previous frame too
        private struct HostFrame { public int Frame, Slot; public float T, Dt; public Matrix4x4 C2W, W2C, Proj; public Vector3 Pos; }
        private static readonly List<HostFrame> _host = new List<HostFrame>(256);

        private static ConfigDescription D(string text, int order, AcceptableValueBase range = null) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = order, IsAdvanced = true });

        /// <summary>Called by RtConfig.Bind. Idempotent. Advanced rows (F12Menu); no key is bound by default (test tools set it
        /// explicitly; a key saved in an existing cfg is kept). A capture records the next 'Capture frames' frames of every
        /// ray-tracing input and output (about 50-150 MB per frame; fewer frames when memory or disk is short, at least 24).</summary>
        internal static void Bind(ConfigFile c)
        {
            Key = c.Bind(RtConfig.S5, KeyHotkey, KeyboardShortcut.Empty, D(
                "For bug reports: set a key here, then press it while you see a ray-tracing fault (flicker, wrong light). The next frames " +
                "are saved to BepInEx/SPT-Redstone-captures/ (large: 50-150 MB a frame). A notice says when it is saved. Not set by default.", 899));
            Note = c.Bind(RtConfig.S5, KeyNote, "", D(
                "For bug reports: a short note saved with the next capture (what you see, where).", 898));
            Frames = c.Bind(RtConfig.S5, KeyFrames, DefaultFrames, D(
                "For bug reports: how many frames one capture saves.", 897, new AcceptableValueRange<int>(1, MaxFrames)));
            Now = c.Bind(RtConfig.S5, KeyNow, false, D(
                "For bug reports: on = start one capture now (like the capture key); it switches itself off again.", 896));
            Preset = c.Bind(RtConfig.S5, KeyPreset, CapturePreset.Full, D(
                "For bug reports and picture tests: Full = 'Capture frames' frames; Compact = 2 frames (about 0.5 GB) for measuring the " +
                "picture. Every capture also saves the finished picture and the time, weather and camera state.", 895));
            LookDebug.Bind(c);   // test pins, blind comparison, look diagnostics ("RT: Test")
        }

        // ------------------------------------------------------------------ per frame (RtModule.Update)
        internal static void Tick()
        {
            LookDebug.Tick();   // test pins, blind A/B, diagnostic lines (own error guard; nothing unless set)
            if (_dead || Now == null) return;
            try { TickInner(); }
            catch (Exception e)
            {
                _dead = true; _armed = false;
                RtModule.Log("[capture] captures stopped after an error (RT itself is not affected): " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void TickInner()
        {
            if (_armed) { Poll(); return; }
            string trigger = null;
            if (Now.Value) { Now.Value = false; trigger = "test"; }
            else if (RtHotkey.Pressed(Key)) trigger = "hotkey";
            if (trigger != null) Arm(trigger);
        }

        private static void Arm(string trigger)
        {
            _count++;
            string why = WhyNot();
            if (why != null) { Failed("not started: " + why); return; }
            int frames = Mathf.Clamp(LookDebug.CaptureFrames(Frames.Value), 1, MaxFrames);   // Compact preset = 2
            string map = string.IsNullOrEmpty(RtScene.Map) ? "menu" : RtScene.Map;
            string root = Path.Combine(BepInEx.Paths.BepInExRootPath, "SPT-Redstone-captures");   // <game>/BepInEx/SPT-Redstone-captures
            string folder = Path.Combine(root, FolderName(DateTime.UtcNow, map));
            Directory.CreateDirectory(folder);
            string host = HostJson(trigger, Note.Value, map, frames);
            int rc = CapNative.Arm(folder, frames, host, out string err);
            if (rc <= 0) { Failed("the native part refused: " + err); TryRemoveEmpty(folder); return; }
            if (rc < frames) RtModule.Log("[capture] #" + _count + " native lowered the frame count to " + rc + " of " + frames + " (memory / disk)");
            _requested = frames;
            frames = rc;
            _host.Clear();
            _extras = false;
            _armed = true; _folder = folder; _frames = frames; _armedAt = Time.realtimeSinceStartup;
            RtModule.Log("[capture] #" + _count + " armed (" + trigger + "): " + frames + " frames of " + map + " at " + RtFrame.W + "x" + RtFrame.H + " into " + folder +
                         (string.IsNullOrEmpty(Note.Value) ? "" : "; note: " + Note.Value));
            Redstone.Notices.Once("rt.capture." + _count + ".start", "SPT-Redstone: capturing " + frames + " frames..." + (frames < _requested ? " (" + _requested + " asked; memory / disk)" : ""));
        }

        private static void Poll()
        {
            int st = CapNative.Status();
            RtCaptureStatus c = CapNative.St;
            if (!_extras && (st == CapNative.Writing || st == CapNative.Done))
            {
                _extras = true;   // the finished picture + state.json at the first poll after the LAST recorded frame (final.png
                                  // counts as the last captured frame); unity_frame in state.json says which frame it is
                LookDebug.CaptureRecording(_folder, (int)c.framesRecorded, st);
            }
            if (st == CapNative.Done)
            {
                _armed = false;
                LastFolder = _folder; LastError = "";
                string hf = WriteHostFrames(_folder);
                double mb = FolderBytes(_folder) / 1048576.0;
                string rel = "BepInEx/SPT-Redstone-captures/" + Path.GetFileName(_folder);
                string mbs = mb.ToString("F0", CultureInfo.InvariantCulture);
                RtModule.Log("[capture] #" + _count + " Capture saved: " + _folder + " (" + mbs + " MB, " + c.framesComplete + " of " + c.framesChosen + " frames complete, " +
                             c.width + "x" + c.height + ", capture hooks " + c.cpuMsMean.ToString("F2", CultureInfo.InvariantCulture) + " ms CPU mean / " +
                             c.cpuMsMax.ToString("F2", CultureInfo.InvariantCulture) + " max, copies " + c.gpuMsMean.ToString("F2", CultureInfo.InvariantCulture) + " ms GPU)" + hf);
                Redstone.Notices.Once("rt.capture." + _count + ".done", "SPT-Redstone: capture saved: " + rel + " (" + mbs + " MB)");
                return;
            }
            if (st == CapNative.FailedState || st == CapNative.Cancelled || st < 0)
            {
                _armed = false;
                string t = CapNative.Text(1);
                Failed((st == CapNative.Cancelled ? "cancelled" : CapNative.ErrName(c.error != 0 ? c.error : st)) + (t.Length > 0 ? ": " + t : "") +
                       " (" + c.framesRecorded + " of " + c.framesChosen + " frames recorded)");
                return;
            }
            if (st == CapNative.Idle && Time.realtimeSinceStartup - _armedAt > 2f)
            {
                _armed = false; Failed("the native capture went idle without a result"); return;
            }
            if (Time.realtimeSinceStartup - _armedAt > TimeoutS)
            {
                _armed = false;
                CapNative.Cancel();
                Failed("no result after " + TimeoutS.ToString("F0", CultureInfo.InvariantCulture) + " s (state " + st + ", " + c.framesRecorded + " of " + c.framesChosen +
                       " frames recorded, " + c.mbWritten.ToString("F0", CultureInfo.InvariantCulture) + " of " + c.mbTotal.ToString("F0", CultureInfo.InvariantCulture) + " MB written)");
            }
        }

        private static void TryRemoveEmpty(string dir)
        {
            try { if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0) Directory.Delete(dir); } catch (Exception) { }
        }

        /// <summary>Called by RtCamera right after a successful RtSubmitFrame: frame number and times for capture.json, only while
        /// a capture runs (one bool test otherwise).</summary>
        internal static void FrameInfo(int slot, Camera cam)
        {
            if (!_armed) return;
            CapNative.FrameInfo(slot);
            try
            {
                if (cam == null || _host.Count >= 4 * MaxFrames + 64) return;
                _host.Add(new HostFrame { Frame = Time.frameCount, Slot = slot, T = Time.realtimeSinceStartup, Dt = Time.unscaledDeltaTime,
                                          C2W = cam.cameraToWorldMatrix, W2C = cam.worldToCameraMatrix, Proj = cam.projectionMatrix, Pos = cam.transform.position });
            }
            catch (Exception) { }
        }

        /// <summary>host_frames.json next to capture.json: per Unity frame (joined by unity_frame with capture.json frames[]) the
        /// camera as Unity reports it, and the previous frame's. Returns a log suffix. Never throws.</summary>
        private static string WriteHostFrames(string folder)
        {
            try
            {
                string js = HostFramesJson();
                File.WriteAllText(Path.Combine(folder, "host_frames.json"), js, new UTF8Encoding(false));
                return "; host_frames.json " + _host.Count + " frames";
            }
            catch (Exception e) { return "; host_frames.json not written: " + e.Message; }
        }

        internal static string HostFramesJson()
        {
            var sb = new StringBuilder(4096 + _host.Count * 1200);
            sb.Append("{\"format\":\"redstone-host-frames/1\",\"matrix_order\":\"row-major (m00 m01 m02 m03 m10 ...)\",")
              .Append("\"meaning\":\"Unity's Camera.cameraToWorldMatrix / worldToCameraMatrix / projectionMatrix / transform.position read in RtCamera.OnPreRender right after RtSubmitFrame; prev_* = the entry of the previous Unity frame (null when that frame was not submitted)\",\"frames\":[");
            for (int i = 0; i < _host.Count; i++)
            {
                HostFrame h = _host[i];
                bool prev = i > 0 && _host[i - 1].Frame == h.Frame - 1;
                if (i > 0) sb.Append(',');
                sb.Append("{\"unity_frame\":").Append(h.Frame).Append(",\"slot\":").Append(h.Slot)
                  .Append(",\"time_s\":").Append(F(h.T)).Append(",\"dt_s\":").Append(F(h.Dt))
                  .Append(",\"camera\":{\"unity_cameraToWorld\":"); M(sb, h.C2W);
                sb.Append(",\"unity_worldToCamera\":"); M(sb, h.W2C);
                sb.Append(",\"unity_projection\":"); M(sb, h.Proj);
                sb.Append(",\"unity_position\":"); V(sb, h.Pos);
                sb.Append(",\"unity_prev_cameraToWorld\":"); if (prev) M(sb, _host[i - 1].C2W); else sb.Append("null");
                sb.Append(",\"unity_prev_worldToCamera\":"); if (prev) M(sb, _host[i - 1].W2C); else sb.Append("null");
                sb.Append(",\"unity_prev_position\":"); if (prev) V(sb, _host[i - 1].Pos); else sb.Append("null");
                sb.Append("}}");
            }
            return sb.Append("]}").ToString();
        }

        private static string F(float v) => float.IsNaN(v) || float.IsInfinity(v) ? "null" : v.ToString("R", CultureInfo.InvariantCulture);
        private static void M(StringBuilder sb, Matrix4x4 m)
        {
            sb.Append('[');
            for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) { if (r + c > 0) sb.Append(','); sb.Append(F(m[r, c])); }
            sb.Append(']');
        }
        private static void V(StringBuilder sb, Vector3 v) => sb.Append('[').Append(F(v.x)).Append(',').Append(F(v.y)).Append(',').Append(F(v.z)).Append(']');

        private static void Failed(string why)
        {
            LastError = why;
            RtModule.Log("[capture] #" + _count + " Capture failed: " + why + (_folder.Length > 0 && !_armed ? " (folder " + _folder + ")" : ""));
            Redstone.Notices.Once("rt.capture." + _count + ".fail", "SPT-Redstone: capture failed: " + why);
        }

        /// <summary>null = a capture can start now; else why not (RT must be drawing a raid frame).</summary>
        private static string WhyNot()
        {
            if (!RtModule.Up || !RtHost.Loaded) return "ray tracing is not running (" + (string.IsNullOrEmpty(RtHost.StatusText) ? "status " + RtHost.Status : RtHost.StatusText) + ")";
            if (!CapNative.Available()) return "this ToastRT.dll has no capture exports (" + CapNative.Missing + ")";
            if (!RtFrame.Drawing) return "ray tracing is not drawing (" + RtFrame.WhyNot + ")";
            return null;
        }

        // ------------------------------------------------------------------ pure functions (tested offline: test/ModuleTest.cs)

        /// <summary>"20261130-051502-bigmap": UTC stamp + map id (file-name safe).</summary>
        internal static string FolderName(DateTime utc, string map)
        {
            var sb = new StringBuilder(utc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)).Append('-');
            foreach (char ch in string.IsNullOrEmpty(map) ? "menu" : map)
                sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_');
            return sb.ToString();
        }

        /// <summary>The host's capture.json fields as one JSON object; the native side merges them into the file.</summary>
        internal static string HostJson(string trigger, string note, string map, int frames)
        {
            var sb = new StringBuilder(8192);
            sb.Append("{\"trigger\":").Append(Js(trigger)).Append(",\"note\":").Append(Js(note ?? ""))
              .Append(",\"map\":").Append(Js(map)).Append(",\"frames_requested\":").Append(frames);
            sb.Append(",\"build\":{\"plugin_sha256\":").Append(Js(PluginSha())).Append(",\"toastrt_sha256\":").Append(Js(RtSha()))
              .Append(",\"plugin_version\":").Append(Js(Redstone.Plugin.Version)).Append('}');
            sb.Append(",\"gpu\":").Append(Js(SafeGpu()));
            sb.Append(",\"output_size\":[").Append(SafeScreen(true)).Append(',').Append(SafeScreen(false)).Append(']');
            sb.Append(",\"host_render_size\":[").Append(RtFrame.W).Append(',').Append(RtFrame.H).Append(']');
            sb.Append(",\"host\":{\"unity_frame_at_arm\":").Append(SafeFrame()).Append(",\"preset\":").Append(Js(RtPresets.Current.ToString()))
              .Append(",\"hbao_on\":").Append(RtNotices.HbaoOn ? "true" : "false").Append(",\"gamma_frame\":").Append(RtConfig.GammaFrame ? "true" : "false").Append('}');
            sb.Append(",\"settings\":");
            AppendSettings(sb, Redstone.Plugin.SharedConfig);
            sb.Append(",\"look\":").Append(LookDebug.ArmJson());   // preset + the picture state at arm time
            return sb.Append('}').ToString();
        }

        /// <summary>{"RT: 1. Ray tracing/Enable": "true", ...}: every RT and FSR key with its value as in the cfg file.</summary>
        internal static void AppendSettings(StringBuilder sb, ConfigFile cfg)
        {
            sb.Append('{');
            if (cfg != null)
            {
                var keys = new List<ConfigDefinition>(cfg.Keys);
                keys.Sort((a, b) => { int s = string.CompareOrdinal(a.Section, b.Section); return s != 0 ? s : string.CompareOrdinal(a.Key, b.Key); });
                bool first = true;
                foreach (ConfigDefinition d in keys)
                {
                    if (!d.Section.StartsWith(Redstone.Sections.Rt, StringComparison.Ordinal) && !d.Section.StartsWith(Redstone.Sections.Fsr, StringComparison.Ordinal)) continue;
                    ConfigEntryBase e = cfg[d];
                    if (e == null) continue;
                    string v; try { v = e.GetSerializedValue(); } catch (Exception) { v = "?"; }
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(Js(d.Section + "/" + d.Key)).Append(':').Append(Js(v));
                }
            }
            sb.Append('}');
        }

        internal static string Js(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 2).Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        internal static string Sha256(string path)
        {
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var h = SHA256.Create())
                {
                    byte[] b = h.ComputeHash(f);
                    var sb = new StringBuilder(64);
                    foreach (byte x in b) sb.Append(x.ToString("x2", CultureInfo.InvariantCulture));
                    return sb.ToString();
                }
            }
            catch (Exception e) { return "unreadable: " + e.GetType().Name; }
        }

        private static string PluginSha() => _pluginSha ?? (_pluginSha = Sha256(typeof(RtCapture).Assembly.Location));
        private static string RtSha() => _rtSha ?? (_rtSha = Sha256(Path.Combine(RtModule.RtDir ?? "", "ToastRT.dll")));
        private static int SafeScreen(bool w) { try { return w ? Screen.width : Screen.height; } catch (Exception) { return 0; } }
        private static string SafeGpu() { try { return SystemInfo.graphicsDeviceName + " (" + SystemInfo.graphicsDeviceVersion + ")"; } catch (Exception) { return ""; } }
        private static int SafeFrame() { try { return Time.frameCount; } catch (Exception) { return -1; } }

        internal static long FolderBytes(string dir)
        {
            long n = 0;
            try { foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) n += new FileInfo(f).Length; }
            catch (Exception) { }
            return n;
        }

        // ------------------------------------------------------------------ native debug exports (ToastRT.h)
        // Bound lazily: a ToastRT.dll without them only makes Available() false (EntryPointNotFoundException caught once).
        internal static class CapNative
        {
            internal const int Idle = 0, Allocating = 1, Armed = 2, Recording = 3, Writing = 4, Done = 5, FailedState = 6, Cancelled = 7;
            internal const uint SetAll = 0xF, NoGiParts = 0x100;
            internal static string Missing = "";
            internal static RtCaptureStatus St;
            private static int _avail = -1;
            private static readonly byte[] _text = new byte[2048];

            [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
            private static extern int RtDebugCaptureArm(string dir, int frames, int cropX, int cropY, int cropW, int cropH, uint flags, byte[] metaJsonUtf8);
            [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl)] private static extern int RtDebugCaptureStatus(ref RtCaptureStatus s);
            [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl)] private static extern int RtDebugCaptureCancel();
            [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl)] private static extern int RtDebugCaptureFrameInfo(int slot, uint unityFrame, float timeS, float dtS);
            [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl)] private static extern int RtDebugGetText(int what, byte[] buf, int cap);
            [DllImport("ToastRT", CallingConvention = CallingConvention.Cdecl)] private static extern int RtDebugCaptureGameTexture(int which, IntPtr tex11);

            internal static bool Available()
            {
                if (_avail >= 0) return _avail == 1;
                try { Status(); RtDebugGetText(1, _text, _text.Length); _avail = 1; }
                catch (EntryPointNotFoundException e) { _avail = 0; Missing = e.Message; }
                catch (DllNotFoundException e) { _avail = 0; Missing = e.Message; }
                return _avail == 1;
            }

            /// <summary>The chosen frame count (&gt; 0) or an RT_CAPERR_* (&lt; 0, err = RtDebugGetText(1)).</summary>
            internal static int Arm(string dir, int frames, string metaJson, out string err)
            {
                byte[] js = Encoding.UTF8.GetBytes(metaJson + "\0");
                // the game's own camera motion vectors are captured as in.motion ("motion.source": "game")
                try
                {
                    Texture mv = Shader.GetGlobalTexture("_CameraMotionVectorsTexture");
                    RtDebugCaptureGameTexture(0, mv != null ? mv.GetNativeTexturePtr() : IntPtr.Zero);
                }
                catch (Exception) { }
                RtPost.RegisterGameTextures();   // game textures 1..3 = Prism input / output / adaptation (post.*)
                int rc = RtDebugCaptureArm(dir, frames, 0, 0, 0, 0, SetAll, js);
                err = rc <= 0 ? ErrName(rc) + ": " + Text(1) : "";
                return rc;
            }

            /// <summary>RtDebugCaptureStatus into St; returns the state.</summary>
            internal static int Status()
            {
                St.structSize = 64;
                return RtDebugCaptureStatus(ref St);
            }

            internal static void Cancel() { try { RtDebugCaptureCancel(); } catch (Exception) { } }

            /// <summary>Next to RtSubmitFrame (RtCamera), only while a capture runs: the game's frame number and times.</summary>
            internal static void FrameInfo(int slot)
            {
                try { RtDebugCaptureFrameInfo(slot, (uint)Time.frameCount, Time.realtimeSinceStartup, Time.unscaledDeltaTime); } catch (Exception) { }
            }

            internal static string Text(int what)
            {
                int n;
                try { n = RtDebugGetText(what, _text, _text.Length); } catch (Exception) { return ""; }
                if (n <= 0) return "";
                if (n > _text.Length) n = _text.Length;
                int z = Array.IndexOf(_text, (byte)0, 0, n);
                return Encoding.UTF8.GetString(_text, 0, z < 0 ? n : z);
            }

            internal static string ErrName(int rc)
            {
                switch (rc)
                {
                    case -1: return "busy"; case -2: return "no frame yet"; case -3: return "not enough memory"; case -4: return "bad parameters";
                    case -5: return "disk write error"; case -6: return "aborted"; case -7: return "not initialised"; case -8: return "format";
                    case -9: return "cropped"; case -10: return "device error"; case -11: return "not enough disk space";
                    default: return "error " + rc;
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RtCaptureStatus                      // 64 bytes (ToastRT.h)
    {
        public uint structSize; public int state, error;
        public uint framesRequested, framesChosen, framesRecorded, framesComplete, width, height;
        public float mbPerFrame, mbTotal, mbWritten, cpuMsMax, cpuMsMean, gpuMsMean; public uint reserved;
    }
}
