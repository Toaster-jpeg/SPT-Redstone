// The supported-hardware gate. SPT-Redstone is for AMD Radeon RX 9000 cards (RDNA 4): RX 9060 XT 8 GB and 16 GB, RX 9060,
// RX 9070 GRE (12 GB), RX 9070, RX 9070 XT, and the Radeon AI PRO R9700 (RDNA 4, 32 GB). On any other card nothing of SPT-Redstone
// runs (no FSR 4, no ray tracing, no frame generation, no Anti-Lag 2), the game's own rendering is used and one notice says why.
// The whole mod is gated, not only ray tracing, because FSR 4 ML upscaling, FSR Ray Regeneration and FSR Frame Generation 4 (ML)
// all need RDNA 4 (AMD FSR SDK 2.4.0 docs: denoising.md section 6, frame-interpolation-ml.md "Limitations"), and one rule is
// simpler to explain and to test than three.
// Detection (main thread, once at start, GpuProbe): the adapter Unity renders on (SystemInfo: PCI vendor id, PCI device id, name,
// dedicated video memory in MB). RDNA 4 = AMD (0x1002) and PCI device 0x7550 (Navi 48: RX 9070 / 9070 XT / 9070 GRE), 0x7551
// (Navi 48: Radeon AI PRO R9700) or 0x7590 (Navi 44: RX 9060 XT / RX 9060) (pci.ids 2026.02.12), or a name "Radeon RX 9nnn" /
// "Radeon AI PRO R9nnn" (a later RDNA 4 device id).
// Video memory (1.5.3, owner spec): no longer a gate. Every RDNA 4 card runs SPT-Redstone. The card's video memory picks its
// ray tracing baseline (VramBaseline; a 16 GB card reports about 16,300 MB, a 12 GB card about 12,270 MB, an 8 GB card about
// 8,180 MB): 11,000 MB and more (12 and 16 GB cards) = Medium, less (8 GB) = Low, 0 = not reported = Medium (owner, 1.5.3 final).
// A NEW settings file starts at that preset, and a card under 16 GB gets a warning (at its own risk) when ray tracing is set
// above its baseline (ToastRT.RtPresets.WarnSmallCard); a 16 GB card is never warned. Nothing is blocked or overridden; the
// raid-start free-memory check (RtScene.Budget.cs) still keeps ray tracing off for a raid on a card under 16 GB (LowVram) where
// it would push the game into shared memory, and says so.
// The driver version is not read (it needs the registry or DXGI COM calls; the plugin avoids the registry, and DXGI's UMD
// version has no published mapping to Adrenalin versions): a supported card whose driver cannot provide ray tracing is told to
// update to Adrenalin 25.12.1 (the first driver with FSR "Redstone", AMD release notes 25.12.1) when the native part reports it.
// Test override (hidden, F12 advanced): "FSR: 3. Advanced > Allow non-AMD graphics cards" lets any card through the family rule.
// The old "RT: 1. Ray tracing > Allow on cards under 12 GB" (the video memory opt-in up to 1.5.2) is retired: still bound so older
// settings files keep their line, never read, hidden in F12.
// Everything in GpuGate is pure (no Unity): test/GpuGateTest.cs runs it with fake cards.
using System;
using System.Globalization;

namespace Redstone
{
    /// <summary>What start-up knows about the graphics card the game renders on.</summary>
    internal sealed class GpuInfo
    {
        public int VendorId, DeviceId, VramMB;   // PCI ids; dedicated video memory in MB (0 = unknown)
        public string Name;                      // "AMD Radeon RX 9070 XT"
        public string Os;                        // SystemInfo.operatingSystem, e.g. "Windows 11  (10.0.26100) 64bit"
    }

    internal enum GpuVerdict { Supported, NotAmd, OlderRadeon, Unknown }

    /// <summary>The gate's answer for this session.</summary>
    internal sealed class GpuDecision
    {
        public bool Run;            // SPT-Redstone's modules may start
        public bool Overridden;     // Run only because a test setting allows this card
        public GpuVerdict Verdict;  // the card as it is (Supported, or why not)
        public string Reason;       // short, for the log / F12 Status ("not supported: ...")
        public string Notice;       // the player's line (null when Supported and not overridden)
    }

