// SPT-Redstone's own FSR 4 upscaling: the native side of the FSR module, in ToastRT.dll (feature "fsr-upscale").
// FsrFrame.Upscale keeps every managed step of the frame (owned copies, reactive captures, jitter / motion-vector conventions,
// flags, the 4-slot ring, frame generation inputs); only its native calls come here:
//   start (Tick, main thread, once per session): ToastRT.dll loaded by the RT module, or here (LoadDll + RtInit with
//     RT_INIT_FSR_ONLY when ray tracing is idle, off or failed); "fsr-upscale" in the RtInit features; RtFsrConfigure (rt\ as the
//     FidelityFX folder, FSR device, provider choice, verbose); RT_EVENT_FSR_INIT once (after RT's own INIT event in an RT session);
//     ready when RtFsrStats.status is 0. Any failure: the game's own upscaling for the session (Availability.InitFailed).
//   per frame: RtFsrSubmit(slot) + RT_EVENT_FSR_DISPATCH (data = slot) in the post-process command buffer (or one cached command
//     buffer per slot on the immediate path); the status of the previous frame from a 224-byte RtFsrStats copy (no allocation).
//   prewarm: RtFsrPrewarm + RT_EVENT_FSR_PREWARM (Plugin.Prewarm picks the points); release: RT_EVENT_FSR_RELEASE.
//   4 times per second: the stats for the overlay / [stats] line / status line (ToastRT.RtOverlayInfo).
// 1.4, each part only when the loaded ToastRT.dll names its feature word (FeaturesSeen):
//   context bits    Prewarm adds FsrFrame.ContextBits14 (DYNAMIC_RES "fsr-dynres", DEBUG_VIS "fsr-debug-view") like every frame does
//   optional inputs RtFsrStats.optionalInputs (offset 124): AMD's GET_RESOURCE_REQUIREMENTS answer for the live context ->
//                   ReactiveConsumed (null until native asked it; an older DLL leaves it unknown and FsrFrame keeps its own rule)
//   render size     RenderScale.Changed (raised by RatioSteps) -> a prewarm at the new size before the next frame, unless the live
//                   dynamic-resolution context already covers it
//   scope context   FSR context 1 for ScopeFsr ("fsr-scope"): SubmitScope / IssueScope / PrewarmScope / ReleaseScope,
//                   stats through export 55 (RtFsrGetStatsEx ctx 1). Same ring-slot numbers 0..3; native keeps a ring per context.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using ToastRT;
using UnityEngine;
using UnityEngine.Rendering;

namespace Redstone.Fsr
{
    internal static class FsrBackend
    {
        private enum State { NotStarted, WaitRtInit, WaitFsrInit, Ready, Failed }
        private static State _state = State.NotStarted;
        private static float _t0;
        private static RenderTexture _initRt;      // the "any ID3D11Resource of Unity" of FSR INIT, kept for the session

        internal static bool Ready => _state == State.Ready;
        internal static bool Failed => _state == State.Failed;
        internal static string FailReason;

        // stats (from the raw RtFsrStats copy)
        private static readonly byte[] _raw = new byte[RtNative.FsrStatsSize];
        internal static int StatusNow = RtNative.FsrStatusNotInit;
        internal static uint DeviceInUse, Failovers, ContextsCreated;
        internal static bool IsFsr4;
        internal static string Provider = "";
        internal static int CtxRenderW, CtxRenderH, CtxOutW, CtxOutH;
        internal static string LastError = "";
        internal static uint OptionalInputs;     // RtFsrStats.optionalInputs (1.4); 0 = not asked / an older DLL
        /// The live provider reads the reactive mask: true / false once native asked AMD, null while not known.
        internal static bool? ReactiveConsumed => FsrFrameMath.ReactiveConsumed(OptionalInputs);

        // 1.4 feature words of the loaded ToastRT.dll (re-read only when RtHost.Features changes)
        private static string _featsSeen;
        internal static bool HasDynres, HasDebugView, HasScope, HasGameInput;
        internal static void FeaturesSeen()
        {
            string f = RtHost.Features;
            if (ReferenceEquals(f, _featsSeen)) return;
            _featsSeen = f;
            HasDynres = RtHost.HasFeature(f, RtNative.FeatureFsrDynres);
            HasDebugView = RtHost.HasFeature(f, RtNative.FeatureFsrDebugView);
            HasScope = RtHost.HasFeature(f, RtNative.FeatureFsrScope);
            HasGameInput = RtHost.HasFeature(f, RtNative.FeatureFsrGameInput);
        }
        private static float _nextStats;
        private static readonly CommandBuffer[] _slotCmds = new CommandBuffer[RtNative.FsrRingSlots];

