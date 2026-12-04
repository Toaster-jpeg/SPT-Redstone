// Module table: the cfg section prefix of each module in spt.redstone.cfg and its BepInEx log source name.
using System;
using System.Collections.Generic;

namespace Redstone
{
    /// <summary>Section prefixes in spt.redstone.cfg.</summary>
    internal static class Sections
    {
        public const string Fsr = "FSR: ", Rt = "RT: ";
        /// The host's own section of each module (load switch and read-only status).
        public const string ModuleSection = "0. Module";
        /// The host's own sections: the notices, and "Internal" (no key since 1.3; FsrKeyMigration removes its old entry).
        public const string General = "SPT-Redstone: 0. General", Internal = "SPT-Redstone: Internal";
    }

    internal sealed class ModuleDef
    {
        public string Id;             // FSR, RT
        public string Prefix;         // section prefix in spt.redstone.cfg
        public string LogName;        // BepInEx log source
        public string StatusSection => Prefix + Sections.ModuleSection;
    }

    internal static class Modules
    {
        public const string Fsr = "FSR", Rt = "RT";

        /// Start order: FSR first, then RT.
        public static readonly ModuleDef[] All =
        {
            new ModuleDef { Id = Fsr, Prefix = Sections.Fsr, LogName = Redstone.Fsr.Plugin.Name },   // src/FSR/FsrSettings.cs: "1. FSR 4", "2. Display", "3. Advanced", "Internal"
            new ModuleDef { Id = Rt, Prefix = Sections.Rt, LogName = ToastRT.RtModule.LogName },     // src/RT/RtConfig.cs and others: "1. Ray tracing" .. "8. Characters and doors"
        };

        public static ModuleDef Get(string id)
        {
            foreach (ModuleDef m in All) if (m.Id == id) return m;
            throw new ArgumentException("unknown module " + id);
        }
    }
}