    internal static class GpuGate
    {
        public const int AmdVendor = 0x1002;
        /// RDNA 4 PCI device ids (pci.ids 2026.02.12): Navi 48 RX 9070 / 9070 XT / 9070 GRE, Navi 48 Radeon AI PRO R9700, Navi 44 RX 9060 XT / RX 9060.
        public static readonly int[] Rdna4DeviceIds = { 0x7550, 0x7551, 0x7590 };
        /// 16 GB cards report about 16,300 MB, 12 GB cards about 12,270 MB, 8 GB cards about 8,180 MB (SystemInfo.graphicsMemorySize =
        /// DXGI dedicated video memory). Under this = a smaller card: a lower baseline (VramBaseline) and a warning above it.
        public const int MinVramMB = 15000;
        /// 12 GB cards report about 12,270 MB: 11,000 MB and more (under MinVramMB) = the Medium baseline; less = Low (8 GB cards).
        public const int MidVramMB = 11000;
        public const string SupportedCards = "AMD Radeon RX 9000 series (RDNA 4)";
        /// The first AMD driver with FSR "Redstone" (Ray Regeneration, ML frame generation): AMD release notes 25.12.1, 10 Dec 2025.
        public const string MinDriver = "AMD Software: Adrenalin Edition 25.12.1";
        private const int MaxName = 48;

        /// <summary>RDNA 4 (Radeon RX 9000 family) by PCI device id or, for an id not in the list yet, by name.</summary>
        public static bool IsRdna4(GpuInfo g)
        {
            if (g == null || g.VendorId != AmdVendor) return false;
            if (Array.IndexOf(Rdna4DeviceIds, g.DeviceId) >= 0) return true;
            return NameIsRdna4(g.Name);
        }

        /// "Radeon RX 9nnn" or "Radeon AI PRO R9nnn" (not the old "Radeon R9 290" family: those have no "RX" / "AI PRO").
        public static bool NameIsRdna4(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = " " + name.ToUpperInvariant().Replace("(TM)", " ").Replace("(R)", " ") + " ";
            return FourDigits9(n, " RX ") || FourDigits9(n, " AI PRO R");
        }

        private static bool FourDigits9(string n, string prefix)
        {
            int i = n.IndexOf(prefix, StringComparison.Ordinal);
            if (i < 0) return false;
            int p = i + prefix.Length;
            if (p + 4 > n.Length || n[p] != '9') return false;
            for (int k = 1; k < 4; k++) if (!char.IsDigit(n[p + k])) return false;
            return p + 4 == n.Length || !char.IsDigit(n[p + 4]);
        }

        /// <summary>Under 16 GB of dedicated video memory (0 = unknown = not low). Not a gate any more (1.5.3): such a card gets the
        /// "above its baseline at your own risk" warning (VramBaseline) and the raid-start free-memory rule (RtVramRule).</summary>
        public static bool LowVram(int vramMB) => vramMB > 0 && vramMB < MinVramMB;

        /// <summary>The card's ray tracing baseline (1.5.3 owner decision) as a preset index: 1 = Medium (11,000 MB and more: 12 and
        /// 16 GB cards; 0 = not reported), 0 = Low (less: 8 GB cards). A new settings file starts at it; settings above it are warned
        /// about on a card under 16 GB (ToastRT.RtPresets); a 16 GB card is never warned.</summary>
        public static int VramBaseline(int vramMB) => vramMB <= 0 || vramMB >= MidVramMB ? 1 : 0;   // 12 / 16 GB and not reported: Medium; 8 GB: Low

        /// <summary>The card as it is, without any override.</summary>
        public static GpuVerdict Classify(GpuInfo g)
        {
            if (g == null || (g.VendorId == 0 && string.IsNullOrEmpty(g.Name))) return GpuVerdict.Unknown;
            if (g.VendorId != AmdVendor) return GpuVerdict.NotAmd;
            if (!IsRdna4(g)) return GpuVerdict.OlderRadeon;
            return GpuVerdict.Supported;
        }

