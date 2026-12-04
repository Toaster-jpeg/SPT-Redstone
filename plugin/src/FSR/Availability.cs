// Can FSR 4 run in this session, and what happens when it cannot.
//
// FSR 4 runs in SPT-Redstone's own ToastRT.dll (rt/: ToastRT.dll + AMD's FidelityFX loader and upscaler, rt/D3D12/ the Agility
// runtime). Decides, in this order: another mod that also replaces the game's FSR 3 pass (src/Host/Conflicts.cs), master switch
// (F12), DirectX 11, AMD card, VR (a stereo camera: the game's own upscaling), the start guard (the last session ended while FSR 4
// was starting), files present, the native start (FsrBackend: DLL, "fsr-upscale", FSR INIT status) and any unrecoverable native
// status while rendering. The first
// failing step is the user-visible reason; the game's own upscaling is used for the rest of the session. Every change is reported
// through Status (one log line + the on-screen status line).
// FsrRules holds the decisions that need no Unity (offline test: test/FsrPathTest.cs).
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;

namespace Redstone.Fsr
{
    internal static class Availability
    {
        internal static string PluginDir, RtDir;
        internal static string StartNote;          // shown once at start (start guard)
        internal static bool Conflict;             // another mod also replaces the game's FSR 3 pass (Redstone.Conflicts, first frame)
        internal static string ConflictOwner;      // its Harmony id, read at run time

        private static bool _cheapDone;
        private static string _cheapReason;
        private static string _failReason;         // init / runtime
        private static string _guardReason;        // the start guard tripped at this start
        internal static bool ReapplyPending;      // set on a failure; Plugin.Update restores the game's ratio

        // ------------------------------------------------------------------ start-up
        internal static void Init(string pluginDir, string rtDir, string fsrDir)
        {
            PluginDir = pluginDir;
            RtDir = rtDir;
            Plugin.Log.LogInfo("[fsr] FSR 4 runs in SPT-Redstone's own code (" + Path.Combine(rtDir ?? "", "ToastRT.dll") + ")");
            if (FsrRules.OldFsrFolder(fsrDir))
                Plugin.Log.LogInfo("[fsr] the fsr folder of an older SPT-Redstone (" + fsrDir + ") is unused and can be deleted");
            _guardReason = FsrGuard.AtStart();
            if (_guardReason != null) StartNote = "FSR 4 is off for this session: " + _guardReason + ". It is tried again at the next start";
        }

        // ------------------------------------------------------------------ checks
        private static void RunCheapChecks()
        {
            _cheapDone = true;
            GraphicsDeviceType api = SystemInfo.graphicsDeviceType;
            _cheapReason = FsrRules.StartReason(api == GraphicsDeviceType.Direct3D11, api.ToString(),
                SystemInfo.graphicsDeviceVendorID == 0x1002 || FsrSettings.AllowNonAmd.Value, SystemInfo.graphicsDeviceName,
                FsrFrame.StereoActive, _guardReason, FsrRules.MissingFile(RtDir));
            Plugin.Log.LogInfo("[check] GPU '" + SystemInfo.graphicsDeviceName + "' vendor 0x" + SystemInfo.graphicsDeviceVendorID.ToString("X4") +
                               ", API " + api + ": " + (_cheapReason == null ? "basic checks passed" : "FSR 4 cannot run, " + _cheapReason));
            if (_cheapReason != null && FsrSettings.Enabled.Value)
                Plugin.Log.LogInfo(FsrRules.UnavailableLine(_cheapReason));
        }

        internal static bool CheapOk
        {
            get { if (!_cheapDone) RunCheapChecks(); return _cheapReason == null; }
        }

        /// FSR 4 may handle the game's FSR 3 frames (state only; it renders once FsrBackend is ready, and FsrFrame.Upscale can still fail).
        internal static bool Fsr4MayRun =>
            FsrSettings.Enabled.Value && !Conflict && !FsrFrame.StereoActive && CheapOk && _failReason == null && !FsrFrame.Stopped;

        /// Why FSR 4 cannot run, or null.
        internal static string Reason
        {
            get
            {
                if (Conflict) return FsrRules.ConflictReason(ConflictOwner);
                if (!FsrSettings.Enabled.Value) return "switched off in F12 (1. Upscaling (FSR 4) > FSR 4 upscaling)";
                if (FsrFrame.StereoActive) return FsrRules.VrReason;
                if (!CheapOk) return _cheapReason;
                return _failReason;
            }
        }

        // ------------------------------------------------------------------ failures
        internal static void InitFailed(string reason) => Fail(reason, "start");

        internal static void RuntimeFailed(int nativeStatus) => Fail(FsrRules.StatusText(nativeStatus), "while rendering");

