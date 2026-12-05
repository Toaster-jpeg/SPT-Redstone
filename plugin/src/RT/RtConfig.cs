// The settings of the ray tracing module: spt.redstone.cfg sections "RT: 1. Ray tracing" .. "RT: 5. Debug" (the host adds
// "RT: 0. Module" with Load at game start and Status), and the Bind calls of the other RT setting groups. Bound by the host
// (Redstone.Plugin.Awake) before the modules start. Every knob of RtFrameConstants (ToastRT.h), every RT_FF_* / RT_CF_*
// switch and every RtConfigureDenoiser key is a setting. Settings are read live every frame (RtFrame fills RtFrameParams from
// them) unless the description says "next raid" or "game start".
// Pure BepInEx (no Unity calls), so the offline module test can bind it together with the other modules' settings.
using BepInEx.Configuration;
using UnityEngine;

namespace ToastRT
{
    internal static class RtConfig
    {
        internal const string S1 = Redstone.Sections.Rt + "1. Ray tracing", S2 = Redstone.Sections.Rt + "2. Quality", S3 = Redstone.Sections.Rt + "3. Sun",
                              S4 = Redstone.Sections.Rt + "4. Denoiser", S5 = Redstone.Sections.Rt + "5. Debug";

        internal static ConfigEntry<bool> SunSkipsCullingLayer, Enable, Checkerboard, Sun, Gi, SunAtHit, NoDenoiser, SelfCheck, RrDebug, RrValidation, MvFlipY, DepthSign,
                                          JitterFlipX, JitterFlipY, Verbose, TestClearWeather, TestForceRain, TestPause, Paused;
        internal static ConfigEntry<string> LastRenderSize;
        internal static ConfigEntry<int> GiRays, AoRays, GiBounces, DebugView, SunApplyMode, VramGuard /*0 warn, 1 refuse*/;
        internal static ConfigEntry<float> GiStrength, AoRadius, AoStrength, SkyScale, HitSkyScale, GiMaxDistance, FadeWidth, MaxRadiance,
                                           GiMaxRay, SunMaxRay, NormalBias, BiasPerMeter, RayTMin, SunAngularRadiusDeg, SunAtHitScale,
                                           SunShadowStrength, UseMaterialOcclusion /*0/1*/, MinObjectSize, TerrainStep,
                                           RrDisocclusion, RrStabilityBias, RrNormalStrength, RrKernelRelaxation, RrMaxRadiance, RrClipStdK; // < 0 = AMD default
        internal static ConfigEntry<KeyboardShortcut> ToggleKey, DebugKey;

        /// <summary>RtConfigureDenoiser key (FFX_API_CONFIGURE_DENOISER_KEY_*, ffx_denoiser.h) of each Rr* setting, in DenoiserEntries order.</summary>
        internal static readonly int[] DenoiserKeys = { 6, 2, 1, 5, 3, 4 };
        internal static ConfigEntry<float>[] DenoiserEntries = new ConfigEntry<float>[0];

