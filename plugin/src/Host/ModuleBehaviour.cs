// Base class of each module's main class. It is a MonoBehaviour that offers the two members a BepInEx plugin would have:
// Config (the shared spt.redstone.cfg) and Logger (a log source with the module's name). The host adds each module as a
// component of the BepInEx manager object.
using System.Collections.Generic;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace Redstone
{
    public abstract class ModuleBehaviour : MonoBehaviour
    {
        /// <summary>The BepInEx log source name of this module.</summary>
        protected abstract string LogSourceName { get; }

        private ManualLogSource _logger;
        protected ManualLogSource Logger => _logger ?? (_logger = Logs.Get(LogSourceName));
        protected ConfigFile Config => Plugin.SharedConfig;
    }

    /// <summary>One BepInEx log source per name for the whole session.</summary>
    internal static class Logs
    {
        private static readonly Dictionary<string, ManualLogSource> sources = new Dictionary<string, ManualLogSource>();
        internal static ManualLogSource Get(string name)
        {
            lock (sources)
            {
                ManualLogSource s;
                if (!sources.TryGetValue(name, out s)) sources[name] = s = BepInEx.Logging.Logger.CreateLogSource(name);
                return s;
            }
        }
    }

    /// <summary>Read by name by BepInEx.ConfigurationManager (F12; 18.x copies every public field whose name matches one of its
    /// SettingEntryBase properties). The F12 layout (DispName, Category, Order, IsAdvanced) is set in one place: F12Menu.Apply.</summary>
    internal sealed class ConfigurationManagerAttributes
    {
        public bool? ReadOnly;
        public int? Order;
        public bool? IsAdvanced;   // shown only with "Show advanced settings" ticked in F12
        public bool? Browsable;    // false = never shown in F12 (retired keys kept bound for older settings files)
        public string DispName;    // name shown in F12 (the cfg key is unchanged)
        public string Category;    // group shown in F12 (the cfg section is unchanged)
    }
}