        private static void Fail(string reason, string where)
        {
            if (_failReason != null) return;
            _failReason = reason;
            ReapplyPending = true;      // the game's FSR 3 gets its own ratio back (from Plugin.Update)
            Status.Comparing = false;
            FsrGuard.Clear("FSR 4 stopped without a crash");   // a reported failure is not a crash: the next start tries again
            Plugin.Log.LogWarning(FsrRules.UnavailableLine(reason) + " (" + where + ")");
            // say it on screen even when no FSR mode is selected
            Status.Show("FSR 4 stopped: " + reason + " · using the game's own upscaling");
            Status.Fsr4StateChanged();
        }

        internal static string StatusText(int st) => FsrRules.StatusText(st);

        // ------------------------------------------------------------------ menu
        /// Label for the game's FSR 3 row, or null to leave the stock row alone.
        internal static string MenuLabel(out bool testOnly)
        {
            testOnly = false;
            if (!FsrSettings.MenuIntegration.Value)
                return null;
            if (!Fsr4MayRun)
            {
                if (!FsrSettings.MenuTestRelabel.Value) return null;
                testOnly = true;
                return "AMD FSR 4";
            }
            if (FsrFrame.ProviderKnown && !FsrFrame.ProviderIsFsr4)
                return "AMD FSR 3.1";
            return "AMD FSR 4";
        }
    }

    /// Crash guard: set in the config (flushed) before FSR 4's first native work of a session, cleared after GuardSeconds of
    /// FSR 4 rendering with status 0, at a normal exit, or when FSR 4 stops with a reported error. Found set at the next start =
    /// the game closed while FSR 4 was starting or running: that start uses the game's own upscaling once (with a notice) and
    /// clears it, so the start after that tries FSR 4 again.
    internal static class FsrGuard
    {
        internal const float GuardSeconds = 8f;
        private static bool _armed;

        /// Called once at start: the reason this session must not use FSR 4, or null. Clears a found marker.
        internal static string AtStart()
        {
            string found = FsrSettings.StartGuard.Value ?? "";
            string why = FsrRules.GuardReason(found);
            if (why != null)
            {
                Plugin.Log.LogWarning("[fsr] start guard found set (" + found + "): " + why + "; this session uses the game's own upscaling");
                Write("");
            }
            return why;
        }

        /// Before FSR 4's first native work of this session (once).
        internal static void Arm()
        {
            if (_armed) return;
            _armed = true;
            Write(FsrRules.GuardText(DateTime.Now));
            try { Application.quitting += () => Clear("normal exit"); } catch (Exception) { }
        }

        /// Called 4x per second with the seconds FSR 4 has rendered with status 0 without a break.
        internal static void Tick(float goodSeconds)
        {
            if (_armed && goodSeconds >= GuardSeconds) Clear("FSR 4 rendered " + GuardSeconds + " s without error");
        }

        internal static void Clear(string why)
        {
            if (!_armed) return;
            _armed = false;
            Write("");
            try { Plugin.Log.LogInfo("[fsr] start guard cleared: " + why); } catch (Exception) { }
        }

        internal static bool Armed => _armed;

        private static void Write(string v)
        {
            try { FsrSettings.StartGuard.Value = v; FsrSettings.Save(); }
            catch (Exception e) { try { Plugin.Log.LogError("[fsr] could not write the start guard: " + e.Message); } catch (Exception) { } }
        }
    }

    /// The decisions of the FSR 4 start and run that need no Unity (offline test: test/FsrPathTest.cs).
    internal static class FsrRules
    {
        // "FSR device" values (F12) -> RtFsrConfig.deviceMode
        internal const string DeviceAuto = "Auto", DeviceShared = "Shared with ray tracing", DeviceOwn = "Own device";
        internal static readonly string[] RequiredFiles = { "ToastRT.dll", "amd_fidelityfx_loader_dx12.dll", "amd_fidelityfx_upscaler_dx12.dll" };
        internal const int RecoveringFramesLimit = 300;   // FsrStatusDeviceLost for this many frames in a row = give up
        internal const float InitTimeoutSeconds = 15f;
        internal const string GuardPrefix = "FSR 4 starting since ";

        internal static uint DeviceMode(string setting)
        {
            if (setting == DeviceShared) return ToastRT.RtNative.FsrDevShared;
            if (setting == DeviceOwn) return ToastRT.RtNative.FsrDevOwn;
            return ToastRT.RtNative.FsrDevAuto;
        }

        internal static string DeviceWord(uint deviceInUse) => deviceInUse == 1 ? "shared device" : deviceInUse == 2 ? "own device" : "no device";