        internal const int DebugViewCount = 44;   // 1.5: 39 -> 44 (39-42 MatView.hlsli material views, 43 sun re-light). RT_DEBUG_OFF .. 38 (Bindings.hlsli; = RtNative.DebugViewCount14); 18 = RT_DEBUG_DIRECT, 20..22 = the stochastic light-shadow tier (Lights.hlsli),
                                                  // 23 = RT_DEBUG_SHAFTS, 24 / 28 / 29 = area-light shadows; 1.3: 30 / 31 sun shafts,
                                                  // 32 / 33 glowing surfaces (34 reserved, unused: the dropped GI bounce budget); 1.4: 35 clouds, 36 hit gloss,
                                                  // 37 stencil mask, 38 character motion; names in brackets = not
                                                  // used by this build (the debug key skips them). Each 1.3 feature replaces only its own placeholders.
        internal static readonly string[] DebugViewNames =
        {
            "off", "GI added", "GI denoised", "GI noisy", "AO denoised", "AO noisy", "sun denoised", "sun noisy (hit distance)",
            "normals", "depth", "motion vectors", "RR debug view (needs RR debug on)", "albedo", "indoor factor", "GI lamps only",
            "reflection change (red removed, green added)", "reflection denoised", "reflection noisy",
            "light shadows (what ray-traced flashlight shadows take away)", "specular occlusion (white = unchanged)",
            "lamp shadows (what shadows from all lamps take away)", "lamp shadow fraction (raw)", "lamp shadow fraction (filtered)",
            "light shafts (ray-traced, x 4)", "area-light shadows (what they take away, x4)", "(not used in this build)", "(not used in this build)",
            "(not used in this build)", "area-light panels' own light (unshadowed)", "area-light shadow fraction (red = no value yet)",
            "sun shafts only (x 8)", "sun shaft visibility along the ray (grey)",   // 30 / 31: sun shafts (1.3)
            "glow light added (x 4)", "emission seen by rays",   // 32 / 33: glowing surfaces (RtGlow)
            "(not used in this build)",   // 34: reserved (the dropped GI bounce budget)
            "cloud shadow at the surface (cookie)", "hit gloss (colour = F0, grey = smoothness)", "first-person / character mask (stencil)",
            "character motion from ray tracing (x 10)",   // 35-38 (1.4: clouds / spec / stencil / skin motion)
            "material albedo range (blue too dark, red too bright, yellow too saturated, grey ok)",                     // 39 (1.5)
            "material F0 range (blue below dielectric, green dielectric, yellow between, red metal, grey none)",        // 40 (1.5)
            "material smoothness (blue rough, cyan, green, yellow, orange glossy, magenta clamped 1.0)",                // 41 (1.5)
            "material class (grey prop, brown terrain, greens trees / grass, blue water, orange character, cyan glass)", // 42 (1.5)
            "sun detail (red darker, green brighter x 4; blue leaf glow x 4)",                                        // 43 (1.5)
        };

        private static int _order;
        private static ConfigDescription D(string text, AcceptableValueBase range = null) =>
            new ConfigDescription(text, range, new Redstone.ConfigurationManagerAttributes { Order = _order-- });

