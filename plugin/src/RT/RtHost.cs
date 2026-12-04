// Native host: loads rt\ToastRT.dll by full path (before any P/Invoke, so DllImport("ToastRT") binds to that copy), checks
// RtGetAbiVersion, calls RtInit, issues the INIT event once (in the menu, with a small render texture as the "any ID3D11Resource
// of Unity" the native side takes its device from), drains the native log into the BepInEx log (up to 20 lines per frame),
// polls the status every frame and the stats 4 times per second for the overlay, and issues one-off render events.
// Main-thread cost per frame: two P/Invoke calls (RtNextLogLine until empty, RtGetStatus); no GC allocation unless a log line or a
// status change arrives. RtQueryStats (not blittable: two arrays) runs only 4 times per second.
// Load = LoadDll (the DLL, API version, render-event callback) + InitRt (RtInit for ray tracing). The FSR module calls LoadDll +
// InitFsrOnly itself when ray tracing is not running, and gets its native log lines ("[fsr]") routed to its own log source.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace ToastRT
{
    internal static class RtHost
    {
        internal static bool Loaded, Healthy;          // DLL loaded + RtInit ok; status < 10 (polled each frame)
        internal static int Status = RtNative.StatusNotInit;
        internal static string StatusText = "";

        /// <summary>The native render-event callback (UnityRenderingEventAndData), IntPtr.Zero until Load succeeded.</summary>
        internal static IntPtr EventFunc { get; private set; }
        /// <summary>The INIT event has been issued (it runs on the render thread a frame or two later).</summary>
        internal static bool InitIssued { get; private set; }

        private const int LogLinesPerFrame = 20;
        private const float StatsInterval = 0.25f;     // 4 times per second
        private static readonly byte[] _buf = new byte[1024];
        private static readonly byte[] _prov = new byte[128];
        private static readonly byte[] _provLast = new byte[128];
        private static int _provLastLen = -1;
        private static RtStats _stats;
        private static float _nextStats;
        private static RenderTexture _initRt;          // kept for the session: the native side took its device from it
        private static bool _saidFatal, _quitHooked, _hostFatal;   // _hostFatal: a C#-side fatal error (Fail) outlives the native status
        // One-off events: a fresh CommandBuffer each (rare: INIT, BUILD_SCENE, PREWARM, RELEASE_SCENE, SHUTDOWN), kept alive
        // for 8 more events so nothing is released while the render thread may still hold it.
        private static readonly CommandBuffer[] _eventRing = new CommandBuffer[8];
        private static int _eventPos;

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "LoadLibraryW")]
        private static extern IntPtr LoadLibraryW(string path);

        /// <summary>Called once by RtModule at start when Enable is on. rtDir = the plugin's rt folder (absolute). agilityDir:
        /// the folder of D3D12Core.dll (Agility SDK 1.616), or null/"" = the plugin's rt/D3D12/ when D3D12Core.dll is there.
        /// = LoadDll (the DLL itself) + InitRt (RtInit for ray tracing).</summary>
        internal static bool Load(string rtDir, string agilityDir)
        {
            if (Loaded) return true;
            if (!LoadDll(rtDir)) return Fail(DllErrorStatus, DllError);
            return InitRt(rtDir, agilityDir);
        }

        // ---- FSR 4 upscaling: the DLL load is split from RtInit, so the FSR module can load ToastRT.dll in a session without ray
        // tracing (RT idle, off or failed) and init it with RT_INIT_FSR_ONLY.
        /// <summary>ToastRT.dll is loaded, its API version matches and the render-event callback is known (EventFunc).</summary>
        internal static bool DllLoaded { get; private set; }
        /// <summary>This session's RtInit ran with RT_INIT_FSR_ONLY (no ray tracing; only the FSR events work).</summary>
        internal static bool FsrOnly { get; private set; }
        internal static string DllError = "";
        private static int DllErrorStatus = 10;
        private static int _lastTickFrame = -10;

        /// <summary>LoadLibraryW + RtGetAbiVersion + RtGetRenderEventFunc (no RtInit, no D3D). Idempotent. On failure DllError says why;
        /// RT's status is not touched (Load reports it for RT).</summary>
        internal static bool LoadDll(string rtDir)
        {
            if (DllLoaded) return true;
            try
            {
                string layout = RtNative.LayoutError();   // struct sizes / offsets against the C header (once; allocates)
                if (layout != null) return DllFail(22, "SPT-Redstone's native struct layout does not match ToastRT.h (API " + RtNative.AbiVersion + "): " + layout);
                rtDir = Path.GetFullPath(rtDir ?? "").TrimEnd('\\', '/');
                string dll = Path.Combine(rtDir, "ToastRT.dll");
                if (!File.Exists(dll)) return DllFail(10, "ToastRT.dll not found in " + rtDir);
                if (LoadLibraryW(dll) == IntPtr.Zero)
                    return DllFail(10, "ToastRT.dll could not be loaded (Windows error " + Marshal.GetLastWin32Error() + ")");
                int v = RtNative.RtGetAbiVersion();
                if (v != RtNative.AbiVersion)
                    return DllFail(22, "ToastRT.dll API version " + v + ", this SPT-Redstone needs " + RtNative.AbiVersion);
                EventFunc = RtNative.RtGetRenderEventFunc();
                if (EventFunc == IntPtr.Zero) return DllFail(10, "ToastRT.dll has no render-event callback");
                DllLoaded = true;
                if (!_quitHooked) { _quitHooked = true; Application.quitting += OnQuit; }
                return true;
            }
            catch (Exception e)   // DllNotFound / EntryPointNotFound / BadImageFormat
            {
                return DllFail(10, "ToastRT.dll: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static bool DllFail(int status, string why) { DllErrorStatus = status; DllError = why; return false; }

        /// <summary>RtInit for an FSR-only session (RT_INIT_FSR_ONLY | DRED, Agility when present): no denoiser loader, no INIT event;
        /// RT_EVENT_FSR_INIT creates the device. Called by the FSR module after LoadDll when ray tracing is not running. Returns
        /// RtInit's status (>= 10 = failed); the RtInit line (features) is drained and parsed.</summary>
        internal static int InitFsrOnly(string rtDir, string agilityDir)
        {
            if (!DllLoaded) return 10;
            rtDir = Path.GetFullPath(rtDir ?? "").TrimEnd('\\', '/');
            string agility = ResolveAgility(rtDir, agilityDir);
            uint flags = RtNative.InitFsrOnly | RtNative.InitDred;
            if (agility.Length > 0) flags |= RtNative.InitPreferAgility;
            if (RtConfig.Verbose != null && RtConfig.Verbose.Value) flags |= RtNative.InitVerbose;
            int rc = RtNative.RtInit(rtDir, agility, flags);
            PumpNativeLog(64);
            FsrOnly = rc < RtNative.StatusFatalFirst;
            RtModule.Log("[host] ToastRT.dll loaded from " + rtDir + " for FSR 4 only (no ray tracing this session); Agility "
                         + (agility.Length > 0 ? agility : "none (inbox D3D12)") + "; RtInit " + rc);
            return rc;
        }

        /// <summary>One-off FSR event (RT_EVENT_FSR_*): needs only the loaded DLL (the FSR events run outside RT's health gate).</summary>
        internal static void IssueFsr(int eventId, IntPtr data)
        {
            if (!DllLoaded || EventFunc == IntPtr.Zero) return;
            var cb = new CommandBuffer { name = "SPT-Redstone FSR event 0x" + eventId.ToString("x4") };
            cb.IssuePluginEventAndData(EventFunc, eventId, data);
            Graphics.ExecuteCommandBuffer(cb);
            CommandBuffer old = _eventRing[_eventPos];
            _eventRing[_eventPos] = cb;
            _eventPos = (_eventPos + 1) % _eventRing.Length;
            old?.Release();
        }

        /// <summary>The native log drain for sessions where RT's Tick does not run (FSR only, or RT stopped): drains when Tick has
        /// not run in the last two frames.</summary>
        internal static void DrainIfIdle()
        {
            if (!DllLoaded || Time.frameCount - _lastTickFrame <= 1) return;
            PumpNativeLog(LogLinesPerFrame);
        }

        /// <summary>A native log line of the FSR module ("[ToastRT] [fsr] ..."): it goes to the FSR log source.</summary>
        internal static bool IsFsrLine(string line) =>
            line != null && (line.StartsWith("[fsr]", StringComparison.Ordinal) || line.IndexOf("] [fsr]", StringComparison.Ordinal) >= 0);

        /// <summary>"fsr-upscale": the RtFsr* exports, events 0x7420..0x7423 and RT_INIT_FSR_ONLY (the own FSR 4 path).</summary>
        internal static bool NativeFsrUpscale;
        // ---- end FSR 4 upscaling

        private static bool InitRt(string rtDir, string agilityDir)
        {
            try
            {
                rtDir = Path.GetFullPath(rtDir ?? "").TrimEnd('\\', '/');
                int v = RtNative.AbiVersion;
                string agility = ResolveAgility(rtDir, agilityDir);
                uint flags = RtNative.InitDred;
                if (agility.Length > 0) flags |= RtNative.InitPreferAgility;
                if (RtConfig.Verbose != null && RtConfig.Verbose.Value) flags |= RtNative.InitVerbose;
                int rc = RtNative.RtInit(rtDir, agility, flags);
                PumpNativeLog(64);
                if (rc >= RtNative.StatusFatalFirst) return Fail(rc, NativeStatusText(rc));

                Loaded = true;
                Status = rc;
                Healthy = true;
                StatusText = "";
                RtModule.Log("[host] ToastRT.dll API " + v + " loaded from " + rtDir + "; Agility "
                             + (agility.Length > 0 ? agility : "none (inbox D3D12)") + "; RtInit " + rc);
                return true;
            }
            catch (Exception e)   // DllNotFound / EntryPointNotFound / BadImageFormat: the module stays off
            {
                return Fail(10, "ToastRT.dll: " + e.GetType().Name + ": " + e.Message);
            }
        }

        // Agility SDK: the given folder, else rt/D3D12/, only when D3D12Core.dll is in it (one Agility folder for RT, FSR 4 and
        // frame generation). Absolute, with a trailing backslash (the SDK path convention). "" = the inbox D3D12.
        private static string ResolveAgility(string rtDir, string agilityDir)
        {
            string d = agilityDir;
            if (string.IsNullOrEmpty(d)) d = string.IsNullOrEmpty(rtDir) ? null : Path.Combine(rtDir, "D3D12");
            if (string.IsNullOrEmpty(d)) return "";
            d = Path.GetFullPath(d).TrimEnd('\\', '/');
            return File.Exists(Path.Combine(d, "D3D12Core.dll")) ? d + "\\" : "";
        }

        /// <summary>One-off event via a CommandBuffer + Graphics.ExecuteCommandBuffer (runs on the render thread in order).</summary>
        internal static void Issue(int eventId, IntPtr data)
        {
            if (!Loaded || EventFunc == IntPtr.Zero) return;
            var cb = new CommandBuffer { name = "SPT-Redstone RT event 0x" + eventId.ToString("x4") };
            cb.IssuePluginEventAndData(EventFunc, eventId, data);
            Graphics.ExecuteCommandBuffer(cb);
            CommandBuffer old = _eventRing[_eventPos];
            _eventRing[_eventPos] = cb;
            _eventPos = (_eventPos + 1) % _eventRing.Length;
            old?.Release();
        }

        /// <summary>Called by RtModule.Update: log drain, status poll, INIT once, stats 4 times per second -> RtOverlayInfo.</summary>
        internal static void Tick()
        {
            if (!Loaded) return;
            _lastTickFrame = Time.frameCount;   // FSR 4: DrainIfIdle leaves the drain to this Tick while it runs
            PumpNativeLog(LogLinesPerFrame);
            if (_hostFatal) { Healthy = false; if (!_saidFatal) { _saidFatal = true; RtFrame.Detach(); } return; }
            int st = RtNative.RtGetStatus();
            if (st != Status)
            {
                int was = Status;
                Status = st;
                StatusText = st == RtNative.StatusOk ? "" : NativeStatusText(st);
                RtModule.Log("[host] native status " + was + " -> " + st + (StatusText.Length > 0 ? ": " + StatusText : ""));
            }
            Healthy = !_hostFatal && st < RtNative.StatusFatalFirst;
            if (!Healthy)
            {
                if (!_saidFatal)
                {
                    _saidFatal = true;
                    RtFrame.Detach();   // on the first unhealthy poll: command buffers removed, game ambient restored
                    RtModule.Log("[host] RT off for this session: " + StatusText);
                }
            }
            else if (!InitIssued) IssueInit();

            float now = Time.realtimeSinceStartup;
            if (now >= _nextStats)
            {
                _nextStats = now + StatsInterval;
                PollStats(now);
            }
        }

        private static void IssueInit()
        {
            InitIssued = true;
            _initRt = new RenderTexture(8, 8, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "SPT-Redstone RT init" };
            _initRt.Create();
            IntPtr p = _initRt.GetNativeTexturePtr();   // the one render-thread sync, once
            if (p == IntPtr.Zero) { Fail(14, "no native texture for the INIT event"); return; }
            Issue(RtNative.EventInit, p);
            RtModule.Log("[host] INIT event issued (frame " + Time.frameCount + ")");
        }

        private static void PollStats(float now)
        {
            if (_stats.gpuMs == null) { _stats.gpuMs = new float[16]; _stats.gpuMsAvg = new float[16]; }
            _stats.structSize = 200;
            RtNative.RtQueryStats(ref _stats);
            RtOverlayInfo.Stats = _stats;
            RtOverlayInfo.LastPoll = now;
            RtScope.PollStats();   // the scope view's stats and status (only with "scope-view" and a prepared view)
            RtOverlayInfo.State = StateText();
            RtOverlayInfo.Vram = _stats.vramBudgetMB > 0f
                ? _stats.vramUsedMB.ToString("F0") + "/" + _stats.vramBudgetMB.ToString("F0") + " MB (scene " + _stats.sceneMB.ToString("F0")
                  + ", RR " + _stats.rrMB.ToString("F0") + ", textures " + _stats.texturesMB.ToString("F0") + ")"
                : "";
            int n = RtNative.RtGetProviderName(_prov, _prov.Length);
            if (n > 0 && n <= _prov.Length)
            {
                bool same = n == _provLastLen;
                for (int i = 0; same && i < n; i++) same = _prov[i] == _provLast[i];
                if (!same)
                {
                    Buffer.BlockCopy(_prov, 0, _provLast, 0, n);
                    _provLastLen = n;
                    RtOverlayInfo.Provider = Encoding.UTF8.GetString(_prov, 0, n);
                    RtModule.Log("[host] denoiser provider: " + RtOverlayInfo.Provider);
                    if (RtOverlayInfo.Provider != "none" && Healthy) RtFrame.MenuPrewarm();   // prepare the denoiser in the menu
                }
            }
        }

        private static string StateText()
        {
            if (!Healthy) return "off: " + StatusText;
            if (Status == RtNative.StatusNotInit) return InitIssued ? "starting" : "loaded";
            if (Status == RtNative.StatusSceneFailed) return "no scene this raid";
            return RtFrame.Drawing ? "on" : RtFrame.WhyNot;
        }

        internal static string NativeStatusText(int st)
        {
            try
            {
                int n = RtNative.RtGetStatusText(_buf, _buf.Length);
                if (n > 0 && n <= _buf.Length) return "status " + st + ": " + Encoding.UTF8.GetString(_buf, 0, n);
            }
            catch (Exception) { }
            return "status " + st;
        }

        private static void PumpNativeLog(int max)
        {
            try
            {
                int n, k = 0;
                while (k++ < max && (n = RtNative.RtNextLogLine(_buf, _buf.Length)) > 0)
                {
                    string line = Encoding.UTF8.GetString(_buf, 0, Math.Min(n, _buf.Length));
                    if (line.IndexOf("RtInit: ToastRT ", StringComparison.Ordinal) >= 0) NativeFeatures(line);   // "features: ..."
                    if (IsFsrLine(line)) FsrLog(line);   // FSR 4 upscaling: "[ToastRT] [fsr] ..." goes to the FSR log source
                    else RtModule.Log(line);
                }
            }
            catch (Exception) { }
        }

        /// <summary>Capabilities inside API 3 that the loaded ToastRT.dll announces in its RtInit line ("features: ...").
        /// An older DLL has none: the features that need them stay off (the game's own lighting is untouched).</summary>
        internal static bool NativeDirectShadows;
        internal static bool NativeMatchFrame;   // "match-frame" = RT_CF_MATCH_FRAME (ray tracing in the hideout needs it)
        /// <summary>"direct-shadows-many": the stochastic light-shadow tier (RT_LIGHTF_DIRECT_MANY rows, lights.w bits 8..27)
        /// and the light sources beyond flashlights in the exact tier.</summary>
        internal static bool NativeDirectShadowsMany;
        /// <summary>rain: the DLL reads RtReflParams.knobs.y as the rain word ("rain-ripples").</summary>
        internal static bool NativeRain;
        /// <summary>area-light shadows "area-shadows": area-shadow records (RT_LIGHTF_AREA_DIRECT rows, reserved0.z bits 16..31) and the render
        /// event RT_EVENT_AREA_APPLY.</summary>
        internal static bool NativeAreaShadows;
        /// <summary>"area-lut": the DLL has no area-light tables of its own; RtAreaLut hands the game's over (RtSetAreaLut) before the first
        /// area record. Without the word (a DLL with the tables built in) nothing is handed over.</summary>
        internal static bool NativeAreaLut;
        /// <summary>"light-shafts": RT_LIGHTF_SHAFT rows, knobs.w bits 12..31 and the shared texture RT_SHARED_SHAFTS (RtShafts).</summary>
        internal static bool NativeLightShafts;
        /// <summary>"emissive-surfaces": RT_LIGHTF_EMIT_ADD / EMIT_4 glow rows in the exact block, RtSceneSetEmission (glow in
        /// reflections) and debug views 32 / 33 (RtGlow). Without the word nothing of it is sent.</summary>
        internal static bool NativeEmissiveSurfaces;
        /// <summary>"sun-shafts": the RT_LIGHTF_SUNSHAFT row, lights.w bit 29 and reserved0.z bits 8..15 (RtSunShafts; also needs
        /// "light-shafts", which owns the shared texture and the add).</summary>
        internal static bool NativeSunShafts;
        internal static bool NativeShaftsMerge;   // "shafts-merge": the native adds the game's volume buffer copy to the shafts (list C)
        /// <summary>"shaft-cookie": the DLL has no default spot cookie of its own; RtShaftCookie hands the game's over (RtSetShaftCookie)
        /// before the first lamp-shaft row. Without the word (a DLL with the cookie built in) nothing is handed over.</summary>
        internal static bool NativeShaftCookie;
        internal static void NativeFeatures(string rtInitLine)
        {
            int f = rtInitLine.IndexOf("features:", StringComparison.Ordinal);
            int end = f < 0 ? -1 : rtInitLine.IndexOf(", folder", f, StringComparison.Ordinal);
            string feats = f < 0 ? "" : end > f ? rtInitLine.Substring(f, end - f) : rtInitLine.Substring(f);
            Features = feats;   // 1.4: HasNativeFeature(word)
            NativeDirectShadows = feats.IndexOf("direct-shadows", StringComparison.Ordinal) >= 0;
            NativeDirectShadowsMany = HasFeature(feats, "direct-shadows-many");
            NativeMatchFrame = HasFeature(feats, "match-frame");   // hideout
            NativeRain = HasFeature(feats, "rain-ripples");   // rain: RtReflParams.knobs.y = rain word
            NativeSkin = HasFeature(feats, RtNative.FeatureSkinnedCharacters);   // skinned characters
            NativeAreaShadows = HasFeature(feats, "area-shadows");   // area-light shadows
            NativeAreaLut = HasFeature(feats, RtNative.FeatureAreaLut);   // the game's area-light tables come from the host
            NativeLightShafts = HasFeature(feats, "light-shafts");   // light shafts
            NativeFsrUpscale = HasFeature(feats, RtNative.FeatureFsrUpscale);   // FSR 4 upscaling
            NativeEmissiveSurfaces = HasFeature(feats, RtNative.FeatureEmissiveSurfaces);   // glowing surfaces
            NativeScopeView = HasFeature(feats, RtNative.FeatureScopeView);   // ray tracing inside magnified scopes (view 1)
            NativeSunShafts = HasFeature(feats, RtNative.FeatureSunShafts);   // sun shafts (whole word)
            NativeShaftsMerge = HasFeature(feats, RtNative.FeatureShaftsMerge);   // shafts added with the game's own volumetric lights present
            NativeShaftCookie = HasFeature(feats, RtNative.FeatureShaftCookie);   // the game's default spot cookie comes from the host
            RtModule.Log("[host] ToastRT.dll features: " + (f < 0 ? "none announced" : feats.Substring(9).Trim())
                         + "; ray-traced light shadows " + (NativeDirectShadows ? "available" : "not available with this DLL")
                         + "; shadows from all lamps " + (NativeDirectShadowsMany ? "available" : "not available with this DLL")
                         + "; ray tracing in the hideout " + (NativeMatchFrame ? "available" : "not available with this DLL")   // hideout
                         + "; rain ripple detail " + (NativeRain ? "available" : "not available with this DLL")
                         + "; real character shapes " + (NativeSkin ? "available" : "not available with this DLL")
                         + "; area-light shadows " + (NativeAreaShadows ? "available" + (NativeAreaLut ? " (the game's lookup tables are read from the game)" : "") : "not available with this DLL")   // area-light shadows
                         + "; ray-traced light shafts " + (NativeLightShafts ? "available" + (NativeShaftCookie ? " (the game's spot-light cookie is read from the game)" : "") : "not available with this DLL")
                         + "; FSR 4 upscaling " + (NativeFsrUpscale ? "available" : "not available with this DLL")   // FSR 4 upscaling
                         + "; glowing surfaces " + (NativeEmissiveSurfaces ? "available" : "not available with this DLL")
                         + "; ray tracing in scopes " + (NativeScopeView ? "available" : "not available with this DLL")
                         + "; sun shafts " + (NativeSunShafts && NativeLightShafts ? "available" : "not available with this DLL"));
        }

        // FSR 4 upscaling: native FSR lines in the FSR module's log ("SPT-Redstone FSR"). Never throws.
        private static BepInEx.Logging.ManualLogSource _fsrLog;
        private static void FsrLog(string line)
        {
            try { (_fsrLog ?? (_fsrLog = Redstone.Logs.Get(Redstone.Fsr.Plugin.Name))).LogInfo(line); }
            catch (Exception) { RtModule.Log(line); }
        }

        /// <summary>"scope-view": the second view for the game's optic camera (RtView* exports, events 0x7410..0x7413). Without the
        /// word no RtView* export is called and scopes keep the game's own lighting.</summary>
        internal static bool NativeScopeView;

        // skinned characters: RtSkinAddMesh / ReleaseMesh / SetSlot / SubmitPose, RT_INST_SKIN_SLOT rows and RT_LIGHTF_SKIP_LOCAL
        // are used only when the DLL announces "skinned-characters" (an older DLL: capsule proxies exactly as before)
        internal static bool NativeSkin;

        /// <summary>1.4: the features text of the loaded DLL's RtInit line ("" before it / none announced).</summary>
        internal static string Features = "";
        /// <summary>1.4: does the loaded ToastRT.dll announce this feature word (RtNative.Feature*)? Cheap enough per frame (no
        /// allocation); cache it in a field where a feature asks every frame. (Own name: the tests find HasFeature(feats, word) by
        /// name, an overload would make that lookup ambiguous.)</summary>
        internal static bool HasNativeFeature(string word) => HasFeature(Features, word);

        /// <summary>A whole word of the features text ("features: a b, c"): words are separated by spaces, commas or semicolons.</summary>
        internal static bool HasFeature(string feats, string word)
        {
            if (string.IsNullOrEmpty(feats) || string.IsNullOrEmpty(word)) return false;
            int at = 0;
            while ((at = feats.IndexOf(word, at, StringComparison.Ordinal)) >= 0)
            {
                bool startOk = at == 0 || feats[at - 1] == ' ' || feats[at - 1] == ',' || feats[at - 1] == ';' || feats[at - 1] == ':';
                int e = at + word.Length;
                bool endOk = e == feats.Length || feats[e] == ' ' || feats[e] == ',' || feats[e] == ';';
                if (startOk && endOk) return true;
                at = e;
            }
            return false;
        }

        private static bool Fail(int status, string why)
        {
            Status = status;
            StatusText = why;
            Healthy = false;
            _hostFatal = true;
            RtModule.Log("[host] " + why);
            return false;
        }

        private static void OnQuit()
        {
            try { if (Loaded) Issue(RtNative.EventShutdown, IntPtr.Zero); else if (FsrOnly) IssueFsr(RtNative.EventShutdown, IntPtr.Zero); } catch (Exception) { }
        }
    }
}
