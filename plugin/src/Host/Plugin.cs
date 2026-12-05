// SPT-Redstone - "FSR 4 Redstone" for SPT 4.1.6 / Fika 2.4.6 (EFT 0.16.9.5, Unity 2022.3 Mono, DX11), for AMD Radeon RX 9000
// cards. One BepInEx plugin with two modules:
//   FSR  AMD FSR 4 upscaling (src/FSR, native side in rt/ToastRT.dll)
//   RT   ray-traced lighting denoised by AMD FSR Ray Regeneration (src/RT; native part ToastRT.dll in SPT-Redstone/rt)
// This host only (1) refuses to start next to an older build of this mod that still contains FSR or RT (Prereq.Blocker),
// (2) checks each module's prerequisites (Prereq.cs), (3) starts FSR, then RT, each in its own try/catch as a component of this
// GameObject, and (4) on the first frame looks for other mods that patch the same game methods (Conflicts.cs).
// Log sources: "SPT-Redstone FSR", "SPT-Redstone RT", "SPT-Redstone FG".
// Settings: BepInEx/config/spt.redstone.cfg, one F12 entry "SPT-Redstone"; sections "FSR: ..." and "RT: ..." (plus
// "SPT-Redstone: 0. General" for the notices).
// Files: BepInEx/plugins/SPT-Redstone/{SPT-Redstone.dll, rt/, fg/}.
// Licence: GPL-3.0 (LICENSE; the AMD and Microsoft runtime files are listed in THIRD-PARTY-NOTICES.md).
using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;