        /// <summary>Binds every RT setting (idempotent: BepInEx returns the bound entry on a second call). Throws only what Bind throws.</summary>
        internal static void Bind(ConfigFile c)
        {
            RtSettingsRename.Run(c);   // first: values saved under the 1.5 development-build names move to their 1.5.0 names
            _order = 1000;
            // ---- 1. Ray tracing
            // The descriptions are player-facing; visible / advanced rows, F12 names and groups are set in Redstone.F12Menu.
            // Technical notes are kept as comments next to each setting.
            Enable = c.Bind(S1, "Enable", true, D(
                "Ray-traced lighting: light bounces off walls and floors, corners get soft shading and the sun casts sharper, longer " +
                "shadows. Needs an AMD Radeon RX 9000 series card. Costs about 3.5-6 ms per frame (fewer frames) depending on the " +
                "Quality preset. Turning it on applies at the next game start; turning it off applies at once. Same as the Graphics menu's Ray tracing row."));
            // GI + AO = indirect light + ambient occlusion in place of the game's flat sky ambient; most of the RT cost.
            Gi = c.Bind(S1, "Indirect light (GI + AO)", true, D("Bounce light and soft corner shading, the main part of ray tracing (and most of its cost). Off = only ray-traced sun shadows remain."));
            Sun = c.Bind(S1, "Sun shadows", true, D("Ray-traced sun shadows on top of the game's own: sharper and reaching further. Small cost."));
            GiStrength = c.Bind(S1, "GI strength", 1.0f, D("Brightness of the bounce light. 1 = matched to the game's own lighting; higher = brighter rooms and shade. No cost.", new AcceptableValueRange<float>(0f, 4f)));
            AoStrength = c.Bind(S1, "AO strength", 1.0f, D("How dark corners and contact areas get (0 = no ray-traced corner shading, 1 = full). Used while the game's SSAO is off. No cost.", new AcceptableValueRange<float>(0f, 1f)));
            // Retired (1.3.0): the game's HBAO is an image effect after the lighting, not a command buffer, so there is nothing to
            // order against. Still bound so older settings files keep the line; hidden in F12 (F12Menu.Hidden). Read by nothing.
            c.Bind(S1, "GI before HBAO", true, D(
                "No longer used. Kept so older settings files still load."));
            VramGuard = c.Bind(S1, "VRAM guard", 0, D(
                "What happens when a raid starts and video memory looks too full for ray tracing: 0 = warn and use it anyway, " +
                "1 = no ray tracing in that raid. Applies from the next raid.", new AcceptableValueRange<int>(0, 1)));
            // The ray-traced scene and the denoiser stay loaded (the Graphics menu's Lighting: Off).
            Paused = c.Bind(S1, "Paused", false, D(
                "On = ray tracing is paused and you see the game's own lighting; it stays loaded, so turning it back on is instant. " +
                "Same as 'Off' in the Graphics menu's Lighting row."));
            ToggleKey = c.Bind(S1, "On / off key (A/B)", new KeyboardShortcut(KeyCode.F6, KeyCode.LeftControl), D(
                "Switches ray tracing off and on again while you play (Left Ctrl + F6), to compare it with the game's own lighting. " +
                "Every game start begins with it on."));

            // ---- 2. Quality
            // Checkerboard: half the GI rays in a checkerboard pattern; the rest are filled in by the denoiser or, at reduced
            // denoiser resolution, from the traced neighbours. Halves the GI trace and leaf cost. Picked by a preset during a raid it
            // applies at the next raid (it re-creates the denoiser); set by hand it applies at once with a short hitch.
            // Default on = the Medium preset.
            Checkerboard = c.Bind(S2, "Checkerboard GI", true, D("Traces half of the bounce-light rays and fills in the rest: much cheaper, slightly softer. Set by the Low and Medium presets. A change causes a short hitch."));
            GiRays = c.Bind(S2, "GI rays per pixel", 1, D("Bounce-light rays per pixel: more = less grain while moving, about +0.5 ms each.", new AcceptableValueRange<int>(1, 4)));
            AoRays = c.Bind(S2, "AO rays per pixel", 0, D("0 = corner shading comes free with the bounce light; 1-4 = extra short rays for finer contact shadows, about +0.15 ms each.", new AcceptableValueRange<int>(0, 4)));
            // Sent in knobs.w bits 8..11 (RtCamera); the default matches the Medium preset. 1 = light from the surfaces the rays hit
            // (lit by sun, lamps and the game's sky light); 2-4 = traced further. The Lab always uses 1 (no game-match bound there).
            GiBounces = c.Bind(S2, "Bounces", 2, D(
                "How many times light bounces. 2 or more = rooms, covered areas and canyons also get light bounced in from sunlit " +
                "ground and walls and from lamp-lit rooms, so they look more natural; open areas look the same. Each extra bounce " +
                "costs about as much as the first one (the second: about 0.7 ms on Customs, 1.5 ms in dense forest). Set by the Quality " +
                "preset: Low 1, Medium and up 2.",
                new AcceptableValueRange<int>(1, 4)));
            AoRadius = c.Bind(S2, "AO radius (m)", 1.0f, D("How far from a wall or object corner shading reaches.", new AcceptableValueRange<float>(0.05f, 10f)));
            // the game's sky light = its SH ambient, seen by GI rays that leave the scene
            SkyScale = c.Bind(S2, "Sky light scale", 1.0f, D("Brightness of the sky light that comes in through openings. 1 = as the game.", new AcceptableValueRange<float>(0f, 4f)));
            HitSkyScale = c.Bind(S2, "Sky light at hit scale", 1.0f, D("Brightness of the sky light on the surfaces the bounce light comes from. 1 = as the game lights them.", new AcceptableValueRange<float>(0f, 4f)));
            GiMaxDistance = c.Bind(S2, "GI max distance (m)", 300f, D("How far from you the bounce light is drawn; beyond it the game's own lighting is used. Further = a little more cost outdoors.", new AcceptableValueRange<float>(10f, 3000f)));
            FadeWidth = c.Bind(S2, "GI fade width (m)", 50f, D("Over how many metres the bounce light fades out before its maximum distance.", new AcceptableValueRange<float>(0f, 1000f)));
            // clamp of each GI ray's radiance (linear: the open sky ~0.1, a white sunlit wall ~1)
            MaxRadiance = c.Bind(S2, "Max radiance", 4f, D("Limits very bright bounce light to stop flickering bright dots. Leave as is.", new AcceptableValueRange<float>(1f, 10000f)));
            GiMaxRay = c.Bind(S2, "GI max ray length (m)", 200f, D("How far a bounce-light ray looks for walls; anything further counts as open sky. Longer = more cost outdoors.", new AcceptableValueRange<float>(1f, 3000f)));
            // ray origins are pushed this far along the surface normal (against self-shadowing acne), plus a share per metre of
            // view distance; tMin is the ray start
            NormalBias = c.Bind(S2, "Normal bias (m)", 0.02f, D("Stops surfaces from shading themselves (dark speckles). Leave as is.", new AcceptableValueRange<float>(0f, 0.5f)));
            BiasPerMeter = c.Bind(S2, "Bias per metre of distance", 0.001f, D("The same for far-away surfaces. Leave as is.", new AcceptableValueRange<float>(0f, 0.05f)));
            RayTMin = c.Bind(S2, "Ray start (m)", 0.03f, D("Rays ignore anything closer than this. Leave as is.", new AcceptableValueRange<float>(0f, 1f)));
            // 1 = also darkened by the materials' own occlusion (G-buffer alpha; the game's ambient uses it for reflections only)
            UseMaterialOcclusion = c.Bind(S2, "AO from material occlusion", 0f, D("1 = bounce light is also darkened by the shading painted into the materials (darker look); 0 = rays only, like the game.", new AcceptableValueRange<float>(0f, 1f)));
            MinObjectSize = c.Bind(S2, "Min object size (m)", 0.25f, D("Objects smaller than this are left out of ray tracing. Larger = less video memory, but small props lose their contact shadows. Applies from the next raid.", new AcceptableValueRange<float>(0f, 10f)));
            // One point every N metres, rounded to the map's height samples (about 0.7 m). 4 saves about 1 M triangles (55 MB) on the
            // big outdoor maps compared to 2, with no visible change; 1 = finest.
            TerrainStep = c.Bind(S2, "Terrain step", 4f, D("Detail of the ground used by ray tracing: one point every N metres. Lower = finer, more video memory. Applies from the next raid.", new AcceptableValueRange<float>(1f, 16f)));

            // ---- 3. Sun
            SunAtHit = c.Bind(S3, "Sun light at GI hits", true, D("Sunlight bounces: sunlit surfaces light up their surroundings. Part of the bounce-light cost."));
            SunAtHitScale = c.Bind(S3, "Sun at hit scale", 1.0f, D("Brightness of bounced sunlight. 1 = as the game.", new AcceptableValueRange<float>(0f, 4f)));
            SunShadowStrength = c.Bind(S3, "Sun shadow strength", 1.0f, D("How dark the ray-traced sun shadows are (1 = full; 0 = not used, and the sun shadow rays are skipped: about 0.5-0.7 ms less, the game's own shadows stay).", new AcceptableValueRange<float>(0f, 1f)));
            // 0 = traced, not applied; 1 = multiplied into the game's shadow mask (keeps its character and foliage shadows);
            // 2 = replaces the mask (characters lose their sun shadows: they are not in the RT scene)
            SunApplyMode = c.Bind(S3, "Sun apply mode", 1, D(
                "How ray-traced sun shadows combine with the game's: 1 = added to the game's shadows (keeps player and tree shadows), " +
                "2 = replace them (players lose their sun shadows), 0 = not shown, 3 = as 1 with ray-traced edges always on. Leave at 1.", new AcceptableValueRange<int>(0, 3)));   // 1.5: 0..3
            SunMaxRay = c.Bind(S3, "Sun max ray length (m)", 500f, D("Objects further away than this cast only the game's own sun shadows. Longer = a little more cost.", new AcceptableValueRange<float>(10f, 5000f)));
            // The game's sun cullingMask 0xFFD7FFFF ignores the "CullingMask" layer (indoor props of Lighthouse's hotel and chalet,
            // Reserve's bunker and basement walls): no ray-traced sun shadow from it; bounce light still treats them as walls.
            SunSkipsCullingLayer = c.Bind(S3, "Sun skips the no-sun layer", true, D(
                "On = like the game: some indoor walls and props (e.g. Lighthouse and Reserve buildings) cast no sun shadow, as in the " +
                "game's own lighting. Off = they block the sun too. Leave on."));
            SunAngularRadiusDeg = c.Bind(S3, "Sun angular radius (deg)", 0.27f, D("Size of the sun: bigger = softer shadow edges.", new AcceptableValueRange<float>(0f, 5f)));
            RtSunShafts.Bind(c);   // "Sun shafts" (a preset row), "Sun shaft strength", "Sun shafts at night (moon)"
            RtClouds.Bind(c);   // 1.4: cloud shadows (2), sun steps, leftover sky ambient, thermal pause
            RtSunLook.Bind(c);   // 1.5: "Ray-traced shadow edges", "Sun size follows haze", "Hazy sun radius (deg)", "Edge blur of the game (texels)"

            // ---- 4. Denoiser (AMD FSR Ray Regeneration; < 0 = AMD's default)
            const string amd = " Negative = AMD's default (recommended).";
            NoDenoiser = c.Bind(S4, "No denoiser", false, D("Shows the raw, grainy ray-traced light without cleaning it up. Only for troubleshooting."));
            // when Ray Regeneration runs many times slower than its own best for 3 s (its memory landed in shared system memory on a
            // full card) it is re-created once, then at most every 20 s and at most 5 times per raid (each takes about 50-200 ms, logged)
            SelfCheck = c.Bind(S4, "Slow-state self-check", true, D(
                "Repairs the denoiser by itself when it suddenly becomes very slow because video memory ran full (a short hitch each time). Leave on."));
            // RtConfigureDenoiser keys: disocclusion threshold, stability bias, cross-bilateral normal strength, gaussian kernel
            // relaxation, max radiance, radiance clipping std-dev factor
            RrDisocclusion = c.Bind(S4, "Disocclusion threshold", -1f, D("Denoiser tuning: when newly revealed areas start over." + amd));
            RrStabilityBias = c.Bind(S4, "Stability bias", -1f, D("Denoiser tuning: higher = steadier light, but slower to react to changes." + amd));
            RrNormalStrength = c.Bind(S4, "Normal strength", -1f, D("Denoiser tuning: how much surface direction keeps edges apart." + amd));
            RrKernelRelaxation = c.Bind(S4, "Kernel relaxation", -1f, D("Denoiser tuning: how widely it blurs." + amd));
            RrMaxRadiance = c.Bind(S4, "Denoiser max radiance", -1f, D("Denoiser tuning: the brightest light it accepts." + amd));
            RrClipStdK = c.Bind(S4, "Radiance clip std K", -1f, D("Denoiser tuning: how hard it cuts off outliers." + amd));
            DenoiserEntries = new[] { RrDisocclusion, RrStabilityBias, RrNormalStrength, RrKernelRelaxation, RrMaxRadiance, RrClipStdK };

            // ---- 5. Debug
            DebugView = c.Bind(S5, "Debug view", 0, D(
                "Troubleshooting: one ray-tracing layer. 0 = off, 1-3 bounce light, 4-5 corner shading, " +
                "6-7 sun shadows, 8 normals, 9 depth, 10 motion, 11 denoiser, 12 colours, 13 indoor, 14 lamps, " +   // shortened (F12 400-character limit)
                "15-17 reflections, 18 light shadows, 19 specular occlusion, 20-22 lamp shadows, 23 light shafts, 24/28/29 Labs panels, " +
                "30-31 sun shafts, 32-33 glow, 35 clouds, 36 gloss, 37 hands, 38 bot motion, 39-42 materials, 43 sun.",   // 1.5: + 39-42, + 43
                new AcceptableValueRange<int>(0, DebugViewCount - 1)));
            DebugKey = c.Bind(S5, "Debug view key", new KeyboardShortcut(KeyCode.F7, KeyCode.LeftControl), D("Steps through the debug views (Left Ctrl + F7), then back to the normal picture."));
            // RR debug: the denoiser created with AMD's debugging (more memory; debug view 11); RR validation: AMD's exhaustive
            // validation (slower; log messages). Both re-create the denoiser.
            RrDebug = c.Bind(S5, "RR debug", false, D("Denoiser debug mode (uses more video memory; needed for debug view 11). Troubleshooting only."));
            RrValidation = c.Bind(S5, "RR validation", false, D("Denoiser self-checks with messages in the log (slower). Troubleshooting only."));
            // MV flip Y (check with debug view 11, 'Reprojected UV'), +|z| instead of Unity's negative view z, and the sign of each jitter axis
            MvFlipY = c.Bind(S5, "Flip motion vectors Y", false, D("Troubleshooting only. Leave off."));
            DepthSign = c.Bind(S5, "Positive linear depth", false, D("Troubleshooting only. Leave off."));
            JitterFlipX = c.Bind(S5, "Flip jitter X", false, D("Troubleshooting only. Leave off."));
            JitterFlipY = c.Bind(S5, "Flip jitter Y", false, D("Troubleshooting only. Leave off."));
            Verbose = c.Bind(S5, "Verbose log", false, D("Writes more ray-tracing lines to the BepInEx log. For bug reports."));
            // the game's own weather debug override on this client only: no clouds, no rain, little fog (for sun shadow tests)
            TestClearWeather = c.Bind(S5, "Test: clear weather", false, D("For testing: forces clear weather on your screen only. Off = the raid's real weather comes back."));
            // rain: the same override with Rain = 1, the rest of the weather kept at the raid's current values (RtTestWeather)
            TestForceRain = c.Bind(S5, "Test: force rain", false, D("For testing: forces full rain on your screen only (surfaces are fully wet after about a minute). Off = the raid's real weather comes back."));
            TestPause = c.Bind(S5, "Test: pause ray tracing", false, D("For testing: the same as the on / off key, as a setting."));
            // At game start the denoiser is prepared at this size in the menu, while video memory is still empty; empty = prepared
            // at the first raid's loading screen.
            LastRenderSize = c.Bind(S5, "Last render size (automatic)", "", D("Written by the mod: the picture size of the last raid, so ray tracing can get ready before the next one. Do not change."));

            RtCapture.Bind(c);   // frame capture keys (Capture key / note / frames, Test: capture now), before the presets mark section 5 advanced
            RtTimeline.Bind(c);  // GPU timeline keys (Timeline key Ctrl+F10 / frames, Test: timeline now), advanced like the capture keys

            // ---- 6. Lamps, 7. Foliage, 8. Characters and doors; presets last (they reference the others)
            RtSrcExplosions.Bind(c); RtSrcMuzzle.Bind(c);   // Explosions / Muzzle flashes in bounce, Test: explosion effect (before the presets mark section 5 advanced)
            RtLampsConfig.Bind(c); RtDirect.Bind(c) /* light shadows */; RtGlow.Bind(c) /* glowing surfaces */; RtAreaShadows.Bind(c) /* area-light shadows */; RtShafts.Bind(c) /* light shafts */; RtDynamicLights.Bind(c) /* dynamic lights */; RtFoliageConfig.Bind(c); RtGlass.Bind(c) /* glass */; RtDynamicConfig.Bind(c);
            RtSceneConfig.Bind(c);   // 1.4: "RT: 1. Ray tracing > Shadow proxies cast shadows only"
            RtDenoiserRes.Bind(c);   // "RT: 4. Denoiser > Denoiser resolution" (not a preset row: Follow preset)
            RtReflections.Bind(c);   // "RT: 9. Reflections", before the presets (they own two of its rows)
            RtSpec.Bind(c);          // 1.4: "Game diffuse factor at hits" (RT: 1), "Material gloss from the game" (RT: 9)
            RtReflRough.Bind(c);   // 1.5: "Energy-correct reflection strength", "Specular occlusion for semi-gloss", "Haze in reflections" (RT: 9)
            RtScope.Bind(c);         // ray tracing in scopes: four rows of "RT: 1. Ray tracing" + "RT: Test > Test: scope view off", before the presets
            RtSunPbr.Bind(c);     // "RT: 10. Camera and light" > "Sun and surface detail" (+ advanced rows); before the presets (a preset row since 1.5)
            RtFixup.Bind(c);   // "RT: 10. Camera and light" > "Specular anti-aliasing", "Specular anti-aliasing strength", "Reflection horizon fade"; before the presets (a preset row since 1.5)
            RtPresets.Bind(c);
            RtCalibMaps.Bind(c); RtGameMatch.Bind(c);   // per-map calibration and game match
            RtSsao.Bind(c);   // 1.5.3: "RT: 1. Ray tracing > Replace game SSAO"
            RtWeatherBoost.Bind(c);   // 1.5.3: "RT: 2. Quality > Overcast: more rays"
            RtHideout.Bind(c);   // "Ray tracing in the hideout", "Rebuild hideout scene"
            WeatherLook.Bind(c); PrismFix.Bind(c); RtAlbedo.Bind(c); RtAmbient.BindLook(c);   // "RT: 10. Camera and light" (Weather, exposure fixes, linear albedo, GI sky)
            CameraLook.Bind(c);   // "RT: 10. Camera and light" camera stage rows
            Redstone.F12Menu.Apply(c);   // F12 layout: visible / advanced, names, groups
        }