        // ------------------------------------------------------------------ start (Plugin.Update, every frame until ready)
        internal static void Tick()
        {
            if (_state == State.Failed) return;
            try
            {
                RtHost.DrainIfIdle();   // the native log when RT's own Tick does not run (FSR-only session, RT stopped)
                switch (_state)
                {
                    case State.NotStarted: Start(); break;
                    case State.WaitRtInit: IssueInitWhenRtReady(); break;
                    case State.WaitFsrInit: WaitInit(); break;
                }
                float now = Time.realtimeSinceStartup;
                if (_state == State.Ready && now >= _nextStats) { _nextStats = now + 0.25f; PollStats(); }
            }
            catch (Exception e) { Fail("start-up error: " + e.GetType().Name + ": " + e.Message); Plugin.Log.LogError("[fsr] " + e); }
        }

        private static void Start()
        {
            string rtDir = Availability.RtDir;
            FsrGuard.Arm();   // before the first native FSR work of this session
            int initRc = 0;
            if (!RtHost.Loaded)
            {
                // ray tracing idle (Enable off at start), off, or failed before / in RtInit: load the DLL ourselves, FSR only
                if (!RtHost.LoadDll(rtDir)) { Fail(FsrRules.InitFailure(RtHost.DllError, 0, false, 1, 0f, null)); return; }
                initRc = RtHost.InitFsrOnly(rtDir, ToastRT.RtModule.AgilityDir(rtDir));
            }
            string why = FsrRules.InitFailure(null, initRc, RtHost.NativeFsrUpscale, 1, 0f, null);
            if (why != null) { Fail(why); return; }
            int rc = Configure();
            if (rc != 0) { Fail("FSR 4 settings refused (status " + rc + ")"); return; }
            Plugin.Log.LogInfo("[fsr] starting FSR 4 in " + (RtHost.FsrOnly ? "an FSR-only session (no ray tracing)" : "the ray tracing session") +
                               "; FSR device setting: " + FsrSettings.FsrDevice.Value);
            _t0 = Time.realtimeSinceStartup;
            _state = State.WaitRtInit;
            if (!_scaleHooked) { _scaleHooked = true; RenderScale.Changed += OnRenderScaleChanged; }
            IssueInitWhenRtReady();
        }
        private static bool _scaleHooked;

        // In an RT session FSR INIT goes after RT's own INIT event (render-thread order: RT's device first). Waits at most 10 s.
        private static void IssueInitWhenRtReady()
        {
            bool rtFirst = RtHost.Loaded && RtHost.Healthy && !RtHost.InitIssued;
            if (rtFirst && Time.realtimeSinceStartup - _t0 < 10f) return;
            _initRt = new RenderTexture(8, 8, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "SPT-Redstone FSR init" };
            _initRt.Create();
            IntPtr p = _initRt.GetNativeTexturePtr();   // the one render-thread sync, once
            if (p == IntPtr.Zero) { Fail("no native texture for FSR INIT"); return; }
            RtHost.IssueFsr(RtNative.EventFsrInit, p);
            _t0 = Time.realtimeSinceStartup;
            _state = State.WaitFsrInit;
        }

        private static void WaitInit()
        {
            int st = ReadStatus();
            string why = FsrRules.InitFailure(null, 0, true, st, Time.realtimeSinceStartup - _t0, LastError);
            if (why != null) { Fail(why); return; }
            if (st != RtNative.FsrStatusOk) return;
            _state = State.Ready;
            PollStats();
            FeaturesSeen();
            Plugin.Log.LogInfo("[fsr] FSR 4 ready in " + ((Time.realtimeSinceStartup - _t0) * 1000f).ToString("F0") + " ms (" + Providers() + ")" +
                               "; 1.4 native parts: dynamic resolution " + Yn(HasDynres) + ", debug view " + Yn(HasDebugView) +
                               ", scope context " + Yn(HasScope) + ", game colour input " + Yn(HasGameInput));
            Status.Fsr4StateChanged();
        }

