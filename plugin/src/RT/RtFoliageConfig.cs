// RtFoliageConfig.cs - settings of the config section "RT: 7. Foliage": whether and how leaves take part in the rays.
using BepInEx.Configuration;

namespace ToastRT
{
    internal static class RtFoliageConfig
    {
        internal const string S7 = Redstone.Sections.Rt + "7. Foliage";
        internal static ConfigEntry<int> FoliageInRays, FoliageLod, OpacitySource, LeafRayTest;
        internal static ConfigEntry<bool> LeavesInSunShadows, TerrainTrees;
        internal static ConfigEntry<float> LeafOpacityScale, LeafDistance, GiLeafRange;

        private static int _order;
        private static ConfigDescription D(string text, AcceptableValueBase range = null) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = _order-- });

        internal static void Bind(ConfigFile c)
        {
            _order = 500;
            FoliageInRays = c.Bind(S7, "Foliage in rays", 1, D("Whether leaves block light in ray tracing: 0 = no (cheapest), 1 = for bounce light and corner shading, 2 = also for sun and lamp light that bounces. Forests cost more with leaves. Set by the Quality preset.", new AcceptableValueRange<int>(0, 2)));
            LeavesInSunShadows = c.Bind(S7, "Leaves in sun shadows", false, D("Leaves also cast ray-traced sun shadows. Not needed normally: the game already draws moving leaf shadows."));
            TerrainTrees = c.Bind(S7, "Terrain trees", true, D("No longer used. Kept so older settings files still load."));
            LeafOpacityScale = c.Bind(S7, "Leaf opacity scale", 1f, D("How much light leaves block (1 = as dense as they look).", new AcceptableValueRange<float>(0f, 2f)));
            // Foliage cost is mostly ray time through leaf triangles, not memory.
            FoliageLod = c.Bind(S7, "Foliage LOD", 1, D("Detail of trees and bushes in ray tracing: 0 = full detail, 1 = simpler models (cheaper in forests, looks the same). Applies from the next raid.", new AcceptableValueRange<int>(0, 1)));
            LeafDistance = c.Bind(S7, "Leaf distance (m)", 0f, D("Leaves further away than this are ignored by ray tracing (0 = no limit). Saves time in forests.", new AcceptableValueRange<float>(0f, 500f)));
            GiLeafRange = c.Bind(S7, "GI leaf range (m)", 20f, D("Bounce light is blocked only by leaves within this distance (0 = any distance). Shorter = cheaper in forests. Set by the Quality preset.", new AcceptableValueRange<float>(0f, 500f)));
            LeafRayTest = c.Bind(S7, "Leaf ray test", 0, D("For testing only. Leave at 0.", new AcceptableValueRange<int>(0, 65535)));
            OpacitySource = c.Bind(S7, "Leaf opacity source", 0, D("For testing only. Leave at 0.", new AcceptableValueRange<int>(0, 2)));
        }
    }
}