        /// <summary>RT_FF_NO_SELFCHECK (alias of RtNative.FfNoSelfCheck).</summary>
        internal const uint FfNoSelfCheck = RtNative.FfNoSelfCheck;

        /// <summary>RT_FF_* from the settings (RtFrame adds RESET and SUN_ACTIVE). No allocation.</summary>
        internal static uint FrameFlags()
        {
            uint f = 0;
            if (Sun.Value) f |= RtNative.FfSun;
            if (Gi.Value) f |= RtNative.FfGi;
            if (Checkerboard.Value) f |= RtNative.FfCheckerboard;
            if (RrDebug.Value) f |= RtNative.FfRrDebug;
            if (RrValidation.Value) f |= RtNative.FfRrValidation;
            if (NoDenoiser.Value) f |= RtNative.FfNoDenoiser;
            if (SelfCheck != null && !SelfCheck.Value) f |= FfNoSelfCheck;
            f |= RtLamps.FrameFlags() | RtDynamic.FrameFlags();   // lamps, dynamic scene
            f |= RtReflections.FrameFlags();                      // reflections
            f |= RtDirect.FrameFlags();                           // the light rows also carry the direct-shadow rows
            f |= RtGlow.FrameFlags();                             // ... and the glow rows
            f |= RtAreaShadows.FrameFlags();                      // ... and the area-shadow records
            f |= RtShafts.FrameFlags();                           // ... and the light-shaft rows
            f |= RtHideout.FrameFlags();                          // RT_FF_DYNAMIC for the hideout's mask flips
            f |= Redstone.Fsr.SkinMotion.FrameFlags();            // 1.4: RT_FF_SKIN_MOTION (+ RT_EXT_SKIN_MOTION) while on
            return f;
        }