        private static void Fail(string reason)
        {
            _state = State.Failed;
            FailReason = reason;
            RtOverlayInfo.FsrRunning = false;
            Availability.InitFailed(reason);
        }

        // ------------------------------------------------------------------ settings
        /// RtFsrConfigure from the current settings (FidelityFX folder rt\, FSR device, Upscaler FSR 3.1 = the 3.1 provider, Detailed FSR log
        /// = verbose). Device and provider apply at the next context; callers that change them release and prewarm afterwards.
        internal static int Configure()
        {
            if (!RtHost.DllLoaded) return RtNative.StatusBadParams;
            IntPtr dir = Marshal.StringToHGlobalUni(Path.GetFullPath(Availability.RtDir).TrimEnd('\\', '/') + "\\");
            try
            {
                var c = new RtFsrConfig
                {
                    structSize = RtNative.FsrConfigSize,
                    deviceMode = DeviceModeNow(),
                    ffxDir = dir,
                    providerId = 0,
                    cfgFlags = FsrRules.CfgFlags(FsrSettings.UpscalerChoice == UpscalerVersion.Fsr31Only, FsrSettings.DebugLog.Value),
                };
                int rc = RtNative.RtFsrConfigure(ref c);   // the folder string is copied by the call
                if (rc != 0) Plugin.Log.LogWarning("[fsr] RtFsrConfigure returned " + rc);
                return rc;
            }
            finally { Marshal.FreeHGlobal(dir); }
        }

        /// The FSR device mode: the setting, except that "Auto" becomes "Shared with ray tracing" while "Character motion from ray
        /// tracing" is on (native merges the characters' motion into FSR's motion copy only on ToastRT's own device;
        /// measured cost of shared vs own: none, 1.290 vs 1.287 ms). "Own device" chosen by hand keeps own (no merge, logged once).
        internal static uint DeviceModeNow()
        {
            uint m = FsrRules.DeviceMode(FsrSettings.FsrDevice.Value);
            if (!FsrSettings.CharacterMotionRtOn) return m;
            if (m == RtNative.FsrDevAuto) return RtNative.FsrDevShared;
            if (m == RtNative.FsrDevOwn && !_ownSkinLogged)
            {
                _ownSkinLogged = true;
                Plugin.Log.LogInfo("[fsr] character motion from ray tracing needs FSR on the shared device; \"FSR device\" is \"Own device\": FSR keeps the game's motion");
            }
            return m;
        }
        private static bool _ownSkinLogged;

        /// "Character motion from ray tracing" changed: configure the device mode and prewarm the live size now (native switches the
        /// device in that prewarm). Without a live context the next normal prewarm or frame applies it.
        internal static void DeviceFollowsSkinMotion(bool on)
        {
            if (!Ready) return;
            Configure();
            Plugin.Log.LogInfo("[fsr] character motion from ray tracing " + (on ? "on" : "off") + ": FSR device mode " + DeviceModeNow());
            if (CtxRenderW > 0 && CtxOutW > 0 && FsrFrame.LastContextFlags != 0)
                Prewarm(CtxRenderW, CtxRenderH, CtxOutW, CtxOutH, FsrFrame.LastContextFlags);
        }

        /// A changed FSR device or Upscaler: configure, free the context, and let the next prewarm build it with the new choice.
        internal static void Reconfigure(string why)
        {
            if (!Ready) return;
            Configure();
            Release();
            Plugin.Prewarm.Force(why);
        }

        // ------------------------------------------------------------------ per frame (FsrFrame.Upscale)
        /// Status of the previous frame's dispatch (RtFsrStats.status); 1 when the DLL is not usable.
        internal static int ReadStatus()
        {
            if (!RtHost.DllLoaded) return RtNative.FsrStatusNotInit;
            try
            {
                _raw[0] = RtNative.FsrStatsSize; _raw[1] = 0; _raw[2] = 0; _raw[3] = 0;
                RtNative.RtFsrGetStats(_raw);
                StatusNow = BitConverter.ToInt32(_raw, 4);
                return StatusNow;
            }
            catch (Exception) { return RtNative.FsrStatusNotInit; }
        }

