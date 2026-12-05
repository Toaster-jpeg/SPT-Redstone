// RedstoneFG.Preloader - BepInEx 5 preloader patcher (BepInEx/patchers/RedstoneFG.Preloader.dll) that patches no assembly.
// When "Enable frame generation" is on in BepInEx/config/spt.redstone.cfg, it loads
// BepInEx/plugins/SPT-Redstone/fg/RedstoneFG.dll and calls RfgInstall before Unity creates its D3D11 device and swap chain.
// BepInEx's Doorstop runs patchers during Mono's start-up (mono_jit_init_version), which Unity performs before
// "GfxDevice: creating device client" (the preloader's log lines appear later in Player.log only because BepInEx replays them
// when the chainloader starts). RedstoneFG records whether d3d11.dll was already loaded at that moment, and its log and the
// F12 status report "loaded too late" if so. With the option off nothing is loaded (on by default since 1.5.3). Skipped on Fika headless
// clients (-batchmode / -nographics). RedstoneFG itself refuses graphics cards SPT-Redstone does not support (same rule as
// the plugin's gate, with the plugin's test override passed on; any video memory size since 1.5.3). Licence GPL-3.0 (part of SPT-Redstone).
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Logging;
using Mono.Cecil;

namespace RedstoneFG.Preloader
{
    public static class RedstoneFGPreloader
    {
        public static IEnumerable<string> TargetDLLs { get; } = new string[0];
        public static void Patch(AssemblyDefinition assembly) { }

