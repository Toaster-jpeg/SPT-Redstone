// RtLampsConfig.cs - settings of section "RT: 6. Lamps": bounce light from the map's lamps and emissive surfaces.
// The entry names must stay exact: the quality presets write them by name.
using BepInEx.Configuration;

namespace ToastRT
{
    internal static class RtLampsConfig
    {
        internal const string S6 = Redstone.Sections.Rt + "6. Lamps";
        internal static ConfigEntry<bool> LampBounce, LampsOnly, RealSwitchState;
        internal static ConfigEntry<int> LampsPerFrame, SamplesPerHit;
        internal static ConfigEntry<float> LampRange, LampStrength, AreaScale, TubeScale, CustomScale, MaxRadiance, IndoorFactor;
        internal static ConfigEntry<float> EmissiveScale;   // emissive surfaces without a lamp

        private static int _order;
        private static ConfigDescription D(string text, AcceptableValueBase range = null) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = _order-- });

        internal static void Bind(ConfigFile c)
        {
            _order = 600;
            LampBounce = c.Bind(S6, "Lamp bounce", true, D("The map's lamps also light up their surroundings with bounce light (their direct light and shadows stay the game's)."));
            LampsPerFrame = c.Bind(S6, "Lamps per frame", 32, D("How many of the nearest, strongest lamps add bounce light at a time. More = better-lit interiors, a little more cost. Set by the Quality preset.", new AcceptableValueRange<int>(16, 128)));
            SamplesPerHit = c.Bind(S6, "Lamp samples per hit", 1, D("Shadow rays per lamp test. 2 = slightly less grain from lamp light, more cost.", new AcceptableValueRange<int>(1, 2)));
            LampRange = c.Bind(S6, "Lamp range (m)", 60f, D("Lamps further away than this add no bounce light. Set by the Quality preset.", new AcceptableValueRange<float>(20f, 120f)));
            LampStrength = c.Bind(S6, "Lamp strength", 1f, D("Brightness of the lamps' bounce light (1 = matched to the game).", new AcceptableValueRange<float>(0f, 4f)));
            AreaScale = c.Bind(S6, "Area light scale", 1f, D("Brightness of the bounce light from panel-shaped lamps. Leave as is.", new AcceptableValueRange<float>(0f, 10f)));
            TubeScale = c.Bind(S6, "Tube light scale", 1f, D("Brightness of the bounce light from tube lamps. Leave as is.", new AcceptableValueRange<float>(0f, 10f)));
            CustomScale = c.Bind(S6, "Custom light scale", 1f, D("Brightness of the bounce light from the game's special lamps. Leave as is.", new AcceptableValueRange<float>(0f, 10f)));
            MaxRadiance = c.Bind(S6, "Lamp max radiance", 8f, D("Limits very bright lamp light to stop flickering bright dots. Leave as is.", new AcceptableValueRange<float>(1f, 100f)));
            IndoorFactor = c.Bind(S6, "Indoor factor", 1f, D("How much the sky light is dimmed indoors (0 = not at all, 1 = as the game does it). Lower = brighter interiors.", new AcceptableValueRange<float>(0f, 1f)));
            EmissiveScale = c.Bind(S6, "Emissive light scale", 1f, D("Bounce light from glowing signs, screens and bulbs that have no lamp of their own (0 = off).", new AcceptableValueRange<float>(0f, 10f)));
            // default on; RtLamps.RealSwitchState reads it
            RealSwitchState = c.Bind(S6, "Lamps follow their real switch state", true, D("Lamps the game hides for speed (by zone, distance or line of sight) " +
                "still light the room with ray tracing when their switch is on. Off = such lamps count as switched off. Leave on."));
            LampsOnly = c.Bind(S6, "Debug: lamps only", false, D("Troubleshooting: the bounce light shows only lamp light (no sky, no sun)."));
            Bind14(c);
        }

        // ---- 1.4: the missing light sources. Each one needs "Dynamic lights" (bounce, like the lamps) and
        //      applies live. "Tracers as light" is a preset row (Low off, Medium / High / Max on: all the new
        //      settings on; Low stays off, it is the cheapest preset and tracers cost up to 0.1 ms in a firefight); the rest are
        //      not preset rows and on by default (the area-light replacement too since 1.4).
        internal static ConfigEntry<bool> Fires, Vehicles, Rockets, DistantFlashes, IrUnderNv, MoreGlow, Tracers, AreaReplace;

        private static void Bind14(ConfigFile c)
        {
            int o = 547;
            ConfigDescription E(string text) => new ConfigDescription(text, null, new Redstone.ConfigurationManagerAttributes { Order = o-- });
            Fires = c.Bind(S6, "Fires, candles and gas lamps", true, E("Fires, candles, gas lamps and garlands that the raid-start lamp list missed " +
                "(switched on later, or appearing during the raid) light up their surroundings too."));
            Vehicles = c.Bind(S6, "Vehicle and plane lights", true, E("The lights of the BTR and the airdrop plane, which arrive during the raid, add bounce light."));
            Rockets = c.Bind(S6, "Rocket explosions", true, E("Rocket launcher hits light up their surroundings for a moment (the game itself gives them no light)."));
            DistantFlashes = c.Bind(S6, "Distant shooter flashes", true, E("Shooters more than 20 m away and out of view still light their surroundings " +
                "for a moment when they fire (the game draws no muzzle light for them). Needs \"Muzzle flashes in bounce\"."));
            IrUnderNv = c.Bind(S6, "IR lights under night vision", true, E("While your night vision is on, infrared illuminators (yours and others') add " +
                "bounce light, as the game shows them only through night vision. Needs \"Flashlights in bounce\"."));
            MoreGlow = c.Bind(S6, "More glowing shaders", true, E("Glitching screens, light decals and lit fake-interior windows at night " +
                "count as glowing surfaces too (applies from the next raid). Off = the 1.3 set of glowing surfaces."));
            Tracers = c.Bind(S6, "Tracers as light", true, E("Tracer rounds light up what they fly past. Can add a little grain at night. " +
                "Set by the Quality preset: on from Medium up, off at Low."));
            AreaReplace = c.Bind(S6, "Area lights: replace the panel shadow maps", true, E("The Lab's ceiling panels that render their own " +
                "shadow map get ray-traced shadows instead, and the game stops rendering that shadow map. Needs \"Area-light shadows\" (the Quality preset's panels; " +
                "none at Low). Off = the game keeps rendering them (as in 1.3). On in every Quality preset."));
        }
    }
}