        /// RtFsrSubmit: the caller fills every field of `p` but the size; p.slot is the ring slot (0 .. 3). Returns 0 or the native status.
        internal static int Submit(ref RtFsrFrameParams p)
        {
            p.structSize = RtNative.FsrFrameParamsSize;
            return RtNative.RtFsrSubmit(ref p);
        }

        /// RT_EVENT_FSR_DISPATCH for ring slot `slot`: into the post-process command buffer, or (immediate path) through one cached
        /// command buffer per slot.
        internal static void Issue(CommandBuffer cb, int slot)
        {
            if (cb != null) { cb.IssuePluginEventAndData(RtHost.EventFunc, RtNative.EventFsrDispatch, (IntPtr)slot); return; }
            CommandBuffer c = _slotCmds[slot];
            if (c == null)
            {
                c = new CommandBuffer { name = "SPT-Redstone FSR 4 slot " + slot };
                c.IssuePluginEventAndData(RtHost.EventFunc, RtNative.EventFsrDispatch, (IntPtr)slot);
                _slotCmds[slot] = c;
            }
            Graphics.ExecuteCommandBuffer(c);
        }

        /// RT_EVENT_FSR_RELEASE: context and textures freed (Compare key, FSR off, the EnableFSR3 guard, a setting change).
        /// The scope context (if one was made) goes with it: its device / provider follow the same settings.
        internal static void Release()
        {
            if (_state != State.Ready) return;
            RtHost.IssueFsr(RtNative.EventFsrRelease, IntPtr.Zero);
            CtxRenderW = CtxRenderH = CtxOutW = CtxOutH = 0;
            OptionalInputs = 0;
            // native RELEASE frees context 1 too: forget it here and tell ScopeFsr, whose next scope frame then prewarms first
            _scopeMade = false;
            ScopeRenderW = ScopeRenderH = ScopeOutW = ScopeOutH = 0;
            TellScopeFsr("main released");   // ScopeFsr.Release returns at once when it had nothing prewarmed
        }

        /// RtFsrPrewarm + RT_EVENT_FSR_PREWARM: the context for this size is created now (behind a menu or loading screen).
        /// The 1.4 context bits are added here as in every frame, so a prewarm and the first frame agree (no re-creation).
        internal static bool Prewarm(int rw, int rh, int ow, int oh, uint flags)
        {
            if (_state != State.Ready) return false;
            flags = (flags & ~(RtNative.FsrfDynamicRes | RtNative.FsrfDebugVis | RtNative.FsrfDrawDebug | RtNative.FsrfCtxScope)) | FsrFrame.ContextBits14();
            int rc = RtNative.RtFsrPrewarm(rw, rh, ow, oh, flags);
            if (rc != 0) { Plugin.Log.LogWarning("[fsr] RtFsrPrewarm " + rw + "x" + rh + " -> " + ow + "x" + oh + " returned " + rc); return false; }
            RtHost.IssueFsr(RtNative.EventFsrPrewarm, IntPtr.Zero);
            return true;
        }

        // ------------------------------------------------------------------ render size changes
        /// RenderScale.Changed (main thread, raised by RatioSteps after the game applied a new ratio, before the next frame is recorded):
        /// prewarm the new size now, so the next frame finds its context. Nothing to do while the live dynamic-resolution context
        /// already covers the size (same output, render size within its maximum), or before FSR 4 has rendered at all.
        private static void OnRenderScaleChanged(int rw, int rh)
        {
            if (_state != State.Ready || FsrFrame.Stopped || FsrFrame.LastUpscaleFrame < 0 || Status.Comparing) return;
            int ow = FsrFrame.CurOutW, oh = FsrFrame.CurOutH;
            if (ow <= 0 || oh <= 0 || rw <= 0 || rh <= 0) return;
            bool dyn = (FsrFrame.ContextBits14() & RtNative.FsrfDynamicRes) != 0;
            if (CtxOutW == ow && CtxOutH == oh && (dyn ? rw <= CtxRenderW && rh <= CtxRenderH : rw == CtxRenderW && rh == CtxRenderH)) return;
            uint flags = FsrFrame.LastContextFlags != 0 ? FsrFrame.LastContextFlags
                : FsrRules.ContextFlags(true, FsrSettings.InfiniteDepth.Value, FsrSettings.UpscalerChoice == UpscalerVersion.Fsr4WithFallback,
                                        FsrRules.ReactiveWanted(FsrSettings.AutoReactive.Value, FsrFrame.ProviderFsr4Hint));
            if (Prewarm(rw, rh, ow, oh, flags))
                Plugin.Log.LogInfo("[fsr] prewarm " + rw + "x" + rh + " -> " + ow + "x" + oh + " (render size changed" + (dyn ? ", above the dynamic context's maximum" : "") + ")");
        }