        // section and key names in spt.redstone.cfg; must match SPT-Redstone's src/FG/FgConfig.cs and src/FSR/FsrSettings.cs
        private const string FgSection = "FSR: 4. Frame Generation", FgKey = "Enable frame generation";
        private const string FsrModuleSection = "FSR: 0. Module", FsrModuleKey = "Load at game start";
        private const string FsrMainSection = "FSR: 1. FSR 4", FsrMainKey = "Enable";
        private const string FsrAdvSection = "FSR: 3. Advanced", AllowOtherKey = "Allow non-AMD graphics cards";
        // infinite depth (FSR: 3. Advanced); missing = the plugin's default (off)
        private const string FsrInfiniteKey = "Infinite depth";
        private const bool FsrInfiniteDefault = false;
        private const int RfgAbi = 2;   // RFG_ABI_VERSION in RedstoneFG.h
        // 1.5.3: video memory is no longer a gate of SPT-Redstone (every RDNA 4 card: RX 9060 XT 8 GB, RX 9070 GRE 12 GB, ...), so
        // RFG_INSTALL_ALLOW_LOW_VRAM is always passed: RedstoneFG.dll's own 16 GB rule (Hooks.cpp kMinVramMB) is switched off without a
        // native rebuild. The old setting "RT: 1. Ray tracing > Allow on cards under 12 GB" is retired and not read.
        private const uint RFG_INSTALL_PROXY = 0x1, RFG_INSTALL_HINT_DEPTH_INFINITE = 0x10, RFG_INSTALL_ALLOW_OTHER_GPU = 0x80, RFG_INSTALL_ALLOW_LOW_VRAM = 0x100;

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
        [DllImport("kernel32", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private delegate int RfgInstallFn(string ffxDir, string agilityDir, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RfgAbiFn();
        private const uint LOAD_WITH_ALTERED_SEARCH_PATH = 0x8;

        public static void Initialize()
        {
            ManualLogSource log = Logger.CreateLogSource("SPT-Redstone FG preloader");
            try
            {
                string cmd = Environment.CommandLine ?? "";
                if (cmd.IndexOf("-batchmode", StringComparison.OrdinalIgnoreCase) >= 0 || cmd.IndexOf("-nographics", StringComparison.OrdinalIgnoreCase) >= 0)
                { log.LogInfo("headless (-batchmode / -nographics): frame generation not loaded"); return; }
                string cfg = Path.Combine(Paths.ConfigPath, "spt.redstone.cfg");
                Dictionary<string, string> v = ReadCfg(cfg);
                bool fg = Bool(v, FgSection, FgKey, true);   // 1.5.3: frame generation is on by default (owner); a new install (no cfg) loads it at once
                bool fsrModule = Bool(v, FsrModuleSection, FsrModuleKey, true), fsr = Bool(v, FsrMainSection, FsrMainKey, true);
                if (!fg) { log.LogInfo("frame generation off in spt.redstone.cfg: not loaded (the game's swap chain is untouched)"); return; }
                if (!fsrModule || !fsr) { log.LogInfo("frame generation on, but the FSR module / FSR 4 is off: not loaded"); return; }
                string fgDir = Path.Combine(Path.Combine(Paths.PluginPath, "SPT-Redstone"), "fg");
                string dll = Path.Combine(fgDir, "RedstoneFG.dll");
                if (!File.Exists(dll)) { log.LogWarning("frame generation on, but " + dll + " is missing"); return; }
                bool d3d11Before = GetModuleHandleW("d3d11.dll") != IntPtr.Zero;
                string agility = FindAgility(Path.Combine(Paths.PluginPath, "SPT-Redstone"));
                IntPtr h = LoadLibraryExW(dll, IntPtr.Zero, LOAD_WITH_ALTERED_SEARCH_PATH);
                if (h == IntPtr.Zero) { log.LogError("LoadLibrary(" + dll + ") failed, error " + Marshal.GetLastWin32Error()); return; }
                var abi = (RfgAbiFn)Marshal.GetDelegateForFunctionPointer(GetProcAddress(h, "RfgGetAbiVersion"), typeof(RfgAbiFn));
                int abiNow = abi();
                if (abiNow != RfgAbi) { log.LogError("RedstoneFG ABI " + abiNow + " (expected " + RfgAbi + "): not installed"); return; }
                var install = (RfgInstallFn)Marshal.GetDelegateForFunctionPointer(GetProcAddress(h, "RfgInstall"), typeof(RfgInstallFn));
                uint flags = RFG_INSTALL_PROXY | (InfiniteDepth(v) ? RFG_INSTALL_HINT_DEPTH_INFINITE : 0) |
                             (Bool(v, FsrAdvSection, AllowOtherKey, false) ? RFG_INSTALL_ALLOW_OTHER_GPU : 0) |
                             RFG_INSTALL_ALLOW_LOW_VRAM;   // 1.5.3: any video memory size (the card family rule stays)
                int ok = install(fgDir, agility, flags);
                log.LogInfo("RedstoneFG " + (ok != 0 ? "installed" : "not installed (see fg/RedstoneFG.log)") + "; d3d11.dll loaded before: " +
                            (d3d11Before ? "yes (too late: the swap chain may already exist)" : "no (early enough)") + "; Agility folder: " + (agility ?? "none (OS D3D12)"));
            }
            catch (Exception e) { log.LogError("frame generation not loaded: " + e); }
        }

        private static string FindAgility(string pluginDir)
        {
            // rt/D3D12 is the one Agility folder of ray tracing, FSR 4 and frame generation; no other folder is searched
            string d = Path.Combine(Path.Combine(pluginDir, "rt"), "D3D12");
            return File.Exists(Path.Combine(d, "D3D12Core.dll")) ? d : null;
        }

        // minimal BepInEx cfg reader: "[Section]" lines and "Key = value" lines (comments start with #)
        private static Dictionary<string, string> ReadCfg(string path)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!File.Exists(path)) return d;
            string section = "";
            foreach (string raw in File.ReadAllLines(path))
            {
                string l = raw.Trim();
                if (l.Length == 0 || l[0] == '#') continue;
                if (l[0] == '[' && l[l.Length - 1] == ']') { section = l.Substring(1, l.Length - 2); continue; }
                int eq = l.IndexOf('=');
                if (eq > 0) d[section + "\n" + l.Substring(0, eq).Trim()] = l.Substring(eq + 1).Trim();
            }
            return d;
        }
        private static bool InfiniteDepth(Dictionary<string, string> v) => Bool(v, FsrAdvSection, FsrInfiniteKey, FsrInfiniteDefault);
        private static bool Bool(Dictionary<string, string> d, string s, string k, bool def)
        {
            string v; return d.TryGetValue(s + "\n" + k, out v) ? string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) : def;
        }
    }
}