        /// <summary>The session's decision. allowOtherCards = "Allow non-AMD graphics cards" (family rule). Video memory is not part of
        /// the decision (1.5.3). Never throws.</summary>
        public static GpuDecision Decide(GpuInfo g, bool allowOtherCards)
        {
            var d = new GpuDecision();
            try
            {
                d.Verdict = Classify(g);
                string name = CardName(g);
                switch (d.Verdict)
                {
                    case GpuVerdict.Supported:
                        d.Run = true;
                        d.Reason = "supported (" + name + ", " + Gb(g.VramMB) + (LowVram(g.VramMB) ? " of video memory: ray tracing starts at " + (VramBaseline(g.VramMB) == 1 ? "Medium" : "Low") + ", higher at the player's own risk" : "") + ")";
                        return d;
                    case GpuVerdict.Unknown:
                        d.Run = allowOtherCards;
                        d.Reason = "not supported: the graphics card could not be identified";
                        d.Notice = allowOtherCards ? Overridden(name, "Allow unsupported graphics cards (testing)")
                                 : "SPT-Redstone is off: the graphics card could not be identified. It needs an " + SupportedCards + "." + GameOwn;
                        break;
                    default:   // NotAmd, OlderRadeon
                        d.Run = allowOtherCards;
                        d.Reason = "not supported: " + name + (d.Verdict == GpuVerdict.NotAmd ? " is not an AMD card" : " is not a Radeon RX 9000 card") +
                                   ", SPT-Redstone needs an " + SupportedCards;
                        d.Notice = d.Run ? Overridden(name, "Allow unsupported graphics cards (testing)") : FamilyNotice(name, d.Verdict == GpuVerdict.NotAmd);
                        break;
                }
                d.Overridden = d.Run;
                if (d.Run) d.Reason += " - running anyway (test setting)";
                return d;
            }
            catch (Exception e)
            {
                d.Run = false; d.Verdict = GpuVerdict.Unknown;
                d.Reason = "graphics card check failed (" + e.GetType().Name + ")";
                d.Notice = "SPT-Redstone is off: the graphics card could not be checked. See BepInEx/LogOutput.log." + GameOwn;
                return d;
            }
        }

        private const string GameOwn = " The game's own graphics are used.";

        internal static string FamilyNotice(string name, bool notAmd) =>
            "SPT-Redstone is off: it needs an " + SupportedCards + " graphics card, and the game runs on " + name + "." +
            (notAmd ? " If this PC also has one of those cards, connect the monitor to it." : GameOwn);

        private static string Overridden(string name, string setting) =>
            "SPT-Redstone: " + name + " is not a supported graphics card; it runs only because the test setting '" + setting + "' is on.";

        /// <summary>The card's name for a notice (trimmed, "?" when empty).</summary>
        public static string CardName(GpuInfo g)
        {
            string n = g != null && !string.IsNullOrEmpty(g.Name) ? g.Name.Trim() : "";
            if (n.Length == 0) return g != null && g.VendorId != 0 ? "vendor 0x" + g.VendorId.ToString("X4") : "an unknown graphics card";
            return n.Length > MaxName ? n.Substring(0, MaxName - 3) + "..." : n;
        }

        /// <summary>"16 GB" (rounded to whole GB; reported MB / 1024).</summary>
        public static string Gb(int mb) => mb <= 0 ? "an unknown amount" : Math.Round(mb / 1024.0).ToString("F0", CultureInfo.InvariantCulture) + " GB";

        /// <summary>Windows build from SystemInfo.operatingSystem ("Windows 11  (10.0.26100) 64bit" -> 26100); 0 = unknown.</summary>
        public static int WindowsBuild(string os)
        {
            if (string.IsNullOrEmpty(os)) return 0;
            int i = os.IndexOf("10.0.", StringComparison.Ordinal);
            if (i < 0) return 0;
            int p = i + 5, v = 0, n = 0;
            while (p < os.Length && char.IsDigit(os[p]) && n < 6) { v = v * 10 + (os[p] - '0'); p++; n++; }
            return n == 0 ? 0 : v;
        }

        /// <summary>Windows 10 (build under 22000): AMD lists Windows 11 for Ray Regeneration and ML frame generation. 0 = unknown = false.</summary>
        public static bool Windows10(int build) => build > 0 && build < 22000;

        /// <summary>One log line with everything a support question needs.</summary>
        public static string Describe(GpuInfo g) =>
            g == null ? "no data" : "'" + (g.Name ?? "") + "' vendor 0x" + g.VendorId.ToString("X4") + " device 0x" + g.DeviceId.ToString("X4") + ", " + g.VramMB + " MB video memory, " +
            (IsRdna4(g) ? "RDNA 4" : "not RDNA 4") + ", OS '" + (g.Os ?? "") + "' (build " + WindowsBuild(g.Os) + ")";
    }

    /// <summary>Reads GpuInfo from Unity (main thread, once at start). Never throws.</summary>
    internal static class GpuProbe
    {
        public static GpuInfo Read()
        {
            var g = new GpuInfo();
            try { g.VendorId = UnityEngine.SystemInfo.graphicsDeviceVendorID; } catch (Exception) { }
            try { g.DeviceId = UnityEngine.SystemInfo.graphicsDeviceID; } catch (Exception) { }
            try { g.Name = UnityEngine.SystemInfo.graphicsDeviceName; } catch (Exception) { }
            try { g.VramMB = UnityEngine.SystemInfo.graphicsMemorySize; } catch (Exception) { }
            try { g.Os = UnityEngine.SystemInfo.operatingSystem; } catch (Exception) { }
            return g;
        }
    }
}
