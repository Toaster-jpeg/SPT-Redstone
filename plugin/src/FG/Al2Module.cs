// AMD Anti-Lag 2, independent of frame generation.
// RedstoneFG.dll carries both Anti-Lag 2 paths: the D3D11 one (AMD's driver extension amdxx64.dll, acting on the game's own D3D11
// pipeline; needs no device, no hook and no proxy) and the D3D12 one (on frame generation's presentation device; it tags generated
// frames). This module makes the per-frame call AMD requires "just before the game polls input": first thing in EarlyUpdate
// (Unity's input update runs there), and records that moment for frame generation's latency statistics.
// When frame generation did not load RedstoneFG.dll at game start, this module loads it itself without calling RfgInstall: no
// DXGI hook, no proxy swap chain; only the Anti-Lag 2 exports are used.
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace Redstone.FG
{
    internal static class Al2Config
    {
        public const string Section = Redstone.Sections.Fsr + "5. Anti-Lag 2";
        public static ConfigEntry<bool> Enabled;
        public static ConfigEntry<string> Status;

        public static void Bind(ConfigFile c)
        {
            Enabled = c.Bind(Section, "AMD Anti-Lag 2", Al2Module.DefaultOn, new ConfigDescription(
                "AMD Anti-Lag 2: lowers input delay, so the game reacts faster to your mouse and keys. Helps most when the graphics card " +
                "is the limit; works with or without frame generation (replaces the driver's Anti-Lag while on). Applies at once.",
                null, new Redstone.ConfigurationManagerAttributes { Order = 100 }));
            Status = c.Bind(Section, "Status", "", new ConfigDescription("Written by the mod: what Anti-Lag 2 is doing right now.",
                null, new Redstone.ConfigurationManagerAttributes { Order = 99, IsAdvanced = true, ReadOnly = true }));
            Redstone.F12Menu.Apply(c);   // F12 layout
        }
    }

    public class Al2Module : MonoBehaviour
    {
        // On by default since 1.5.3 (owner decision, every RDNA 4 card; a new settings file only, a saved value is never changed).
        // Before: off, as testing gave no measurable benefit where the driver already inserts no delay; it never costs frames.
        internal const bool DefaultOn = true;

        internal static long InputQpc;           // Stopwatch timestamp (= QueryPerformanceCounter) at the input point
        private static bool _ready;
        internal static bool Ready => _ready;   // the Graphics menu's Anti-Lag 2 row (FSR/FgMenu.cs) is greyed out while false
        private static int _lastState = -2;
        private static float _nextCheck;

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);

        private void Awake()
        {
            if (SystemInfo.graphicsDeviceVendorID != 0x1002) { Al2Config.Status.Value = "not an AMD graphics card: off"; enabled = false; return; }
            if (!FgNative.IsLoaded())
            {
                string dll = Path.Combine(Path.Combine(Redstone.Plugin.PluginDir, "fg"), "RedstoneFG.dll");
                if (!File.Exists(dll) || LoadLibraryExW(dll, IntPtr.Zero, 0x8) == IntPtr.Zero)
                { Al2Config.Status.Value = "fg/RedstoneFG.dll missing: off"; enabled = false; return; }
            }
            if (FgNative.RfgGetAbiVersion() != FgNative.AbiVersion) { Al2Config.Status.Value = "RedstoneFG.dll ABI mismatch: off"; enabled = false; return; }
            InsertInputPoint();
            _ready = true;
        }

        private static void InsertInputPoint()
        {
            PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
            for (int i = 0; i < root.subSystemList.Length; i++)
            {
                if (root.subSystemList[i].type != typeof(EarlyUpdate)) continue;
                var subs = root.subSystemList[i].subSystemList;
                var list = new PlayerLoopSystem[subs.Length + 1];
                list[0] = new PlayerLoopSystem { type = typeof(Al2Module), updateDelegate = InputPoint };
                Array.Copy(subs, 0, list, 1, subs.Length);
                root.subSystemList[i].subSystemList = list;
                PlayerLoop.SetPlayerLoop(root);
                return;
            }
            FgModule.Log?.LogWarning("[Anti-Lag 2] EarlyUpdate not found in the player loop: Anti-Lag 2 not called");
        }

        private static void InputPoint()
        {
            if (!_ready) return;
            if (!FgModule.Active) { try { FgNative.RfgSetOptions(Options()); } catch { } }   // without FG nothing else sets the options
            try { FgNative.RfgAntiLagUpdate(); } catch { _ready = false; }
            InputQpc = Stopwatch.GetTimestamp();
        }

        // the Anti-Lag 2 bits of RfgSetOptions (FgModule ORs them into its own options)
        internal static uint Options() => Al2Config.Enabled != null && Al2Config.Enabled.Value ? FgNative.OPT_ANTILAG2_DX11 : 0u;

        private void Update()
        {
            if (!_ready || Time.realtimeSinceStartup < _nextCheck) return;
            _nextCheck = Time.realtimeSinceStartup + 2f;
            int st = FgNative.RfgAntiLag2Dx11State();
            if (st == _lastState) return;
            _lastState = st;
            Al2Config.Status.Value = st == 2 ? "active" : st == 1 ? "available, off" : st == 0 ? "not available (AMD driver without Anti-Lag 2 for D3D11)" : "waiting for the first frame";
        }
    }
}