namespace Redstone
{
    [BepInPlugin(Guid, Name, Version)]
    // Soft dependencies only for load order: our own older builds that still contain FSR or RT are loaded first when installed,
    // so the start guard sees them (Prereq.Blocker).
    [BepInDependency(Prereq.OldToastGuid, BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "spt.redstone", Name = "SPT-Redstone", Version = "1.5.4";
        /// The version as shown to players (overlay header, log banner, capture.json).
        public const string DisplayVersion = Version;   // 1.5.4 = 1.5.3 + game SSR blocked while RT is on (scope darkening fix); 1.5.3 = 1.5.2 + GPU2 (every RX 9000 card, per-card baseline) + RAINSTAB; 1.5.2 = 1.5.1 + SUNSHADE + BUSHSUN + batch 19 (shadow edges off, real sun shading on, scope thermal fix); BepInPlugin keeps the plain version

        internal static ConfigFile SharedConfig;
        internal static ManualLogSource Log;
        internal static PrereqEnv Env = new PrereqEnv();
        internal static string PluginDir = "", FsrDir = "", RtDir = "";
        /// non-null = SPT-Redstone refused to start this session (Prereq.Blocker): nothing is bound, patched or drawn but this notice.
        internal static string Blocked;
        /// The graphics card the game renders on (read once at start; src/Host/Gpu.cs). Never null after Awake.
        internal static GpuInfo Gpu = new GpuInfo();
        private static readonly Dictionary<string, ConfigEntry<string>> status = new Dictionary<string, ConfigEntry<string>>();
        private static readonly Dictionary<string, string> statusText = new Dictionary<string, string>(), startWord = new Dictionary<string, string>();   // for the start-up summary
        private static readonly Dictionary<string, ConfigEntry<bool>> load = new Dictionary<string, ConfigEntry<bool>>();

        private void Awake()
        {
            Log = Logger;
            SharedConfig = Config;
            Logger.LogInfo(Name + " " + DisplayVersion + " loading: modules FSR (AMD FSR 4 upscaling and frame generation) and RT (ray tracing with " +
                           "AMD FSR Ray Regeneration); settings in BepInEx/config/" + Guid + ".cfg");
            try { CollectEnv(); }
            catch (Exception e) { Logger.LogError("[start] could not read the loaded plugins (" + e.GetType().Name + ": " + e.Message + "): modules start without prerequisite data"); }

            Blocked = Prereq.Blocker(Env);
            if (Blocked != null)
            {
                // refuse: one log line + one notice; no setting bound (the cfg stays as it is), no patch, no module
                Logger.LogError("[guard] " + Name + " does not start this session: " + Blocked);
                Notices.Init(Config, gameObject, bindSettings: false);
                Notices.Once("guard", Name + " is off: " + Blocked);
                return;
            }

            try { BindHost(); }
            catch (Exception e) { Logger.LogError("[config] module switches could not be bound (every module starts): " + e); }
            BindRt();   // before the modules start; never throws
            Notices.Init(Config, gameObject);   // one-time on-screen notices + their settings (Notices.cs); never throws

            var summary = new List<string>();
            foreach (ModuleDef m in Modules.All)
            {
                string w = StartModule(m);
                startWord[m.Id] = w;
                summary.Add(m.Id + " " + w);
            }
            Logger.LogInfo(Name + " " + DisplayVersion + " ready: " + string.Join("; ", summary.ToArray()));
            GpuAfterStart();   // the one notice on a card SPT-Redstone does not support, or the start-up summary (never throws)
            try { gameObject.AddComponent<OverlayBehaviour>(); } catch (Exception e) { Logger.LogError("[overlay] not started (the modules are not affected): " + e); }
            try { Logger.LogInfo("[config] F12 menu: " + F12Menu.Apply(Config) + " settings laid out (" + F12Menu.VisibleCount(Config) + " shown, the rest under 'Show advanced')"); }
            catch (Exception e) { Logger.LogError("[config] F12 layout failed (every setting stays as bound): " + e); }
            Conflicts.Check();   // other mods on the same game methods (runs on the first frame, when every plugin is loaded; never throws)
        }

        private void CollectEnv()
        {
            PluginDir = Path.GetDirectoryName(Info.Location);
            foreach (var kv in Chainloader.PluginInfos)
                if (kv.Value != null && kv.Value.Metadata != null) Env.Plugins[kv.Key] = kv.Value.Metadata.Version != null ? kv.Value.Metadata.Version.ToString() : "unknown";
            FsrDir = DataDirs.Fsr(PluginDir);
            RtDir = DataDirs.Rt(PluginDir);
            try { Env.GraphicsApi = UnityEngine.SystemInfo.graphicsDeviceType.ToString(); } catch (Exception) { Env.GraphicsApi = null; }   // RT prerequisite (DirectX 11)
            Gpu = GpuProbe.Read();   // never throws
            Logger.LogInfo("[gpu] " + GpuGate.Describe(Gpu));
            Env.LoadSwitch = id => { ConfigEntry<bool> e; return !load.TryGetValue(id, out e) || e.Value; };
            Logger.LogInfo("[start] folders: fsr " + FsrDir + "; rt " + RtDir);
        }

        private void BindHost() => BindModuleSwitches(Config);

        /// <summary>The two rows of each module's "0. Module" section (static: the offline F12 test binds them too).</summary>
        internal static void BindModuleSwitches(ConfigFile cfg)
        {
            foreach (ModuleDef m in Modules.All)
            {
                // off = nothing of the module is patched or runs at the next game start (its settings stay)
                load[m.Id] = cfg.Bind(m.StatusSection, "Load at game start", true, new ConfigDescription(
                    "Off = this part of the mod is not loaded at all from the next game start (its settings are kept). " +
                    "Only for troubleshooting; restart the game after a change.",
                    null, new ConfigurationManagerAttributes { Order = 100 }));
                status[m.Id] = cfg.Bind(m.StatusSection, "Status", "", new ConfigDescription(
                    "Written by the mod at every game start: 'active', or why this part is not running.", null,
                    new ConfigurationManagerAttributes { ReadOnly = true, Order = 90 }));
            }
        }

        /// <summary>Binds the RT settings before any module starts. Never throws (on an error RT does not start).</summary>
        private void BindRt()
        {
            try { ToastRT.RtConfig.Bind(Config); }
            catch (Exception e) { Logger.LogError("[config] RT settings could not be bound (RT does not start): " + e); }
        }

        private static string Plain(string id) => id == Modules.Rt ? "ray tracing" : id == Modules.Fsr ? "FSR 4" : id;

        /// <summary>Starts one module; never throws. Returns its status word for the summary line.</summary>
        private string StartModule(ModuleDef m)
        {
            ManualLogSource log = Logs.Get(m.LogName);
            string skip = Prereq.ModuleSkip(m, Env);
            if (skip != null)
            {
                log.LogInfo("[" + Name + "] module " + m.Id + " skipped: " + skip);
                SetStatus(m.Id, "skipped: " + skip);
                bool offByPlayer = Env.LoadSwitch != null && !Env.LoadSwitch(m.Id);   // the player's own "Load at game start" off = on purpose: no notice
                if (!offByPlayer) Notices.Once("skip:" + m.Id, Name + ": " + Plain(m.Id) + " is off: " + skip + ".");
                return "skipped";
            }
            try
            {
                SetStatus(m.Id, "active");
                switch (m.Id)
                {
                    case Modules.Fsr: gameObject.AddComponent<Redstone.Fsr.Plugin>(); break;
                    case Modules.Rt: gameObject.AddComponent<ToastRT.RtModule>(); break;
                }
                return status.ContainsKey(m.Id) && status[m.Id].Value.StartsWith("idle", StringComparison.Ordinal) ? "idle" : "active";
            }
            catch (Exception e)
            {
                log.LogError("[" + Name + "] module " + m.Id + " start-up failed (the other module is not affected): " + e);
                SetStatus(m.Id, "failed at start: " + e.GetType().Name + ": " + e.Message);
                Notices.Once("fail:" + m.Id, Name + ": " + Plain(m.Id) + " failed to start; see BepInEx/LogOutput.log.");
                return "FAILED";
            }
        }

        internal static void SetStatus(string id, string text)
        {
            try { statusText[id] = text; ConfigEntry<string> e; if (status.TryGetValue(id, out e)) e.Value = text; } catch (Exception) { }
        }

        // ---------------------------------------------------------------- supported-hardware gate + start-up summary
        /// <summary>The gate for this session with the test override as it is now: FSR: 3. Advanced > Allow non-AMD graphics cards
        /// (any card family). Video memory is not a gate since 1.5.3 (the retired "Allow on cards under 12 GB" is not read). Never throws.</summary>
        internal static GpuDecision GpuCheck()
        {
            bool other = false;
            try { other = Redstone.Fsr.FsrSettings.AllowNonAmd != null && Redstone.Fsr.FsrSettings.AllowNonAmd.Value; } catch (Exception) { }
            return GpuGate.Decide(Gpu, other);
        }

        /// <summary>The module's start word ("active", "idle", "skipped", "FAILED"), or null.</summary>
        internal static string StartWord(string id) { string w; return startWord.TryGetValue(id, out w) ? w : null; }
        /// <summary>The module's last status text (as in F12 Status), or null.</summary>
        internal static string StatusText(string id) { string w; return statusText.TryGetValue(id, out w) ? w : null; }
        /// <summary>The player switched the module off himself (Load at game start).</summary>
        internal static bool OffByPlayer(string id) { try { return Env.LoadSwitch != null && !Env.LoadSwitch(id); } catch (Exception) { return false; } }

        private void GpuAfterStart()
        {
            try
            {
                GpuDecision d = GpuCheck();
                Logger.LogInfo("[gpu] " + d.Reason);
                if (!d.Run)
                {
                    Notices.Once("gpu", d.Notice);
                    FgOffOnUnsupportedCard();
                    return;   // everything is off: the notice above is the whole message
                }
                if (d.Overridden) Notices.Once("gpu", d.Notice);
                gameObject.AddComponent<StartupReport>();
            }
            catch (Exception e) { Logger.LogError("[gpu] after-start check failed (nothing else is affected): " + e.Message); }
        }

        /// <summary>On a card that cannot run it, frame generation must not take over the swap chain at the next start either: the
        /// preloader (BepInEx/patchers/RedstoneFG.Preloader.dll) reads "Enable frame generation" before any plugin, so it is written
        /// off here (logged). If RedstoneFG.dll was already loaded this session, generation stays off (FgModule never ran).</summary>
        private void FgOffOnUnsupportedCard()
        {
            try
            {
                if (FG.FgConfig.Enabled == null) FG.FgConfig.Bind(Config);
                if (FG.FgConfig.Enabled != null && FG.FgConfig.Enabled.Value)
                {
                    FG.FgConfig.Enabled.Value = false;
                    Logger.LogWarning("[gpu] frame generation switched off in " + Guid + ".cfg: this graphics card cannot run it (it would take over the game's display at the next start)");
                }
                if (FG.FgNative.IsLoaded()) { FG.FgNative.RfgSetEnabled(0); Logger.LogInfo("[gpu] RedstoneFG.dll was loaded at game start: generation stays off this session"); }
            }
            catch (Exception e) { Logger.LogWarning("[gpu] frame generation setting not changed: " + e.Message); }
        }
    }

    /// <summary>The plugin's own data folders (no fallback to the old plugins' folders: SPT-Redstone is installed with its files).</summary>
    internal static class DataDirs
    {
        /// <summary>SPT-Redstone/fsr: used by 1.0-1.2 only. Since 1.3 everything FSR 4 needs is in rt/; the FSR start-up logs one line
        /// when this folder is still there (it can be deleted).</summary>
        internal static string Fsr(string pluginDir) => Path.Combine(pluginDir ?? "", "fsr");

        /// <summary>The native folder of RT and FSR 4 (ToastRT.dll, AMD's FidelityFX loader, denoiser and upscaler, D3D12/): SPT-Redstone/rt.</summary>
        internal static string Rt(string pluginDir) => Path.Combine(pluginDir ?? "", "rt");
    }
}