        // ------------------------------------------------------------------ scope context (FSR context 1; the caller is ScopeFsr)
        private static bool _scopeMade;
        private static readonly byte[] _rawScope = new byte[RtNative.FsrStatsSize];
        private static readonly CommandBuffer[] _scopeSlotCmds = new CommandBuffer[RtNative.FsrRingSlots];
        internal static int ScopeStatus = RtNative.FsrStatusNotInit;
        internal static float ScopeDispatchMs = -1f, ScopeSpanMs = -1f;
        internal static int ScopeRenderW, ScopeRenderH, ScopeOutW, ScopeOutH;

        /// The loaded ToastRT.dll has FSR context 1 and FSR 4 is ready.
        internal static bool ScopeSupported => _state == State.Ready && HasScope;

        /// RtFsrPrewarm for context 1 (RT_FSRF_CTX_SCOPE) + RT_EVENT_FSR_PREWARM_SCOPE. flags: context bits as for the main context.
        internal static bool PrewarmScope(int rw, int rh, int ow, int oh, uint flags)
        {
            if (!ScopeSupported) return false;
            flags = (flags & ~(RtNative.FsrfDrawDebug | RtNative.FsrfDebugVis)) | RtNative.FsrfCtxScope;
            int rc = RtNative.RtFsrPrewarm(rw, rh, ow, oh, flags);
            if (rc != 0) { Plugin.Log.LogWarning("[fsr] scope prewarm " + rw + "x" + rh + " -> " + ow + "x" + oh + " returned " + rc); return false; }
            RtHost.IssueFsr(RtNative.EventFsrPrewarmScope, IntPtr.Zero);
            _scopeMade = true;
            return true;
        }

        /// RtFsrSubmit for context 1: the caller fills every field but the size; RT_FSRF_CTX_SCOPE is set here.
        internal static int SubmitScope(ref RtFsrFrameParams p)
        {
            if (!ScopeSupported) return RtNative.StatusBadParams;
            p.flags = (p.flags & ~RtNative.FsrfDrawDebug) | RtNative.FsrfCtxScope;
            _scopeMade = true;
            return Submit(ref p);
        }

        /// RT_EVENT_FSR_DISPATCH_SCOPE for ring slot `slot` (into the optic camera's command buffer, or immediately).
        internal static void IssueScope(CommandBuffer cb, int slot)
        {
            if (cb != null) { cb.IssuePluginEventAndData(RtHost.EventFunc, RtNative.EventFsrDispatchScope, (IntPtr)slot); return; }
            CommandBuffer c = _scopeSlotCmds[slot];
            if (c == null)
            {
                c = new CommandBuffer { name = "SPT-Redstone FSR 4 scope slot " + slot };
                c.IssuePluginEventAndData(RtHost.EventFunc, RtNative.EventFsrDispatchScope, (IntPtr)slot);
                _scopeSlotCmds[slot] = c;
            }
            Graphics.ExecuteCommandBuffer(c);
        }

        /// RT_EVENT_FSR_RELEASE_SCOPE: context 1 and its textures freed (scope FSR off, a setting change, the main context released).
        internal static void ReleaseScope()
        {
            if (!_scopeMade || _state != State.Ready || !HasScope) return;
            _scopeMade = false;
            RtHost.IssueFsr(RtNative.EventFsrReleaseScope, IntPtr.Zero);
            ScopeRenderW = ScopeRenderH = ScopeOutW = ScopeOutH = 0;
        }

        /// Raised when the main context's release takes context 1 with it (native RELEASE frees both), so ScopeFsr prewarms
        /// again instead of creating context 1 inside a frame. Argument: the reason.
        internal static event Action<string> ScopeReleased;
        private static void TellScopeFsr(string why)
        {
            try { ScopeFsr.Release(why); } catch (Exception e) { Plugin.Log.LogWarning("[fsr] scope FSR release note failed: " + e.Message); }
            try { ScopeReleased?.Invoke(why); } catch (Exception e) { Plugin.Log.LogWarning("[fsr] scope release handler failed: " + e.Message); }
        }

