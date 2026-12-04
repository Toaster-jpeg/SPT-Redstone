// RtCalibMaps.cs - per-map calibration rows, keyed by the LocationId of the scene being traced (RtScene.Map).
// A map without a row uses the raid defaults (Row.Raid: every factor 1, ambient-based game-match bound).
//   laboratory (The Lab): underground, no sky above the playable space. No sky light at GI hits; the game-match bound is off
//     there (its reference, the game's ambient rebuilt from the SH and indoor mask, is wrong on The Lab: the game's own ambient
//     is near 0 while its SH is bright and its indoor mask is 0); one bounce (the look was calibrated with one bounce). Applied
//     while "Underground maps: no sky light at hits" is on.
//   hideout and suburbs (hideout, the Hideout Siege mod, which runs raids on the same bunker
//     scene as LocationId "Suburbs"): the bunker has no AmbientLight, sky, sun or weather of its own, and the SH globals still hold
//     the previous raid's sky. So: no sky light anywhere (at hits and for rays that leave the scene: SH sent as 0, "Sky light
//     scale" x 0), no sun, the game's own ambient (if any) is kept rather than replaced, no ray-traced reflections (no game
//     cubemap to subtract), and the frame-relative game-match bound (RT_CF_MATCH_FRAME: our light only adds to the game's
//     picture, at most "Game match: brightest" - 1 of it). Bounces follow the preset.
// Pure data and lookups (no Unity calls), so the offline tests can read every row.
using System;
using System.Collections.Generic;
using BepInEx.Configuration;

namespace ToastRT
{
    internal static class RtCalibMaps
    {
        internal const int BoundAmbient = 0, BoundOff = 1, BoundFrame = 2;

        /// One calibration row. Factors multiply the matching settings; flags switch parts of the frame off for that map.
        internal struct Row
        {
            internal string Name;          // the row's key ("" = raid defaults)
            internal float HitSky;         // x "Sky light at hit scale" (RtFrameConstants.gi2.x)
            internal float SkyMiss;        // x "Sky light scale" (gi.w: rays that leave the scene, and the GI fade band)
            internal bool ZeroSh;          // send the SH as 0 (no sky light anywhere, also where the shader reads it directly)
            internal int Bound;            // BoundAmbient / BoundOff / BoundFrame
            internal bool OneBounce;       // force one GI bounce
            internal bool NoSun;           // no sun light (no sun shadows, no sun at GI hits)
            internal bool KeepGameAmbient; // never zero the game's own ambient (our light is added to the full game picture)
            internal bool NoReflections;   // no ray-traced reflections and no specular occlusion
            internal bool Underground;     // the row of "Underground maps: no sky light at hits" (off with that setting)
        }

        internal static readonly Row Raid = new Row { Name = "", HitSky = 1f, SkyMiss = 1f, Bound = BoundAmbient };
        private static readonly Row Lab = new Row { Name = "laboratory", HitSky = 0f, SkyMiss = 1f, Bound = BoundOff, OneBounce = true, Underground = true };
        private static readonly Row Bunker = new Row
        {
            Name = "hideout", HitSky = 0f, SkyMiss = 0f, ZeroSh = true, Bound = BoundFrame, NoSun = true, KeepGameAmbient = true, NoReflections = true,
        };
        private static readonly Dictionary<string, Row> Rows = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase)
        {
            { "laboratory", Lab },                                 // The Lab: underground, no sky
            { "hideout", Bunker },                                 // the hideout (HideoutGameWorld.LocationId)
            { "suburbs", WithName(Bunker, "suburbs") },            // Hideout Siege raids on the bunker scene (SiegeIds.cs)
        };
        private static Row WithName(Row r, string n) { r.Name = n; return r; }

        internal static ConfigEntry<bool> UndergroundNoSky;

        internal static void Bind(ConfigFile c)
        {
            UndergroundNoSky = c.Bind(RtConfig.S2, "Underground maps: no sky light at hits", true, new ConfigDescription(
                "On = no sky light underground (The Lab), as it should be. Leave on.",
                null, new Redstone.ConfigurationManagerAttributes { Order = 47, IsAdvanced = true }));
        }

        /// The row of a map (pure: tests call it with the setting's value). Unknown maps and an empty name: Raid.
        internal static Row RowOf(string map, bool undergroundSetting)
        {
            if (string.IsNullOrEmpty(map) || !Rows.TryGetValue(map, out Row r)) return Raid;
            if (r.Underground && !undergroundSetting) return Raid;
            return r;
        }

        // Current row, cached per map string (reference compare: RtScene.Map changes only at a raid's start / end).
        private static string _map;
        private static bool _setting;
        private static Row _row = Raid;
        internal static Row Current
        {
            get
            {
                string m = RtScene.Map;
                bool s = UndergroundNoSky == null || UndergroundNoSky.Value;
                if (!ReferenceEquals(m, _map) || s != _setting) { _map = m; _setting = s; _row = RowOf(m, s); }
                return _row;
            }
        }

        /// True on The Lab's row (the old meaning of this call: game-match bound off, one bounce).
        internal static bool Underground() => Current.Underground;

        /// Multiplier of "Sky light at hit scale" for the current map (1 = unchanged).
        internal static float HitSkyFactor() => Current.HitSky;
    }
}
