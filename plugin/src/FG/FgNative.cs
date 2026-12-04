// P/Invoke surface of RedstoneFG.dll (RedstoneFG native/include/RedstoneFG.h, ABI 1).
// RedstoneFG.dll is loaded by the preloader patcher (RedstoneFG.Preloader.dll, BepInEx/patchers) before Unity creates its
// D3D11 swap chain. DllImport("RedstoneFG") binds to that already loaded module (same base name); when the patcher did not
// load it (FG off at game start), IsLoaded() is false and nothing here is called.
using System;
using System.Runtime.InteropServices;

namespace Redstone.FG
{
    internal static class FgNative
    {
        private const string DLL = "RedstoneFG";
        public const int AbiVersion = 2;   // RFG_ABI_VERSION

        // options (RfgSetOptions)
        public const uint OPT_ANTILAG2 = 0x0001, OPT_ASYNC = 0x0002, OPT_DEBUG_TEAR_LINES = 0x0004, OPT_DEBUG_RESET = 0x0008,
                          OPT_DEBUG_PACING = 0x0010, OPT_HUD_NONE = 0x0000, OPT_HUD_HUDLESS = 0x0100;
        public const uint OPT_PRESENT_CALLBACK = 0x0020;   // our present callback records the present timestamps; only on while a GPU timeline is recorded
        public const uint OPT_ANTILAG2_DX11 = 0x0040;   // Anti-Lag 2 on the game's own D3D11 pipeline (works without FG and without the proxy)
        // per-frame flags
        public const uint F_RESET = 0x0001, F_DEPTH_INVERTED = 0x0002, F_DEPTH_INFINITE = 0x0004, F_NO_FG = 0x0008, F_HUDLESS_VALID = 0x0010;
        public const int EVENT_HUDLESS_CAPTURE = 64;
        public const int STATUS_FAILED = -1, STATUS_INSTALLED = 1, STATUS_ACTIVE = 2, STATUS_FG_RUNNING = 3;

        [StructLayout(LayoutKind.Sequential)]
        public struct FrameParams   // RfgFrameParams, 128 bytes: AMD's FrameGenerationPrepareV2 names and order
        {
            public uint size, flags;
            public uint renderWidth, renderHeight;
            public float jitterOffsetX, jitterOffsetY, motionVectorScaleX, motionVectorScaleY;
            public float frameTimeDelta, cameraNear, cameraFar, cameraFovAngleVertical, viewSpaceToMetersFactor;
            public uint reserved0;
            public IntPtr depth, motionVectors;
            public float cameraPositionX, cameraPositionY, cameraPositionZ, cameraUpX, cameraUpY, cameraUpZ,
                         cameraRightX, cameraRightY, cameraRightZ, cameraForwardX, cameraForwardY, cameraForwardZ;
            public long inputQpc;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        public struct Stats
        {
            public uint size; public int status; public uint proxies, passthrough;
            public ulong presents, fgFrames, generated, cbReal, cbGenerated, resets, resizes;
            public uint displayWidth, displayHeight, renderWidth, renderHeight;
            public int antiLag2, hookedBeforeD3D11, agility; public uint fgVersion;
            public double lastLatencyMs, avgCopyMs, readyLatencyMs, readySumMs; public ulong readyCount;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string lastError;
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
        public static bool IsLoaded() => GetModuleHandle("RedstoneFG.dll") != IntPtr.Zero;

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)] public static extern int RfgGetAbiVersion();
        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)] public static extern void RfgSetEnabled(int on);
        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)] public static extern void RfgSetOptions(uint opts);
        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)] public static extern int RfgSubmitFrame(ref FrameParams p);
        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr RfgGetRenderEventFunc();
        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)] public static extern void RfgAntiLagUpdate();
        // -1 not tried, 0 not available, 1 available and off, 2 active
        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)] public static extern int RfgAntiLag2Dx11State();
        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)] public static extern void RfgRequestReset();
        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)] public static extern int RfgGetStats(ref Stats s);
        // Oldest queued native log line (UTF-8): its length in bytes, or -1 when the queue is empty.
        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)] public static extern int RfgNextLogLine([Out] byte[] line, int lineSize);
    }
}
