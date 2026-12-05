// What the player is told when ray tracing is off or paused: one line each, shown once per session (Redstone.Notices.Once)
// and also written to the log.
// CameraPause runs the per-frame checks of the FPS camera (from RtFrame.TickGuarded): supersampling (the game's SSAA renders
// into a target larger than the screen only between its OnPreCull and OnPostRender, so the size ray tracing prepared never
// matches) and thermal vision on the main camera (it replaces the lit colour, so the GI would be wasted). The components are
// read from the camera itself (the same ones CameraManager.InitCamera uses) and cached per camera; no allocation per frame.
// 1.4: the thermal pause is the setting "Pause GI and reflections under thermal" (default on; off = ray tracing keeps
// running under thermal vision, for a cost comparison). The pause stops every ray-traced pass (GI, reflections and the sun), not
// only GI and reflections: ThermalVision replaces the lit colour with GBuffer0 and sets the shadow distance to 0 between its
// OnPreCull and OnPostRender (decompiled ThermalVision; _ThermalVisionOn is set only inside that window, so the component's On
// flag is read). The scope's own thermal pause stays in RtScope.
using System;
using System.Globalization;
using UnityEngine;

namespace ToastRT
{
    internal static class RtNotices
    {
        private const string Off = " The game's own lighting is used.";
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // ------------------------------------------------------------------ texts (pure functions, tested offline)
        // Plain English, each says what to do. The log source is "SPT-Redstone RT".
        internal static string FilesMissing() =>
            "Ray tracing is off: its files are missing or blocked. Reinstall SPT-Redstone and install the Microsoft Visual C++ 2015-2022 (x64) runtime." + Off;
        internal static string NotAmd() => "Ray tracing is off: it needs an AMD Radeon RX 9000 graphics card." + Off;
        internal static string OldRadeon() =>
            "Ray tracing is off: AMD's ray-traced lighting (FSR Ray Regeneration) only runs on Radeon RX 9000 cards." + Off;
        /// <summary>A supported card (RX 9000) whose driver offers no ray tracing / Ray Regeneration: the driver (or Windows 10) is the cause.</summary>
        internal static string DriverTooOld(bool windows10) =>
            "Ray tracing is off: your AMD graphics driver cannot run it. Install " + Redstone.GpuGate.MinDriver + " or newer (amd.com/support) and restart." +
            (windows10 ? " AMD also lists Windows 11 as required." : "");
        internal static string RrFailed(int code) =>
            "Ray tracing is off: AMD FSR Ray Regeneration could not start (code " + code + "). Update your AMD graphics driver; if it keeps happening, send us BepInEx/LogOutput.log." + Off;
        internal static string DeviceLost() => "Ray tracing was turned off because the graphics driver reset. Restart the game to try again.";
        internal static string OutOfMemory() => "Ray tracing was turned off for this session to keep the game smooth: video memory is full.";
        internal static string Other(int code) => "Ray tracing is off for this session after an error (code " + code + "); see BepInEx/LogOutput.log." + Off;
        internal static string Error(string where) => "Ray tracing is off for this session after an error (" + where + "); see BepInEx/LogOutput.log." + Off;
        internal static string DidNotStart(string why) => "Ray tracing did not start (" + why + "); see BepInEx/LogOutput.log." + Off;
        /// <summary>an error in the hideout part; raids keep ray tracing.</summary>
        internal static string HideoutError() =>
            "Ray tracing in the hideout is off until the game restarts after an error; raids are not affected. See BepInEx/LogOutput.log." + Off;
        internal const string EnableOff = "Ray tracing is off. To use it: F12 > SPT-Redstone > 2. Ray tracing > Ray tracing, then restart the game.";

        /// <summary>1.5.3: a card under 16 GB whose ray tracing settings are above its baseline (8 GB: Low, 12 GB: Medium; shown at the
        /// change and at every raid start).</summary>
        internal static string SmallCardAboveLow(string card, int mb) => SmallCardAbove(card, mb, "Low");
        internal static string SmallCardAbove(string card, int mb, string baseline) =>
            "Ray tracing: " + (string.IsNullOrEmpty(card) || card.StartsWith("an ", StringComparison.Ordinal) || card.StartsWith("vendor ", StringComparison.Ordinal) ? "this graphics card" : "the " + card) + " has " + Redstone.GpuGate.Gb(mb) + " of video memory. Settings above " + baseline + " can run out of video memory and cause stutter or crashes - at your own risk.";
        /// <summary>1.5.3: a card under 16 GB without enough free video memory at raid start: off for this raid, settings unchanged.</summary>
        internal static string VramOffThisRaid(string map, double needMB, double freeMB) =>
            "Ray tracing is off this raid on " + map + ": not enough free video memory (needs about " + (needMB / 1024.0).ToString("F1", Inv) + " GB, "
            + (Math.Max(0.0, freeMB) / 1024.0).ToString("F1", Inv) + " GB free). Pick a lower Lighting preset or lower Texture quality." + Off;
        internal static string NotEnoughVram(double needMB, double freeMB) =>
            "Ray tracing: video memory is nearly full (it needs about " + (needMB / 1024.0).ToString("F1", Inv) + " GB free, "
            + (Math.Max(0.0, freeMB) / 1024.0).ToString("F1", Inv) + " GB free now). If the game stutters, lower Texture quality or close other programs.";
        internal static string SceneOverBudget(string map, double estMB, int budgetMB, RtPreset p) =>
            "Ray tracing: the scene of " + map + " needs about " + estMB.ToString("F0", Inv) + " MB of video memory, more than " + (p == RtPreset.Custom ? "the scene budget" : p + " plans for")
            + " (" + budgetMB + " MB). If the game stutters, pick a lower Lighting preset.";
        internal const string Supersampling =
            "Ray tracing is paused: the game's Resampling is above 1x (supersampling). Set Settings > Graphics > Resampling to 1x or lower to use it.";
        internal const string NotDeferredHdr =
            "Ray tracing is paused: the game camera does not render in deferred HDR (Settings > Graphics > High-quality color, or a mod that changes the camera).";
        internal const string Thermal = "Ray tracing is paused while thermal vision is on.";

