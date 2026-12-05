// The start guard and the prerequisite checks. Pure functions of what is loaded (no Unity or BepInEx calls), so
// test/ModuleTest.cs can run them with fake plugin lists. They never throw.
using System;
using System.Collections.Generic;

namespace Redstone
{
    /// <summary>What the start-up sees: loaded plugins (GUID -> version) and the graphics API.</summary>
    internal sealed class PrereqEnv
    {
        public Dictionary<string, string> Plugins = new Dictionary<string, string>(StringComparer.Ordinal);
        public Func<string, bool> LoadSwitch;  // module id -> "Load at game start" (null = all on)
        public string GraphicsApi;             // SystemInfo.graphicsDeviceType ("Direct3D11", ...); null = unknown (offline tests)

        public bool Has(string guid) => guid != null && Plugins.ContainsKey(guid);
        public string Version(string guid) { string v; return guid != null && Plugins.TryGetValue(guid, out v) ? v : null; }
    }

    internal static class Prereq
    {
        /// Our own older builds that still contain FSR or RT (SPT-Redstone refuses to start next to them: both would patch the same
        /// methods). Other mods on the same methods are found by their Harmony patches instead (Conflicts.cs).
        public const string OldToastGuid = "toast.mods";       // the combined Toast up to 1.2.x (FSR + RT + the client fixes)
        /// Fine alongside: Toast Client Fixes (Tune, Merge, FikaFixes, EuphoriaFix; no FSR, no RT).
        public const string ClientFixesGuid = "toast.clientfixes";
        public const int AmdVendor = 0x1002;

        /// <summary>Why SPT-Redstone does not start at all this session, or null. Never throws.</summary>
        public static string Blocker(PrereqEnv env)
        {
            try
            {
                if (env.Has(OldToastGuid))
                    return "an older build of this mod (Toast " + (env.Version(OldToastGuid) ?? "?") + ", " + OldToastGuid + ") is loaded and also contains FSR 4 and ray tracing. " +
                           "Remove BepInEx/plugins/Toast and restart";
                return null;
            }
            catch (Exception e) { return "start check failed (" + e.GetType().Name + ": " + e.Message + ")"; }
        }

        /// <summary>Why the whole module does not start this session, or null.</summary>
        public static string ModuleSkip(ModuleDef m, PrereqEnv env)
        {
            try
            {
                if (env.LoadSwitch != null && !env.LoadSwitch(m.Id))
                    return "switched off in F12 (Show advanced: '" + (m.Id == Modules.Rt ? "Load ray tracing at game start" : "Load FSR 4 at game start") + "'); takes effect at the next game start";
                switch (m.Id)
                {
                    case Modules.Rt:   // RT needs Unity on DirectX 11 (D3D11 <-> D3D12 interop); in VR it finds no flat-screen camera (RtFrame)
                        if (env.GraphicsApi != null && env.GraphicsApi != "Direct3D11") return "the game runs on " + env.GraphicsApi + ", ray tracing needs DirectX 11";
                        return null;
                    default:
                        return null;
                }
            }
            catch (Exception e) { return "prerequisite check failed (" + e.GetType().Name + ": " + e.Message + ")"; }
        }

        /// <summary>The RT module started but idle (nothing loaded, nothing patched), or null = it runs. enable = RT: 1. Ray tracing > Enable at game start.</summary>
        public static string RtIdle(bool enable) => enable ? null : "Enable is off (RT: 1. Ray tracing > Enable, read at game start)";

        /// <summary>FSR part on this GPU. SPT-Redstone runs only on the supported cards (GpuGate: Radeon RX 9000 series, RDNA 4, any video memory size); on any
        /// other card the FSR part stays idle (no patch, no status line; the game's own FSR 3 and DLSS are untouched), unless a test
        /// setting lets the card through (GpuGate.Decide) or the scripted test client's "Menu test: FSR 4 row without FSR 4" is on. The host shows the one notice (Plugin.GpuAfterStart). null = start.</summary>
        public static string FsrIdle(GpuDecision gpu, bool menuTest)
        {
            if (menuTest || gpu == null || gpu.Run) return null;
            return gpu.Reason ?? "graphics card not supported";
        }

        /// <summary>The RT part on this GPU (same gate as FsrIdle, without the scripted-client exception). null = start.</summary>
        public static string RtGpuOff(GpuDecision gpu) => gpu == null || gpu.Run ? null : (gpu.Reason ?? "graphics card not supported");
    }
}
