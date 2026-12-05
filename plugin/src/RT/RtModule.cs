// The "RT" module of SPT-Redstone: ray-traced lighting (GI + AO + sun shadows) denoised by AMD FSR Ray Regeneration. The
// native part is ToastRT.dll in BepInEx/plugins/SPT-Redstone/rt.
// This file: start-up, per-frame driver, hotkeys and failure policy. Settings: RtConfig.cs; ambient: RtAmbient.cs;
// native host and frame: RtHost.cs, RtFrame.cs; scene: RtScene.cs.
//   Start (host, game start): "Enable" off = idle (nothing loaded, nothing patched, nothing per frame). On: the rt/ files are
//     checked, RtHost.Load (LoadLibraryW + RtGetAbiVersion + RtInit, no D3D), the AmbientLight.SetSH postfix (Harmony id toast.rt),
//     the denoiser keys set away from AMD's default, the verbose switch.
//   Update (main thread, every frame): RtAmbient.Tick (undo a missed restore), RtHost.Tick (log drain, status, INIT, stats),
//     hotkeys, RtScene.Tick (raid load: enumerate + build), RtFrame.Tick (camera attach, A/B, detach when unhealthy),
//     RtDiag.Tick ([sun] lines, [stats] every 10 s, the overlay's sun / SH words).
//   A/B (RT: 1. Ray tracing > On / off key, Left Ctrl+F6): RT off = the game's own lighting with everything kept in memory; on
//     again = denoiser history reset. Debug view key (Left Ctrl+F7) steps RT: 5. Debug > Debug view.
//   Failures: a fatal native status (>= 10) or a C# exception switches the module off for the session (camera buffers out,
//     ambient restored, one notice); nothing is thrown into the game.
//   Quit: RT_EVENT_SHUTDOWN.
using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace ToastRT
{
    internal sealed class RtModule : Redstone.ModuleBehaviour
    {
        internal const string LogName = "SPT-Redstone RT", HarmonyId = "toast.rt";
        internal static readonly string[] Files = { "ToastRT.dll", "amd_fidelityfx_loader_dx12.dll", "amd_fidelityfx_denoiser_dx12.dll" };
        protected override string LogSourceName => LogName;

        internal static bool Up;                  // module started and not faulted
        internal static bool AbActive = true;     // A/B state (hotkey), RT drawn when Up && AbActive && RtHost.Healthy
        internal static string RtDir = "";        // BepInEx/plugins/SPT-Redstone/rt (absolute)
        internal static bool Started, Faulted;    // Started = loaded at game start (also after a later fault: the log drain goes on)

        private static ManualLogSource _log;
        private static Harmony _harmony;
        private static bool _dead, _fatalSeen;
        private static int _abCount, _viewCount;

        private static ManualLogSource L => _log ?? (_log = Redstone.Logs.Get(LogName));

        /// <summary>BepInEx log source "SPT-Redstone RT". Never throws.</summary>
        internal static void Log(string line) { try { L.LogInfo(line); } catch (Exception) { } }

        private void Awake()
        {
            _log = Logger;
            try { StartRt(); }
            catch (Exception e) { Fault("start-up", e); }
        }

        private void StartRt()
        {
            RtDir = Redstone.Plugin.RtDir ?? "";
            if (RtConfig.Enable == null) { Off("its settings were not bound at game start (see the log)"); return; }
            HookSettings();
            // The supported-hardware gate first (Radeon RX 9000 series, RDNA 4; src/Host/Gpu.cs). Nothing is loaded; the host shows the notice.
            string gpu = Redstone.Prereq.RtGpuOff(Redstone.Plugin.GpuCheck());
            if (gpu != null)
            {
                Up = false;
                Log("[start] off: " + gpu + ". The game's own lighting is used");
                Redstone.Plugin.SetStatus(Redstone.Modules.Rt, "off: " + gpu);
                return;
            }
            string idle = Redstone.Prereq.RtIdle(RtConfig.Enable.Value);
            if (idle != null)
            {
                Log("[start] idle: " + idle);
                Redstone.Plugin.SetStatus(Redstone.Modules.Rt, "idle: " + idle);
                return;
            }
            RtMenu.Install(this);   // RT owns the Graphics menu's Lighting / Ray tracing rows whenever Enable was on at game start
            string missing = MissingFiles(RtDir);
            if (missing != null) { Off("files missing in " + RtDir + ": " + missing); return; }
            string agility = AgilityDir(RtDir);   // rt/D3D12: the one Agility folder of RT, FSR 4 and frame generation
            Log("[start] ray tracing: native part " + Path.Combine(RtDir, Files[0]) + "; Agility SDK " + (agility.Length > 0 ? agility : "not found (inbox D3D12)"));
            if (!RtHost.Load(RtDir, agility)) { Off("the native part did not start: " + (string.IsNullOrEmpty(RtHost.StatusText) ? "status " + RtHost.Status : RtHost.StatusText)); return; }
            _harmony = new Harmony(HarmonyId);
            string amb = RtAmbient.Install(_harmony, w => L.LogWarning(w));
            if (amb != null) { Off(amb); return; }
            PrismFix.Install(_harmony, w => L.LogWarning(w)); WeatherLook.Install(_harmony, w => L.LogWarning(w));   // Prism exposure fixes, weather look (never throw)
            RtLamps.Install(_harmony, w => L.LogWarning(w));   // light switch / lever postfixes (lamps follow switches without delay)
            RtScene.InstallReadTrigger(_harmony, w => L.LogWarning(w));   // AmbientLight.RuntimeOptimizePrepare postfix (map loaded: the scene read starts)
            RtReflections.Install(_harmony, w => L.LogWarning(w));   // 1.5.3: CameraManager.SetSSR prefix (SSR blocked while RT is on) + the greyed-out SSR row
            RtSsao.Install(_harmony, w => L.LogWarning(w));          // 1.5.3: CameraManager.SetSSAO postfix (the player's SSAO choice)
            RtGlass.Install(_harmony, w => L.LogWarning(w));         // WindowBreaker.Break postfix (broken panes leave the scene)
            RtHideout.Install(_harmony, w => L.LogWarning(w));       // hideout level / lighting / garbage / hide-show / customization hooks
            // Dynamic light sources: flashlights / weapon / helmet lights, signal flares (each Install never throws)
            RtSrcTactical.Install(_harmony, RtConfig.Enable.ConfigFile, w => L.LogWarning(w));
            RtDirect.Install(_harmony, w => L.LogWarning(w));   // VolumetricLight.SetupSpotLight postfix (beams of ray-traced shadowed lights keep the game's shadow)
            RtShafts.Install(_harmony, w => L.LogWarning(w));   // VolumetricLight.SetupSpotLight / SetupPointLight prefix + postfix (ray-traced light shafts)
            RtSrcFlares.Install(_harmony, RtConfig.Enable.ConfigFile, w => L.LogWarning(w));
            // Dynamic light sources: explosions, muzzle flashes
            RtSrcExplosions.Install(_harmony, w => L.LogWarning(w));   // Effects.EmitGrenade + LightPool.Add postfixes
            RtSrcMuzzle.Install(_harmony, w => L.LogWarning(w));       // MuzzleManager.Shot postfix
            PrismHooks.Install(_harmony, w => L.LogWarning(w));   // the camera stage in Prism's slot (never throws)
            for (int i = 0; i < RtConfig.DenoiserEntries.Length; i++)
                if (RtConfig.DenoiserEntries[i].Value >= 0f) Denoiser(i);
            if (RtConfig.Verbose.Value) RtNative.RtSetLogDetail(1);
            Started = Up = true;
            AbActive = true;
            Redstone.Plugin.SetStatus(Redstone.Modules.Rt, "active (files in " + RtDir + ")");
            Log("[start] ready: GI " + OnOff(RtConfig.Gi.Value) + (RtConfig.Checkerboard.Value ? " (checkerboard)" : " (full resolution)") +
                ", sun shadows " + OnOff(RtConfig.Sun.Value) + ", " + RtConfig.GiRays.Value + " GI ray(s), AO rays " + RtConfig.AoRays.Value + ", bounces " + RtConfig.GiBounces.Value +
                "; A/B " + RtConfig.ToggleKey.Value + ", debug views " + RtConfig.DebugKey.Value);
        }

        private static string OnOff(bool b) => b ? "on" : "off";

        internal static string MissingFiles(string dir)
        {
            string miss = null;
            foreach (string f in Files)
            {
                bool ok;
                try { ok = File.Exists(Path.Combine(dir, f)); } catch (Exception) { ok = false; }
                if (!ok) miss = miss == null ? f : miss + ", " + f;
            }
            return miss;
        }

        /// <summary>rt/D3D12 when it holds D3D12Core.dll (Agility SDK 1.616), or "" (the native side falls back to the inbox D3D12).
        /// The FSR module uses the same folder.</summary>
        internal static string AgilityDir(string rtDir)
        {
            try
            {
                if (string.IsNullOrEmpty(rtDir)) return "";
                string d = Path.GetFullPath(Path.Combine(rtDir, "D3D12"));
                return File.Exists(Path.Combine(d, "D3D12Core.dll")) ? d : "";
            }
            catch (Exception) { return ""; }
        }

        // ------------------------------------------------------------------ per frame
        private void Update()
        {
            if (!Started || _dead) return;
            try
            {
                RtHitch.FrameStart();   // [hitch]: was the previous frame slow, and how much of it was this plugin
                long h = RtHitch.Begin();
                RtPresets.Tick();   // applies parked context settings (a preset picked during a raid) once the raid is over
                RtHitch.End(h, "presets"); h = RtHitch.Begin();
                RtAmbient.Tick();
                RtHitch.End(h, "ambient"); h = RtHitch.Begin();
                RtHost.Tick();
                RtHitch.End(h, "host");
                RtHitch.SampleGpu();   // [stats] GPU window means (acts only on a new stats poll, 4 per second)
                RtCapture.Tick();   // frame capture trigger (hotkey / Test: capture now); nothing unless triggered
                RtTimeline.Tick();  // GPU timeline trigger (Ctrl+F10 / Test: timeline now); nothing unless triggered
                h = RtHitch.Begin(); PrismHooks.Tick(); RtHitch.End(h, "camera");   // camera stage decision + absorbed game stages (also with RT off)
                if (!Up) return;
                if (RtHost.Status >= RtNative.StatusFatalFirst) { NativeFatal(); return; }
                Keys();
                h = RtHitch.Begin();
                RtHideout.ProbeTick();   // hideout probe lines (once per visit) and show / menu / raid transitions
                RtHitch.End(h, "hideout"); h = RtHitch.Begin();
                RtScene.Tick();
                RtHitch.End(h, "scene"); h = RtHitch.Begin();
                RtFrame.Tick();
                RtHitch.End(h, "frame"); h = RtHitch.Begin();
                RtTestWeather.Tick();   // "Test: clear weather" (client-side WeatherDebug override) and "Test: pause ray tracing"
                RtHitch.End(h, "testweather"); h = RtHitch.Begin();
                RtDiag.Tick();
                RtHitch.End(h, "diag");   // [sun] / [stats] lines + the overlay's sun / SH words (log only, never faults RT)
            }
            catch (Exception e)
            {
                if (Faulted) _dead = true;   // a second error (now only the log drain runs): stop all RT updates
                Fault("the per-frame update", e);
            }
        }

        private static void NativeFatal()
        {
            if (_fatalSeen) return;
            _fatalSeen = true;
            Up = false;
            string why = string.IsNullOrEmpty(RtHost.StatusText) ? "native status " + RtHost.Status : RtHost.StatusText;
            Detach();
            L.LogError("[native] " + why + ": ray tracing is off for this session (the game's own lighting is back; FSR 4 is not affected)");
            Redstone.Plugin.SetStatus(Redstone.Modules.Rt, "off: " + why);
            Redstone.Notices.Once("rt.fatal", RtNotices.FatalHere(RtHost.Status));   // the player's notice; the detail is in the log line above
        }

        private static void Keys()
        {
            if (RtHotkey.Pressed(RtConfig.ToggleKey))
            {
                if (!RtConfig.Enable.Value) Redstone.Notices.Once("rt.ab.enable." + (++_abCount), RtNotices.EnableOff);
                else SetActive(!AbActive, "A/B key");
            }
            if (RtHotkey.Pressed(RtConfig.DebugKey))
            {
                int v = (RtConfig.DebugView.Value + 1) % RtConfig.DebugViewCount;
                while (v != 0 && RtConfig.DebugViewNames[v].StartsWith("(", StringComparison.Ordinal)) v = (v + 1) % RtConfig.DebugViewCount;   // views of other builds
                RtConfig.DebugView.Value = v;
                Log("[key] debug view " + v + " (" + RtConfig.DebugViewNames[v] + ")");
                Redstone.Notices.Once("rt.view." + (++_viewCount), "Ray tracing debug view " + v + ": " + RtConfig.DebugViewNames[v]);
            }
        }

        internal static void SetActiveFromTest(bool on) => SetActive(on, "test setting");

        private static void SetActive(bool on, string why)
        {
            if (AbActive == on) return;
            AbActive = on;
            if (on) RtFrame.RequestReset();
            else RtAmbient.Release();   // RtFrame.Tick takes the camera buffers out this frame
            Log("[ab] RT " + (on ? "on" : "off (game lighting, resources kept)") + " (" + why + ")");
            Redstone.Notices.Once("rt.ab." + (++_abCount), on ? "Ray tracing on" : "Ray tracing off (the game's own lighting)");
        }

        // ------------------------------------------------------------------ settings
        private static bool _hooked;

        private static void HookSettings()
        {
            if (_hooked) return;
            _hooked = true;
            RtConfig.Enable.SettingChanged += (_, __) => Guard("Enable change", () =>
            {
                if (!Started)
                {
                    if (RtConfig.Enable.Value)
                        Redstone.Notices.Once("rt.enable.restart", "Ray tracing turns on at the next game start.");
                    return;
                }
                if (Up) SetActive(RtConfig.Enable.Value, "Enable " + OnOff(RtConfig.Enable.Value));
            });
            for (int i = 0; i < RtConfig.DenoiserEntries.Length; i++)
            {
                int k = i;
                RtConfig.DenoiserEntries[i].SettingChanged += (_, __) => Guard("denoiser setting", () => { if (Up && RtHost.Loaded) Denoiser(k); });
            }
            RtConfig.Verbose.SettingChanged += (_, __) => Guard("Verbose change", () => { if (Up && RtHost.Loaded) RtNative.RtSetLogDetail(RtConfig.Verbose.Value ? 1 : 0); });
        }

        private static void Denoiser(int i)
        {
            int key = RtConfig.DenoiserKeys[i];
            float v = RtConfig.DenoiserEntries[i].Value;
            int r = RtNative.RtConfigureDenoiser(key, v < 0f ? -1f : v);
            Log("[denoiser] key " + key + " (" + RtConfig.DenoiserEntries[i].Definition.Key + ") = " + (v < 0f ? "AMD default" : v.ToString("G4")) + (r != 0 ? " -> status " + r : ""));
        }

        private static void Guard(string where, Action a)
        {
            try { a(); }
            catch (Exception e) { Fault(where, e); }
        }

        // ------------------------------------------------------------------ failure policy

        /// <summary>First call: RT off for the session (camera buffers out, ambient restored, one notice); later calls only log.
        /// Never throws.</summary>
        internal static void Fault(string where, Exception e)
        {
            try
            {
                if (Faulted) { L.LogError("[error] again in " + where + " (RT is already off): " + (e != null ? e.Message : "?")); return; }
                Faulted = true;
                Up = false;
                Detach();
                L.LogError("[error] in " + where + ": ray tracing is off for this session (the game's own lighting is back; FSR 4 is not affected): " + e);
                Redstone.Plugin.SetStatus(Redstone.Modules.Rt, "off: error in " + where + " (see BepInEx/LogOutput.log)");
                Redstone.Notices.Once("rt.fault", RtNotices.Error(where));
            }
            catch (Exception) { }
        }

        private static void Off(string why)
        {
            Up = false;
            try { L.LogWarning("[start] not started: " + why + ". The game's own lighting is used"); } catch (Exception) { }
            Redstone.Plugin.SetStatus(Redstone.Modules.Rt, "off: " + why);
            Redstone.Notices.Once("rt.off", why.StartsWith("files missing", StringComparison.Ordinal) ? RtNotices.FilesMissing()
                                         : why.StartsWith("the native part did not start", StringComparison.Ordinal) && RtHost.Status >= RtNative.StatusFatalFirst ? RtNotices.FatalHere(RtHost.Status)
                                         : RtNotices.DidNotStart(why));
        }

        private static void Detach()
        {
            try { RtFrame.Detach(); } catch (Exception x) { try { L.LogError("[error] detach: " + x.Message); } catch (Exception) { } }
            RtAmbient.Release();
        }

        private void OnApplicationQuit()
        {
            if (!RtHost.Loaded) return;
            try { Detach(); RtHost.Issue(RtNative.EventShutdown, IntPtr.Zero); }
            catch (Exception) { }
        }
    }
}