        /// RtFsrConfig.cfgFlags: Upscaler FSR 3.1 = the 3.1 provider; Detailed FSR log = verbose native lines.
        internal static uint CfgFlags(bool prefer31, bool verbose) =>
            (prefer31 ? ToastRT.RtNative.FsrcPrefer31 : 0u) | (verbose ? ToastRT.RtNative.FsrcVerbose : 0u);

        /// Why FSR 4 cannot run at all this session (before any native call), or null. Order = what the player should fix first.
        internal static string StartReason(bool dx11, string api, bool amdOrAllowed, string gpuName, bool vr, string guardReason, string missingFile)
        {
            if (!dx11) return "the game is running on " + api + ", FSR 4 needs DirectX 11";
            if (!amdOrAllowed) return "not an AMD graphics card (" + gpuName + ")";
            if (vr) return VrReason;
            if (guardReason != null) return guardReason;
            if (missingFile != null) return "a file is missing: SPT-Redstone/rt/" + missingFile + " (reinstall SPT-Redstone)";
            return null;
        }

        internal static string MissingFile(string rtDir)
        {
            foreach (string f in RequiredFiles)
            {
                bool ok;
                try { ok = !string.IsNullOrEmpty(rtDir) && File.Exists(Path.Combine(rtDir, f)); } catch (Exception) { ok = false; }
                if (!ok) return f;
            }
            return null;
        }

        /// SPT-Redstone/fsr of 1.0-1.2 is still there (the mod never deletes it; since 1.3 everything is in rt/).
        internal static bool OldFsrFolder(string fsrDir)
        {
            try { return !string.IsNullOrEmpty(fsrDir) && Directory.Exists(fsrDir); } catch (Exception) { return false; }
        }

        internal const string VrReason = "VR: ray tracing and FSR 4 are for the flat screen; the game's own lighting and upscaling are used";

        /// Why FSR 4 steps aside: another mod (named by its Harmony id, read at run time) also replaces the game's FSR 3 pass.
        internal static string ConflictReason(string owner) =>
            "another mod (Harmony id " + (string.IsNullOrEmpty(owner) ? "unknown" : owner) + ") also replaces the game's FSR 3 pass. Remove one of the two";

        /// The one log line of every failure.
        internal static string UnavailableLine(string reason) => "[fsr] FSR 4 unavailable: " + reason + "; the game's own upscaling is used";

        // ---- start guard
        internal static string GuardText(DateTime now) =>
            GuardPrefix + now.ToString("yyyy-MM-dd HH:mm:ss") + " (cleared after " + FsrGuard.GuardSeconds + " s of working FSR 4 or at a normal exit)";

        internal static string GuardReason(string marker) =>
            string.IsNullOrEmpty(marker) ? null : "the last game session ended while FSR 4 was starting or running";

        // ---- native start (FsrBackend)
        /// The reason the native start failed, or null. dllError: LoadDll's error or null; initRc: RtInit's return in an FSR-only
        /// session (0 otherwise); fsrStatus: RtFsrStats.status after FSR INIT (NOT_READY = not done yet); waited: seconds since FSR INIT.
        internal static string InitFailure(string dllError, int initRc, bool feature, int fsrStatus, float waited, string lastError)
        {
            if (dllError != null) return "ToastRT.dll did not load (" + dllError + ")";
            if (initRc >= ToastRT.RtNative.StatusFatalFirst) return "ToastRT.dll did not start (status " + initRc + ")";
            if (!feature) return "this ToastRT.dll has no FSR 4 upscaling (it is older than SPT-Redstone 1.3)";
            if (Stops(fsrStatus)) return StatusText(fsrStatus) + (string.IsNullOrEmpty(lastError) ? "" : " (" + lastError + ")");
            if (fsrStatus == ToastRT.RtNative.FsrStatusNotInit && waited > InitTimeoutSeconds) return "FSR 4 start-up did not finish in " + InitTimeoutSeconds + " s";
            return null;
        }

        // ---- while rendering
        internal enum Act { Render, KeepCalling, Stop }

        /// A status that is neither OK nor "not ready yet" (the native side failed).
        internal static bool Stops(int st) => st != ToastRT.RtNative.FsrStatusOk && st != ToastRT.RtNative.FsrStatusNotInit;

        /// What FsrFrame.Upscale does with the native status of the previous frame. OK and NOT_READY render; DEVICE_LOST (native fails
        /// over to an own device) keeps calling until RecoveringFramesLimit frames in a row; any other code (DISPATCH after the native
        /// failover limit, CRASHED, BAD_PARAMS, ...) stops FSR 4 for the session (the game's own upscaling).
        internal static Act OnStatus(int st, ref int recoveringFrames)
        {
            if (st == ToastRT.RtNative.FsrStatusDeviceLost)
                return ++recoveringFrames > RecoveringFramesLimit ? Act.Stop : Act.KeepCalling;
            recoveringFrames = 0;
            return Stops(st) ? Act.Stop : Act.Render;
        }