        /// <summary>True when the camera target holds gamma-space values (EFT uses ColorSpace.Gamma); read once.</summary>
        internal static bool GammaFrame => (_gamma < 0 ? (_gamma = ReadGamma()) : _gamma) == 1;
        private static int _gamma = -1;
        // Outside Unity (offline module test under Mono) the internal call is missing: EFT's gamma space is assumed.
        private static int ReadGamma() { try { return QualitySettings.activeColorSpace == ColorSpace.Gamma ? 1 : 0; } catch (System.Exception) { return 1; } }

        /// <summary>RT_CF_* (RtFrameConstants.mode.x) from the settings. No allocation.</summary>
        internal static uint ShaderFlags()
        {
            uint f = 0;
            if (Checkerboard.Value) f |= RtNative.CfCheckerboard;
            if (Sun.Value) f |= RtNative.CfSun;
            if (Gi.Value) f |= RtNative.CfGi;
            if (NoDenoiser.Value) f |= RtNative.CfNoDenoiser;
            if (SunAtHit.Value) f |= RtNative.CfSunAtHit;
            if (MvFlipY.Value) f |= RtNative.CfMvFlipY;
            if (DepthSign.Value) f |= RtNative.CfDepthSign;
            // Not a setting: EFT's SH is linear and its ambient pass gamma-encodes SH9. The bit means "the frame is in gamma
            // space" and comes from the project's colour space.
            if (GammaFrame) f |= RtNative.CfGammaFrame;
            f |= RtLamps.ShaderFlags() | RtDynamic.ShaderFlags();  // lamps, dynamic scene
            f |= RtReflections.ShaderFlags();                      // reflections
            f |= RtHideout.ShaderFlags();                          // RT_CF_MATCH_FRAME (hideout / suburbs rows)
            return f;
        }
    }
}