        // WhyNot words (constant strings: RtFrame.WhyNot allocates nothing)
        internal const string WhySupersampling = "paused: game supersampling (Resampling above 1x)", WhyThermal = "paused: thermal vision",
                              WhyNotDeferred = "paused: the camera is not deferred HDR";

        /// <summary>The notice for a fatal native status (>= 10). vendor = SystemInfo.graphicsDeviceVendorID. rx9000 = the card is a
        /// supported RDNA 4 card: then "no ray tracing / SM 6.6 / Ray Regeneration" (12, 13, 15) points at the driver or Windows.</summary>
        internal static string Fatal(int status, int vendor) => FatalFor(status, vendor, false, false);

        internal static string FatalFor(int status, int vendor, bool rx9000, bool windows10)
        {
            bool amd = vendor == 0x1002;
            switch (status)
            {
                case 10: return FilesMissing();
                case 12: case 13: case 15: return rx9000 ? DriverTooOld(windows10) : amd ? OldRadeon() : NotAmd();
                case 11: case 14: return amd ? Other(status) : NotAmd();
                case 17: return RrFailed(status);
                case 19: return OutOfMemory();
                case 20: return DeviceLost();
                default: return Other(status);
            }
        }

        /// <summary>Fatal() for this PC (the host's card data). Never throws.</summary>
        internal static string FatalHere(int status)
        {
            Redstone.GpuInfo g = Redstone.Plugin.Gpu;
            bool rx = false, w10 = false;
            try { rx = Redstone.GpuGate.IsRdna4(g); w10 = g != null && Redstone.GpuGate.Windows10(Redstone.GpuGate.WindowsBuild(g.Os)); } catch (Exception) { }
            return FatalFor(status, g != null && g.VendorId != 0 ? g.VendorId : Vendor(), rx, w10);
        }

        internal static int Vendor() { try { return SystemInfo.graphicsDeviceVendorID; } catch (Exception) { return 0; } }

        // ------------------------------------------------------------------ per-frame camera checks
        private static Camera _cam;
        private static SSAA _ssaa;
        private static ThermalVision _thermal;
        private static HBAO _hbao;
        private static bool _hbaoOn;

        private static bool _hbaoSaid;
        private static string F(BepInEx.Configuration.ConfigEntry<float> e) => e != null ? e.Value.ToString("G3", Inv) : "-";

        /// <summary>The game's HBAO (SSAO) image effect runs on the FPS camera this frame. Updated by CameraPause.</summary>
        internal static bool HbaoOn => _hbaoOn;

        /// <summary>null = RT may draw; else the WhyNot word (a notice is shown once). Main thread, every frame; no allocation.</summary>
        internal static string CameraPause(Camera cam)
        {
            if (!ReferenceEquals(cam, _cam))
            {
                _cam = cam;
                _ssaa = cam.GetComponent<SSAA>();
                _thermal = cam.GetComponent<ThermalVision>();
                _hbao = cam.GetComponent<HBAO>();
            }
            bool hb = _hbao != null && _hbao.isActiveAndEnabled;
            if (hb != _hbaoOn || !_hbaoSaid)
            {
                _hbaoSaid = true;
                RtModule.Log("[frame] the game's SSAO (HBAO) is " + (hb ? "on: RT AO strength = 'AO strength with game SSAO' " + F(RtPresets.AoStrengthHbao)
                                                                         : "off: RT AO strength = 'AO strength' " + F(RtConfig.AoStrength)));   // on change only
            }
            _hbaoOn = hb;
            if (_ssaa != null && _ssaa.GetCurrentSSRatio() > 1.001f)
            {
                Redstone.Notices.Once("rt.pause.ssaa", Supersampling);
                return WhySupersampling;
            }
            if (RtScope.ThermalOn(_thermal) && (ThermalPause == null || ThermalPause.Value))
            {
                Redstone.Notices.Once("rt.pause.thermal", Thermal);
                if (!_thermalSaid)
                {
                    _thermalSaid = true;
                    RtModule.Log("[frame] thermal vision on: ray tracing paused (bounce light, reflections and sun shadows; no GPU work) - the game "
                                 + "replaces the lit picture with its thermal view, which FSR then upscales as it is; it resumes with a history reset");
                }
                return WhyThermal;
            }
            return null;
        }

        /// 1.4: "RT: 1. Ray tracing > Pause GI and reflections under thermal" (bound by RtClouds.Bind; null = on).
        internal static BepInEx.Configuration.ConfigEntry<bool> ThermalPause;
        private static bool _thermalSaid;

        internal static void NotDeferred() => Redstone.Notices.Once("rt.pause.deferred", NotDeferredHdr);
    }
}