        /// The player text of a native status (RT_FSR_STATUS_*, by name: the numbers belong to ToastRT.h).
        internal static string StatusText(int st)
        {
            if (st == ToastRT.RtNative.FsrStatusNotInit) return "FSR 4 not initialised";
            if (st == ToastRT.RtNative.FsrStatusLoader) return "AMD FidelityFX loader DLL could not be loaded";
            if (st == ToastRT.RtNative.FsrStatusEntryPoints) return "AMD FidelityFX entry points missing";
            if (st == ToastRT.RtNative.FsrStatusNoVersions) return "the driver offers no FSR upscaler";
            if (st == ToastRT.RtNative.FsrStatusDevice) return "DirectX 12 device could not be created";
            if (st == ToastRT.RtNative.FsrStatusInterop) return "the driver cannot share textures between DX11 and DX12";
            if (st == ToastRT.RtNative.FsrStatusDeviceLost) return "the DirectX 12 device kept getting lost";
            if (st == ToastRT.RtNative.FsrStatusContext) return "the FSR context could not be created";
            if (st == ToastRT.RtNative.FsrStatusDispatch) return "FSR dispatch failed";
            if (st == ToastRT.RtNative.FsrStatusCrashed) return "FSR 4 crashed inside the driver or AMD's code and was stopped";
            if (st == ToastRT.RtNative.FsrStatusBadParams) return "FSR 4 refused the frame settings";
            return "native status " + st;
        }

        // ---- reactive mask
        /// The provider name of a live context is an FSR 4 upscaler ("4.x").
        internal static bool IsFsr4Provider(string provider) => provider != null && provider.StartsWith("4.", StringComparison.Ordinal);

        /// Reactive captures and the REACTIVE bit: the setting is on and the running upscaler uses them. FSR 4 does not (AMD's resource
        /// query on a live 4.x context lists no optional input; measured), FSR 3.1 does. While the
        /// provider is not known yet (providerIsFsr4 null), they stay on.
        internal static bool ReactiveWanted(bool setting, bool? providerIsFsr4) => setting && providerIsFsr4 != true;

        // ---- sharpening
        /// The sharpness sent to FSR: the setting, clamped to 0..1; at Native AA an untouched setting (the default) gives
        /// FsrSettings.FullResolutionSharpnessDefault (no sharpening). nativeAA = the frame renders at a Native AA ratio.
        internal static float EffectiveSharpness(float setting, bool nativeAA)
        {
            if (nativeAA && Math.Abs(setting - FsrSettings.SharpnessDefault) < 1e-4f) return FsrSettings.FullResolutionSharpnessDefault;
            return setting < 0f ? 0f : setting > 1f ? 1f : setting;
        }

        /// 1.4 ratio-aware form: upscale = output width / render width of the frame. An untouched
        /// setting (the default) gives default x RatioLogic.SharpnessRatioFactor(upscale): 0 at Native AA (as above), the full default
        /// from 1.5x (Quality, Balanced, ...; also every dynamic-resolution step between them), a share in between for custom ratios
        /// (1.25x: half). A value the player chose is used as it is, at every ratio (unchanged from 1.3).
        internal static float EffectiveSharpnessAt(float setting, float upscale)
        {
            if (Math.Abs(setting - FsrSettings.SharpnessDefault) >= 1e-4f) return setting < 0f ? 0f : setting > 1f ? 1f : setting;
            float f = RatioLogic.SharpnessRatioFactor(upscale);
            return f <= 0f ? FsrSettings.FullResolutionSharpnessDefault : FsrSettings.SharpnessDefault * f;
        }

        // ---- prewarm (Plugin.Prewarm)
        /// The render size Unity gives a camera with rect (0, 0, ratio, ratio) on an output of out pixels (rounded).
        internal static int RenderSize(int outPx, float ratio) => Math.Max(1, (int)(outPx * ratio + 0.5f));

        /// Flags of a context before any frame was seen (the frame flags of FsrFrame.Upscale without the per-frame RESET / OPTIC).
        internal static uint ContextFlags(bool hdr, bool depthInfinite, bool preferFsr4, bool reactive) =>
            FsrFrameMath.Flags(hdr, depthInfinite, preferFsr4, reactive, false, false);

        internal const uint PerFrameFlags = ToastRT.RtNative.FsrfReset | ToastRT.RtNative.FsrfOptic;
    }
}