        private static void PollScopeStats()
        {
            if (!_scopeMade || !HasScope) return;
            _rawScope[0] = RtNative.FsrStatsSize; _rawScope[1] = 0; _rawScope[2] = 0; _rawScope[3] = 0;
            if (RtNative.FsrGetStatsEx(RtNative.FsrCtxScope, _rawScope) != 0) return;
            ScopeStatus = BitConverter.ToInt32(_rawScope, 4);
            ScopeRenderW = BitConverter.ToInt32(_rawScope, 24); ScopeRenderH = BitConverter.ToInt32(_rawScope, 28);
            ScopeOutW = BitConverter.ToInt32(_rawScope, 32); ScopeOutH = BitConverter.ToInt32(_rawScope, 36);
            ScopeDispatchMs = BitConverter.ToSingle(_rawScope, 96);
            ScopeSpanMs = BitConverter.ToSingle(_rawScope, 100);
        }

        private static string Yn(bool b) => b ? "yes" : "no";

        // ------------------------------------------------------------------ stats (4 times per second)
        private static readonly byte[] _provLast = new byte[48];
        private static int _provLastLen = -1;

        private static void PollStats()
        {
            ReadStatus();
            DeviceInUse = BitConverter.ToUInt32(_raw, 8);
            Failovers = BitConverter.ToUInt32(_raw, 12);
            ContextsCreated = BitConverter.ToUInt32(_raw, 16);
            IsFsr4 = BitConverter.ToUInt32(_raw, 20) != 0;
            CtxRenderW = BitConverter.ToInt32(_raw, 24); CtxRenderH = BitConverter.ToInt32(_raw, 28);
            CtxOutW = BitConverter.ToInt32(_raw, 32); CtxOutH = BitConverter.ToInt32(_raw, 36);
            RtOverlayInfo.FsrDispatchMs = BitConverter.ToSingle(_raw, 96);
            RtOverlayInfo.FsrSpanMs = BitConverter.ToSingle(_raw, 100);
            RtOverlayInfo.FsrCopyInMs = BitConverter.ToSingle(_raw, 104);
            RtOverlayInfo.FsrCpuMs = BitConverter.ToSingle(_raw, 108);
            RtOverlayInfo.FsrRunning = FsrFrame.LastUpscaleFrame >= 0 && Time.frameCount - FsrFrame.LastUpscaleFrame < 30;
            OptionalInputs = BitConverter.ToUInt32(_raw, 124);   // 1.4: optionalInputs (an older DLL: 0 = not known)
            FeaturesSeen();
            PollScopeStats();
            int n = 0;
            while (n < 48 && _raw[48 + n] != 0) n++;
            bool same = n == _provLastLen;
            for (int i = 0; same && i < n; i++) same = _raw[48 + i] == _provLast[i];
            if (!same)
            {
                Buffer.BlockCopy(_raw, 48, _provLast, 0, n);
                _provLastLen = n;
                Provider = Encoding.UTF8.GetString(_raw, 48, n);
            }
            int e = 0;
            while (e < 96 && _raw[128 + e] != 0) e++;
            if (e > 0 && (LastError.Length != e || LastError != Encoding.UTF8.GetString(_raw, 128, e))) LastError = Encoding.UTF8.GetString(_raw, 128, e);
        }

        /// The provider list after FSR INIT ("4.1.2, 3.1.6, 2.3.4"), for the ready line.
        private static string Providers()
        {
            try
            {
                var ids = new ulong[8];
                var names = new byte[8 * 64];
                int n = RtNative.RtFsrGetProviders(ids, names, ids.Length);
                if (n <= 0) return "no provider listed yet";
                var sb = new StringBuilder("providers ");
                for (int i = 0; i < Math.Min(n, ids.Length); i++)
                {
                    int len = 0;
                    while (len < 64 && names[i * 64 + len] != 0) len++;
                    if (i > 0) sb.Append(", ");
                    sb.Append(Encoding.UTF8.GetString(names, i * 64, len));
                }
                return sb.ToString();
            }
            catch (Exception e) { return "providers not readable (" + e.GetType().Name + ")"; }
        }
    }
}
